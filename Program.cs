using CodeArchaeologist.Services;
using Google.GenAI;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient();
var client = new Client();
builder.Services.AddSingleton(client);
builder.Services.AddSingleton<RepoService>();
builder.Services.AddSingleton<RoslynAnalyzerService>();
builder.Services.AddSingleton<CodeRagService>();
builder.Services.AddSingleton<ArchaeologistTools>();

string[] fallbackModels = ["gemini-3.6-flash", "gemini-3.8-flash", "gemini-3.5-flash-lite"];

List<IChatClient> chatClients = fallbackModels
    .Select(model => client
        .AsIChatClient(model)
        .AsBuilder()
        .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = 5)
        .Build())
    .ToList();

builder.Services.AddSingleton<IReadOnlyList<IChatClient>>(chatClients);

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/api/repo/load", async (LoadRepoRequest req, RepoService repoService, RoslynAnalyzerService roslyn, CodeRagService ragService) =>
{
    try
    {
        var repo = await repoService.LoadAsync(req.Url);
        var architecture = roslyn.Analyze(repoService.CurrentRepoPath!);
        var (ragCount, ragStatus) = await ragService.IndexRepoAsync(repoService.CurrentRepoPath!);

        return Results.Ok(new
        {
            repo.Metadata,
            repo.Nodes,
            repo.Links,
            repo.FilePaths,
            Architecture = architecture,
            Rag = new { Count = ragCount, Status = ragStatus }
        });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/repo/search", async (SearchRequest req, CodeRagService ragService) =>
{
    try
    {
        var hits = await ragService.SearchAsync(req.Query, topK: 6);
        return Results.Ok(new { hits });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/chat", async (ChatRequest req, IReadOnlyList<IChatClient> chatClients, RepoService repoService, RoslynAnalyzerService roslyn, ArchaeologistTools tools, CancellationToken ct) =>
{
    try
    {
        var isEnglish = string.Equals(req.Language, "en", StringComparison.OrdinalIgnoreCase);
        var langInstruction = isEnglish
            ? "You are a senior .NET Code Archaeologist. Do not guess from summaries alone; call your tools (SemanticCodeSearch, ReadFileContent, SearchInCode, AnalyzeBlastRadius, GetRepoHotspots) to inspect real code and impact analysis. Reply in clear, concise English with bullet points and file:line references."
            : "Sen kıdemli bir .NET Kod Arkeoloğusun. Soruları yanıtlarken sadece özete bakıp tahmin yürütme; gerektiğinde elindeki araçları (SemanticCodeSearch, ReadFileContent, SearchInCode, AnalyzeBlastRadius, GetRepoHotspots) çağırarak gerçek kodu ve etki analizini incele. Yanıtlarını Türkçe, net, dosya:satır referanslarıyla ve adım adım ver.";

        List<ChatMessage> messages =
        [
            new(ChatRole.System, $"""
                {langInstruction}

                {repoService.GetRepoContextSummary()}

                {roslyn.GetArchitectureSummary()}
                """)
        ];

        if (req.History is not null)
        {
            foreach (var turn in req.History.TakeLast(8))
                messages.Add(new(turn.Role == "user" ? ChatRole.User : ChatRole.Assistant, turn.Text));
        }

        messages.Add(new(ChatRole.User, req.Message));

        ChatOptions options = new() { Tools = tools.CreateTools() };

        Exception? lastError = null;
        foreach (var chatClient in chatClients)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                var response = await chatClient.GetResponseAsync(messages, options, attemptCts.Token);
                var usedTools = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<FunctionCallContent>()
                    .Select(c => c.Name)
                    .Distinct()
                    .ToList();

                return Results.Ok(new { reply = response.Text, tools = usedTools });
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastError = new TimeoutException("Model yanıt süresi aşıldı, yedek modele geçildi.");
            }
            catch (Exception ex) when (ex.Message.Contains("high demand", StringComparison.OrdinalIgnoreCase)
                                    || ex.Message.Contains("503")
                                    || ex.Message.Contains("429")
                                    || ex.Message.Contains("quota", StringComparison.OrdinalIgnoreCase))
            {
                lastError = ex;
            }
        }

        return Results.BadRequest(new { error = lastError?.Message ?? "Tüm modeller şu anda yoğun." });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.Run();

record LoadRepoRequest(string Url);
record SearchRequest(string Query);
record ChatTurn(string Role, string Text);
record ChatRequest(string Message, List<ChatTurn>? History = null, string Language = "tr");
