using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace FairfaxStat.Service.Tests;

public sealed class JobEventTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"events-{Guid.NewGuid():N}.sqlite");

    [Theory]
    [InlineData("132598836", "succeeded", null)]
    [InlineData("983172665", "failed", "MATCH_DATA_UNAVAILABLE")]
    public async Task WorkerKeepsCreationIdWhileEachRequestGetsItsOwnId(string match, string outcome, string? code)
    {
        var log = new EventLog();
        var source = new FixtureSource();
        var key = Guid.NewGuid();
        var body = ServiceFixture.Body.Replace("132598836", match);
        Reply created, replay, status, rejected;
        await using (var service = await ServiceFixture.Start(path, source, logs: log))
        {
            created = await service.Create(key, body);
            replay = await service.Create(key, body);
            status = await service.WaitTerminal(created.Location!);
            rejected = await service.Send("POST", "/api/v1/jobs", body: """{"private":"body-marker"}""",
                key: Guid.NewGuid().ToString());
            await service.Send("GET", created.Location + "?secret=query-marker");
        }

        Assert.Equal((202, 200, 200, 400), (created.Status, replay.Status, status.Status, rejected.Status));
        Assert.Equal(outcome, (string?)status.Body["state"]);
        Assert.Equal(code, status.Code);
        Assert.Equal(rejected.CorrelationId, (string?)rejected.Body["request_id"]);
        Assert.Equal(created.CorrelationId, source.CorrelationId);
        var requests = log.Events.Where(e => e.Name == "http_request").ToArray();
        Assert.Distinct(requests.Select(e => e.Fields["correlation_id"]));
        foreach (var reply in new[] { created, replay, status, rejected })
        {
            Assert.True(Guid.TryParse(reply.CorrelationId, out _));
            var entry = Assert.Single(requests, e => Equals(e.Fields["correlation_id"], reply.CorrelationId));
            Assert.Equal(reply.Status, entry.Fields["status"]);
            Assert.Equal(reply == rejected ? null : created.Id, entry.Fields["job_id"]?.ToString());
        }

        var start = Assert.Single(log.Events, e => e.Name == "job_started");
        var finish = Assert.Single(log.Events, e => e.Name == "job_finished");
        foreach (var entry in new[] { start, finish })
        {
            Assert.Equal(created.Id, entry.Fields["job_id"]?.ToString());
            Assert.Equal(created.CorrelationId, entry.Fields["correlation_id"]);
            Assert.Equal("analyze_match", entry.Fields["operation"]);
            Assert.Equal(1, entry.Fields["attempt"]);
        }
        Assert.Equal("running", start.Fields["outcome"]);
        Assert.Equal(outcome, finish.Fields["outcome"]);
        Assert.Equal(code, finish.Fields["error_code"]);
        Assert.Equal(code is null ? LogLevel.Information : LogLevel.Warning, finish.Level);
        var all = JsonSerializer.Serialize(log.Events);
        foreach (var marker in new[] { ServiceFixture.Owner, key.ToString(), match, "body-marker", "query-marker" })
            Assert.DoesNotContain(marker, all);
    }

    private sealed record Entry(LogLevel Level, Dictionary<string, object?> Fields, string Message)
    {
        public string? Name => Fields.GetValueOrDefault("event") as string;
    }

    private sealed class EventLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<Entry> Events { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Dispose() { }

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            var fields = state as IEnumerable<KeyValuePair<string, object?>>;
            Events.Enqueue(new(level, fields?.ToDictionary() ?? [], format(state, error) + error));
        }
    }

    public void Dispose() => File.Delete(path);
}
