using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AwesomeAssertions;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.MatchAnalysis;
using Microsoft.Extensions.Time.Testing;

namespace FairfaxStat.Service.Tests;

public sealed class MetadataRetryTests : IDisposable
{
    private readonly FakeTimeProvider clock = new();
    private readonly FakeSource source = new();
    private readonly InMemoryJobStore store;
    private readonly HttpClient client;
    private readonly Dispatcher dispatcher;
    private readonly Guid id;

    public MetadataRetryTests()
    {
        client = new HttpClient(source) { BaseAddress = new("https://metadata.test/"), Timeout = Timeout.InfiniteTimeSpan };
        store = new InMemoryJobStore(clock);
        var registry = new ToolRegistry();
        AnalyzeMatchOperation.Register(registry, new HttpMatchMetadataSource(client, clock));
        dispatcher = new Dispatcher(registry, store);
        var input = JsonSerializer.SerializeToElement(new { match_id = "132598836" });
        id = dispatcher.Submit("analyze_match", input).Value.Id;
    }

    [Theory]
    [InlineData(false, 9)]
    [InlineData(true, 5)]
    public async Task TemporaryFailureThenSuccess(bool disconnected, int delay)
    {
        source.Respond = _ => disconnected
            ? throw new HttpRequestException("Disconnected")
            : Task.FromResult(Unavailable(9));

        var waiting = await Run();
        waiting.State.Should().Be(JobState.RetryWait);
        waiting.LastError!.Code.Should().Be("SOURCE_UNAVAILABLE");
        waiting.NextAttemptAt.Should().Be(clock.GetUtcNow().AddSeconds(delay));
        clock.Advance(TimeSpan.FromSeconds(delay) - TimeSpan.FromTicks(1));
        store.Requeue(id).IsSuccess.Should().BeFalse();
        source.Calls.Should().Be(1);

        clock.Advance(TimeSpan.FromTicks(1));
        store.Requeue(id).IsSuccess.Should().BeTrue();
        source.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "match.json")),
                System.Text.Encoding.UTF8, "application/json")
        });
        var done = await Run();

        done.State.Should().Be(JobState.Succeeded);
        done.Artifacts!.Report.GetProperty("match_id").GetString().Should().Be("132598836");
        source.Calls.Should().Be(2);
    }

    [Fact]
    public async Task PermanentDenialNeverRetries()
    {
        source.Respond = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        var failed = await Run();

        failed.State.Should().Be(JobState.Failed);
        failed.Error!.Code.Should().Be("SOURCE_ACCESS_DENIED");
        failed.NextAttemptAt.Should().BeNull();
        store.Requeue(id).IsSuccess.Should().BeFalse();
        source.Calls.Should().Be(1);
    }

    [Fact]
    public async Task HungRequestIsCancelledAfterThirtySecondsAndStopsAfterThreeAttempts()
    {
        foreach (int delay in new[] { 5, 30 })
        {
            var waiting = await TimeoutAfter(30);
            waiting.State.Should().Be(JobState.RetryWait);
            waiting.LastError!.Code.Should().Be("SOURCE_UNAVAILABLE");
            waiting.NextAttemptAt.Should().Be(clock.GetUtcNow().AddSeconds(delay));
            clock.Advance(TimeSpan.FromSeconds(delay));
            store.Requeue(id).IsSuccess.Should().BeTrue();
        }

        var failed = await TimeoutAfter(30);
        failed.State.Should().Be(JobState.Failed);
        failed.Error!.Code.Should().Be("SOURCE_UNAVAILABLE");
        failed.NextAttemptAt.Should().BeNull();
        failed.Artifacts.Should().BeNull();
        source.Calls.Should().Be(3);
    }

    [Fact]
    public async Task RetryAndQueueTimeReduceRemainingRequestBudget()
    {
        source.Respond = _ => Task.FromResult(Unavailable(120));
        var first = await Run();
        first.State.Should().Be(JobState.RetryWait);
        clock.Advance(TimeSpan.FromSeconds(120));
        store.Requeue(id).IsSuccess.Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(178));

        source.Respond = Hang;
        var failed = await TimeoutAfter(2);

        failed.State.Should().Be(JobState.Failed);
        failed.Error!.Code.Should().Be("PROCESSING_TIMEOUT");
        failed.FinishedAt.Should().Be(first.CreatedAt.AddMinutes(5));
        failed.NextAttemptAt.Should().BeNull();
        source.Calls.Should().Be(2);
    }

    [Fact]
    public async Task RetryAtOperationDeadlineIsNotScheduled()
    {
        clock.Advance(TimeSpan.FromSeconds(180));
        source.Respond = _ => Task.FromResult(Unavailable(120));

        var failed = await Run();

        failed.State.Should().Be(JobState.Failed);
        failed.Error!.Code.Should().Be("PROCESSING_TIMEOUT");
        failed.NextAttemptAt.Should().BeNull();
        source.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ExpiredQueuedJobDoesNotContactSource()
    {
        source.Respond = _ => Task.FromResult(Unavailable(5));
        clock.Advance(TimeSpan.FromMinutes(5));
        var failed = await Run();
        failed.Error!.Code.Should().Be("PROCESSING_TIMEOUT");
        source.Calls.Should().Be(0);
    }

    private async Task<Job> TimeoutAfter(int seconds)
    {
        var run = Run();
        clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(1));
        run.IsCompleted.Should().BeFalse();
        clock.Advance(TimeSpan.FromTicks(1));
        var job = await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        source.RequestToken.IsCancellationRequested.Should().BeTrue();
        return job;
    }

    private async Task<Job> Run() => (await dispatcher.RunAsync(id, TestContext.Current.CancellationToken)).Value;

    private static async Task<HttpResponseMessage> Hang(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("Unexpected completion");
    }

    private static HttpResponseMessage Unavailable(int seconds)
    {
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private sealed class FakeSource : HttpMessageHandler
    {
        internal Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } = Hang;
        internal int Calls { get; private set; }
        internal CancellationToken RequestToken { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            RequestToken = token;
            return Respond(token);
        }
    }

    public void Dispose() => client.Dispose();
}
