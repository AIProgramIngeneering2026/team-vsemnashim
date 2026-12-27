#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:project ../src/FairfaxStat.Service/FairfaxStat.Service.csproj

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.MatchAnalysis.Metadata;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;
using FairfaxStat.Service;

var database = Path.Combine(Path.GetTempPath(), $"proposal-{Guid.NewGuid():N}.sqlite");
var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
var source = new NoMetadata();
var log = new DemoLog();
try
{
    // The first host runs in a separate process, so it can use the service binaries of P7.
    var seed = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = args.Length == 0 ? Path.GetFullPath("..") : args.Single(),
        ArgumentList = { "run", "--file", "scripts/proposal-seed.cs" },
        Environment = { ["FAIRFAX_DEMO_DB"] = database, ["FAIRFAX_DEMO_SECRET"] = secret }
    };
    using var process = Process.Start(seed)!;
    await process.WaitForExitAsync();
    Check(process.ExitCode == 0, "Ошибка при создании Job.");
    var before = JsonNode.Parse(File.ReadAllBytes(database + ".json"))!;
    var jobId = (string)before["job"]!["job_id"]!;
    var job = "/api/v1/jobs/" + jobId;
    var proposal = job + "/proposal";
    JsonNode accepted;
    const string comment = "Сверю отчёт вручную (demo-check).";
    await using (var app = Build(injectDecision: true))
    {
        await app.StartAsync();
        using var client = Connect(app);
        await CheckOriginal(client);
        await Send(client, "GET", proposal, 404, "PROPOSAL_NOT_FOUND");
        await Send(client, "POST", proposal, 502, "AGENT_OUTPUT_INVALID");
        await Send(client, "GET", proposal, 404, "PROPOSAL_NOT_FOUND");
        var pending = await Send(client, "POST", proposal);
        var id = (string)pending["proposal_id"]!;
        Check((string?)pending["status"] == "pending" && pending["decision"] is null &&
            (string?)pending["advice"]!["action"] == "review_report", "Совет должен ожидать решения.");
        accepted = await Send(client, "POST", proposal + "/decision", body:
            new { proposal_id = id, choice = "accept", comment });
        Check((string?)accepted["status"] == "accepted" &&
            (string?)accepted["decision"]!["choice"] == "accept" &&
            (string?)accepted["decision"]!["comment"] == comment &&
            DateTimeOffset.TryParse((string?)accepted["decision"]!["decided_at"], out _) &&
            JsonNode.DeepEquals(accepted["advice"], pending["advice"]), "Решение не совпало с запросом.");
        await app.StopAsync();

        var analysis = log.Event("proposal_analysis", jobId);
        var decision = log.Event("proposal_decision", jobId);
        Check(analysis["proposal_id"] == id && decision["proposal_id"] == id &&
            analysis["correlation_id"] != decision["correlation_id"], "Проверьте ID событий.");
        Check(log.Event("proposal_refused", jobId)["reason"] == "unknown_field", "Нет причины отказа.");
    }

    await using (var app = Build(injectDecision: false))
    {
        await app.StartAsync();
        using var client = Connect(app);
        var saved = await Send(client, "GET", proposal);
        Check(JsonNode.DeepEquals(saved, accepted), "Совет или решение изменились после перезапуска.");
        await CheckOriginal(client);
        await app.StopAsync();
        Check(source.Calls == 0, "Лишнее обращение к источнику.");
        var events = JsonSerializer.Serialize(log.Events);
        foreach (var marker in new[] { secret, "demo-check", "132598836", "296645726" })
            Check(!events.Contains(marker), "В журнал попали закрытые данные.");
        Console.WriteLine($"Restart: proposal_id={saved["proposal_id"]}, accepted at {saved["decision"]!["decided_at"]}, " +
            "GET /result 200 unchanged, additional_metadata_calls=0");
    }

    async Task CheckOriginal(HttpClient client)
    {
        Check(JsonNode.DeepEquals(before["job"], await Send(client, "GET", job)) &&
            JsonNode.DeepEquals(before["report"], await Send(client, "GET", job + "/result")),
            "Изменились статус Job или исходный отчёт.");
    }
}
finally
{
    File.Delete(database);
    File.Delete(database + ".json");
}

WebApplication Build(bool injectDecision) => FairfaxService.Build([], builder =>
{
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration["ConnectionStrings:Jobs"] = null;
    builder.Configuration["Fairfax:DatabasePath"] = database;
    builder.Configuration["Fairfax:DeadlockApiKey"] = null;
    builder.Services.AddSingleton<IMatchMetadataSource>(source);
    builder.Logging.AddProvider(log);
    if (injectDecision)
        builder.Services.AddSingleton<ITool<ProposalInput, JsonElement>>(new InvalidOnce());
});

HttpClient Connect(WebApplication app) => new()
{
    BaseAddress = new Uri(app.Urls.Single()),
    DefaultRequestHeaders = { Authorization = new("Bearer", secret) }
};

static async Task<JsonNode> Send(HttpClient client, string method, string url, int status = 200,
    string? error = null, object? body = null)
{
    using var request = new HttpRequestMessage(new HttpMethod(method), url);
    if (body is not null)
        request.Content = JsonContent.Create(body);
    using var response = await client.SendAsync(request);
    var json = await response.Content.ReadFromJsonAsync<JsonNode>();
    Check(json is not null && (int)response.StatusCode == status && (string?)json["error"]?["code"] == error,
        $"{method} {url}: ожидался {status} {error}, получен {(int)response.StatusCode}.");
    return json!;
}

static void Check(bool valid, string message)
{
    if (!valid) throw new InvalidOperationException(message);
}

sealed class InvalidOnce : ITool<ProposalInput, JsonElement>
{
    private readonly MockProposalTool mock = new();
    private int calls;
    public ToolDescriptor Descriptor => mock.Descriptor;
    public bool AcceptsOutput(ProposalInput input, JsonElement output, ToolContext context) => true;

    public async ValueTask<Result<JsonElement>> RunAsync(ProposalInput input, ToolContext context, CancellationToken token)
    {
        var result = await mock.RunAsync(input, context, token);
        if (Interlocked.Increment(ref calls) != 1)
            return result;
        var forged = JsonNode.Parse(result.Value.GetRawText())!;
        forged["decision"] = "accept";
        return Result<JsonElement>.Ok(JsonSerializer.SerializeToElement(forged));
    }
}

sealed class NoMetadata : IMatchMetadataSource
{
    public int Calls;

    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadAsync(string matchId, CancellationToken cancellation,
        string? correlationId = null)
    {
        Interlocked.Increment(ref Calls);
        throw new InvalidOperationException("Источнику нельзя повторять анализ.");
    }
}

sealed class DemoLog : ILoggerProvider, ILogger
{
    public ConcurrentQueue<Dictionary<string, string?>> Events { get; } = new();
    public Dictionary<string, string?> Event(string name, string jobId) =>
        Events.Single(e => e.GetValueOrDefault("event") == name && e.GetValueOrDefault("job_id") == jobId);
    public ILogger CreateLogger(string categoryName) => this;
    public bool IsEnabled(LogLevel level) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Dispose() { }

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
        Func<TState, Exception?, string> format)
    {
        var fields = state as IEnumerable<KeyValuePair<string, object?>>;
        var entry = fields?.ToDictionary(p => p.Key, p => p.Value?.ToString()) ?? [];
        entry["message"] = format(state, error) + error;
        Events.Enqueue(entry);
    }
}
