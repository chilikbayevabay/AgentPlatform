using A2A;
using A2A.AspNetCore;

using ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceDefaults();

var card = new AgentCard {
    Name = "Orchestrator",
    Description = "Coordinates ProfileAgent, DocumentAgent, and SearchMcpServer.",
    Version = "1.0.0",
    SupportedInterfaces = [new AgentInterface { Url = "/a2a", ProtocolBinding = "HTTP+JSON", ProtocolVersion = "1.0" }],
    DefaultInputModes = ["text/plain"],
    DefaultOutputModes = ["text/plain"]
};

builder.Services.AddA2AAgent<OrchestratorHandler>(card);
builder.Services.AddHttpClient("agents");

var app = builder.Build();
app.MapDefaultEndpoints();
app.MapA2A("/a2a");
app.MapGet("/.well-known/agent-card.json", () => Results.Ok(card));
app.MapGet("/", () => Results.Ok(new { service = "Orchestrator", orchestration = "A2A over ProfileAgent and DocumentAgent; MCP search stub" }));
app.Run();

public sealed class OrchestratorHandler(IHttpClientFactory clients) : IAgentHandler {
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue queue, CancellationToken cancellationToken) {
        var profileBaseUrl = Environment.GetEnvironmentVariable("PROFILE_AGENT_URL") ?? "http://localhost:5101";
        var documentBaseUrl = Environment.GetEnvironmentVariable("DOCUMENT_AGENT_URL") ?? "http://localhost:5102";
        var searchBaseUrl = Environment.GetEnvironmentVariable("SEARCH_MCP_SERVER_URL") ?? "http://localhost:5103";

        using var http = clients.CreateClient("agents");

        // 1) Discover agents via A2A agent cards.
        var profileCard = await new A2ACardResolver(new Uri(profileBaseUrl), http).GetAgentCardAsync(cancellationToken);
        var documentCard = await new A2ACardResolver(new Uri(documentBaseUrl), http).GetAgentCardAsync(cancellationToken);

        // 2) (Optional) Ping MCP search server to show it is reachable in the orchestration.
        string searchStatus;
        try {
            using var searchResponse = await http.GetAsync(searchBaseUrl, cancellationToken);
            searchStatus = searchResponse.IsSuccessStatusCode ? "reachable" : $"status {(int)searchResponse.StatusCode}";
        }
        catch (Exception ex) {
            searchStatus = $"unreachable ({ex.GetType().Name})";
        }

        // 3) Call ProfileAgent over A2A with the incoming request.
        var userText = string.IsNullOrWhiteSpace(context.UserText)
            ? "Name: Jane Doe; Skills: .NET, Azure; Role: Backend Engineer"
            : context.UserText;

        var profileClient = new A2AClient(new Uri($"{profileBaseUrl.TrimEnd('/')}/a2a"), http);
        var profileResponse = await profileClient.SendMessageAsync(userText, Role.User, context.ContextId, cancellationToken);
        var profileResult = ExtractText(profileResponse) ?? "(no response from ProfileAgent)";

        // 4) Pass the normalized profile to DocumentAgent over A2A.
        var documentClient = new A2AClient(new Uri($"{documentBaseUrl.TrimEnd('/')}/a2a"), http);
        var documentResponse = await documentClient.SendMessageAsync(profileResult, Role.User, context.ContextId, cancellationToken);
        var documentResult = ExtractText(documentResponse) ?? "(no response from DocumentAgent)";

        // 5) Return a composed orchestration result.
        var summary =
            $"Orchestration completed.\n" +
            $"- ProfileAgent: {profileCard.Name} ({profileBaseUrl})\n" +
            $"- DocumentAgent: {documentCard.Name} ({documentBaseUrl})\n" +
            $"- SearchMcpServer: {searchStatus} ({searchBaseUrl})\n\n" +
            $"ProfileAgent result:\n{profileResult}\n\n" +
            $"DocumentAgent result:\n{documentResult}";

        await new MessageResponder(queue, context.ContextId).ReplyAsync(summary, null, cancellationToken);
    }

    public Task CancelAsync(RequestContext context, AgentEventQueue queue, CancellationToken cancellationToken) => Task.CompletedTask;

    private static string? ExtractText(SendMessageResponse response) {
        var message = response.Message ?? response.Task?.Status?.Message;
        if (message?.Parts is not { Count: > 0 } parts) {
            return null;
        }

        var texts = parts
            .Select(p => p.Text)
            .Where(t => !string.IsNullOrWhiteSpace(t));

        var combined = string.Join(Environment.NewLine, texts);
        return string.IsNullOrWhiteSpace(combined) ? null : combined;
    }
}
