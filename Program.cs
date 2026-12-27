using CodeArchaeologist.Services;
using Google.GenAI;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<RepoService>();
builder.Services.AddSingleton<RoslynAnalyzerService>();
builder.Services.AddSingleton<ArchaeologistTools>();

var client = new Client();
string[] fallbackModels = ["gemini-3.8-flash", "gemini-3.6-flash", "gemini-3.5-flash-lite"];

List<IChatClient> chatClients = fallbackModels
    .Select(model => client
        .AsIChatClient(model)
        .AsBuilder()
        .UseFunctionInvocation()
        .Build())
    .ToList();

builder.Services.AddSingleton<IReadOnlyList<IChatClient>>(chatClients);

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/api/repo/load", async (LoadRepoRequest req, RepoService repoService, RoslynAnalyzerService roslyn) =>
{
    try
    {
        var repo = await repoService.LoadAsync(req.Url);
        var architecture = roslyn.Analyze(repoService.CurrentRepoPath!);

        return Results.Ok(new
        {
            repo.Metadata,
            repo.Nodes,
            repo.Links,
            repo.FilePaths,
            Architecture = architecture
        });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/chat", async (ChatRequest req, IReadOnlyList<IChatClient> chatClients, RepoService repoService, RoslynAnalyzerService roslyn, ArchaeologistTools tools) =>
{
    try
    {
        var isEnglish = string.Equals(req.Language, "en", StringComparison.OrdinalIgnoreCase);
        var langInstruction = isEnglish
            ? "You are a senior .NET Code Archaeologist. Do not guess from summaries alone; call your tools (ReadFileContent, SearchInCode, AnalyzeBlastRadius, GetRepoHotspots) to inspect real code and impact analysis. Reply in clear, concise English with bullet points and file:line references."
            : "Sen kıdemli bir .NET Kod Arkeoloğusun. Soruları yanıtlarken sadece özete bakıp tahmin yürütme; gerektiğinde elindeki araçları (ReadFileContent, SearchInCode, AnalyzeBlastRadius, GetRepoHotspots) çağırarak gerçek kodu ve etki analizini incele. Yanıtlarını Türkçe, net, dosya:satır referanslarıyla ve adım adım ver.";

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
            try
            {
                var response = await chatClient.GetResponseAsync(messages, options);
                var usedTools = response.Messages
                    .SelectMany(m => m.Contents)
                    .OfType<FunctionCallContent>()
                    .Select(c => c.Name)
                    .Distinct()
                    .ToList();

                return Results.Ok(new { reply = response.Text, tools = usedTools });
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
record ChatTurn(string Role, string Text);
record ChatRequest(string Message, List<ChatTurn>? History = null, string Language = "tr");
