using CodeArchaeologist.Services;
using Google.GenAI;
using Microsoft.Extensions.AI;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<RepoService>();
builder.Services.AddSingleton<IChatClient>(_ =>
    new Client()
        .AsIChatClient("gemini-3.8-flash")
        .AsBuilder()
        .UseFunctionInvocation()
        .Build());

var app = builder.Build();
app.UseDefaultFiles();
app.UseStaticFiles();

// Repo yükleme endpoint'i
app.MapPost("/api/repo/load", async (LoadRepoRequest req, RepoService repoService) =>
{
    try
    {
        var result = await repoService.LoadAsync(req.Url);
        return Results.Ok(result);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Yüklü repo bağlamıyla sohbet endpoint'i
app.MapPost("/api/chat", async (ChatRequest req, IChatClient chatClient, RepoService repoService) =>
{
    try
    {
        List<ChatMessage> messages =
        [
            new(ChatRole.System, $"""
                Sen kıdemli bir .NET Kod Arkeoloğusun.
                Aşağıdaki aktif repository hakkında geliştiricinin sorularını Türkçe, net ve maddeler halinde yanıtla.

                {repoService.GetRepoContextSummary()}
                """)
        ];

        if (req.History is not null)
        {
            foreach (var turn in req.History.TakeLast(8))
                messages.Add(new(turn.Role == "user" ? ChatRole.User : ChatRole.Assistant, turn.Text));
        }

        messages.Add(new(ChatRole.User, req.Message));

        var response = await chatClient.GetResponseAsync(messages);
        return Results.Ok(new { reply = response.Text });
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.Run();

record LoadRepoRequest(string Url);
record ChatTurn(string Role, string Text);
record ChatRequest(string Message, List<ChatTurn>? History = null);
