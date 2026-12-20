using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Service.Tests;

public sealed class JobApiTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"fairfax-http-{Guid.NewGuid():N}.sqlite");

    [Fact]
    public async Task CreateReadReportAndReplayAfterRestart()
    {
        var key = Guid.NewGuid();
        string location, id;
        JsonNode original;
        var source = new FixtureSource();
        await using (var first = await ServiceFixture.Start(path, source))
        {
            var created = await first.Create(key);
            Assert.Equal(202, created.Status);
            Assert.Equal("queued", (string?)created.Body["state"]);
            Assert.Equal(0, (int?)created.Body["attempts"]);
            id = created.Id;
            location = created.Location!;
            Assert.Equal("/api/v1/jobs/" + id, location);
            var terminal = await first.WaitTerminal(location);
            Assert.Equal("succeeded", (string?)terminal.Body["state"]);
            var report = await first.Send("GET", location + "/result");
            Assert.Equal(200, report.Status);
            original = report.Body;
            Assert.Equal(id, (string?)original["job_id"]);
            Assert.Equal(2, original["players"]!.AsArray().Count);
        }

        var restartedSource = new FixtureSource();
        await using var second = await ServiceFixture.Start(path, restartedSource);
        var replay = await second.Create(key, """{"params":{"match_id":" 00132598836 "},"operation":"analyze_match"}""");
        Assert.Equal(200, replay.Status);
        Assert.Equal(location, replay.Location);
        Assert.Equal("succeeded", (string?)replay.Body["state"]);
        Assert.Equal(id, (await second.Send("GET", location)).Id);
        Assert.True(JsonNode.DeepEquals(original, (await second.Send("GET", location + "/result")).Body));
        Assert.Equal(1, source.Requests);
        Assert.Equal(0, restartedSource.Requests);
    }

    [Fact]
    public async Task RestartRecoversInterruptedAttemptAfterItsLease()
    {
        var clock = new AdjustableClock();
        var interrupted = new FixtureSource { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        string url;
        await using (var first = await ServiceFixture.Start(path, interrupted, clock))
        {
            url = (await first.Create(Guid.NewGuid())).Location!;
            await interrupted.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal("running", (string?)(await first.Send("GET", url)).Body["state"]);
        }
        clock.Advance(TimeSpan.FromSeconds(91));
        var next = new FixtureSource();
        await using var restarted = await ServiceFixture.Start(path, next, clock);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((string?)(await restarted.Send("GET", url)).Body["state"] != "retry_wait")
            await Task.Delay(50, deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(6));
        var terminal = await restarted.WaitTerminal(url);
        Assert.Equal("succeeded", (string?)terminal.Body["state"]);
        Assert.Equal(2, (int?)terminal.Body["attempts"]);
        Assert.Equal(1, next.Requests);
        Assert.NotNull(interrupted.CorrelationId);
        Assert.Equal(interrupted.CorrelationId, next.CorrelationId);
        Assert.Equal(200, (await restarted.Send("GET", url + "/result")).Status);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        private long offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref offset));
        public void Advance(TimeSpan time) => Interlocked.Add(ref offset, time.Ticks);
    }

    [Fact]
    public async Task ConcurrentReplaysHaveOneJobAndOnePublishedResult()
    {
        var source = new FixtureSource();
        await using var service = await ServiceFixture.Start(path, source);
        var key = Guid.NewGuid();
        var replies = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.Create(key)));
        Assert.Single(replies, r => r.Status == 202);
        Assert.Equal(7, replies.Count(r => r.Status == 200));
        var url = Assert.Single(replies.Select(r => r.Location!).Distinct());
        Assert.Equal("succeeded", (string?)(await service.WaitTerminal(url)).Body["state"]);
        var result = await service.Send("GET", url + "/result");
        var replay = await service.Create(key);
        Assert.Equal(1, (int?)replay.Body["attempts"]);
        Assert.True(JsonNode.DeepEquals(result.Body, (await service.Send("GET", url + "/result")).Body));
        Assert.Equal(1, source.Requests);
        var conflict = await service.Create(key, ServiceFixture.Body.Replace("132598836", "2"));
        Assert.Equal((409, "IDEMPOTENCY_CONFLICT"), (conflict.Status, conflict.Code));
    }

    [Fact]
    public async Task test_create_when_same_key_has_competing_bodies_returns_one_conflict()
    {
        const string firstId = "132598836";
        const string secondId = "132598837";
        var source = new FixtureSource { AdditionalMatchId = secondId };
        await using var service = await ServiceFixture.Start(path, source);
        var key = Guid.NewGuid();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<(string MatchId, string Body, Reply Reply)> Submit(string matchId)
        {
            var body = JsonSerializer.Serialize(new { operation = "analyze_match", @params = new { match_id = matchId } });
            await start.Task;
            return (matchId, body, await service.Create(key, body));
        }

        var first = Submit(firstId);
        var second = Submit(secondId);
        start.SetResult();
        var submissions = await Task.WhenAll(first, second);

        var winner = submissions.Should().ContainSingle(x => x.Reply.Status == 202).Which;
        var conflict = submissions.Should().ContainSingle(x => x.Reply.Status == 409).Which;
        conflict.Reply.Code.Should().Be("IDEMPOTENCY_CONFLICT");
        var url = winner.Reply.Location!;
        var terminal = await service.WaitTerminal(url);
        ((string?)terminal.Body["state"]).Should().Be("succeeded");
        var report = await service.Send("GET", url + "/result");
        report.Status.Should().Be(200);
        ((string?)report.Body["match_id"]).Should().Be(winner.MatchId);
        ((string?)report.Body["job_id"]).Should().Be(winner.Reply.Id);
        var replay = await service.Create(key, winner.Body);
        replay.Status.Should().Be(200);
        replay.Id.Should().Be(winner.Reply.Id);
        var repeatedConflict = await service.Create(key, conflict.Body);
        repeatedConflict.Status.Should().Be(409);
        repeatedConflict.Code.Should().Be("IDEMPOTENCY_CONFLICT");
        source.Requests.Should().Be(1);
    }

    [Fact]
    public async Task BothReadsScopeJobToBearerAndHideExistence()
    {
        await using var service = await ServiceFixture.Start(path, new());
        var key = Guid.NewGuid();
        var own = await service.Create(key);
        foreach (var suffix in new[] { "", "/result" })
        {
            var foreign = await service.Send("GET", own.Location + suffix, ServiceFixture.Other);
            var missing = await service.Send("GET", $"/api/v1/jobs/{Guid.NewGuid():D}{suffix}", ServiceFixture.Other);
            Assert.Equal((404, "JOB_NOT_FOUND"), (foreign.Status, foreign.Code));
            Assert.Equal(404, missing.Status);
            Assert.True(JsonNode.DeepEquals(missing.Body["error"], foreign.Body["error"]));
        }
        var other = await service.Create(key, owner: ServiceFixture.Other);
        Assert.Equal(202, other.Status);
        Assert.NotEqual(own.Id, other.Id);
    }

    [Fact]
    public async Task PendingAndFailedJobsHaveExplicitResultErrors()
    {
        var source = new FixtureSource { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var service = await ServiceFixture.Start(path, source);
        var created = await service.Create(Guid.NewGuid(), ServiceFixture.Body.Replace("132598836", "1"));
        var pending = await service.Send("GET", created.Location + "/result");
        Assert.Equal((409, "RESULT_NOT_READY"), (pending.Status, pending.Code));
        source.Gate.SetResult();
        var terminal = await service.WaitTerminal(created.Location!);
        Assert.Equal((200, "MATCH_DATA_UNAVAILABLE"), (terminal.Status, terminal.Code));
        var result = await service.Send("GET", created.Location + "/result");
        Assert.Equal((409, "JOB_FAILED"), (result.Status, result.Code));
    }

    [Theory]
    [InlineData("POST", "/api/v1/jobs", """{"operation":"missing","params":{}}""", 400, "UNKNOWN_TOOL")]
    [InlineData("POST", "/api/v1/jobs", """{"operation":"analyze_match","params":{"match_id":"0"}}""", 400, "VALIDATION_ERROR")]
    [InlineData("POST", "/api/v1/jobs", """{"operation":"analyze_match","params":{"match_id":"18446744073709551616"}}""", 400, "VALIDATION_ERROR")]
    [InlineData("POST", "/api/v1/jobs", """{"operation":"analyze_match","params":{"match_id":"1"},"state":"succeeded"}""", 400, "VALIDATION_ERROR")]
    [InlineData("POST", "/api/v1/jobs", "{", 400, "INVALID_JSON")]
    [InlineData("POST", "/api/v1/jobs/", "{}", 404, "ROUTE_NOT_FOUND")]
    [InlineData("POST", "/api/v1/jobs/00000000-0000-4000-8000-000000000001/recover", "{}", 404, "ROUTE_NOT_FOUND")]
    [InlineData("PATCH", "/api/v1/jobs/00000000-0000-4000-8000-000000000001", "{}", 405, "METHOD_NOT_ALLOWED")]
    [InlineData("GET", "/api/v1/jobs", null, 405, "METHOD_NOT_ALLOWED")]
    [InlineData("GET", "/api/v1/jobs/bad-id", null, 400, "VALIDATION_ERROR")]
    [InlineData("GET", "/api/v1/jobs/00000000-0000-4000-8000-000000000001", "x", 400, "VALIDATION_ERROR")]
    [InlineData("GET", "/api/v1/jobs/00000000-0000-4000-8000-000000000001?query=1", null, 400, "VALIDATION_ERROR")]
    public async Task ErrorsFollowThePublishedContract(string method, string url, string? body, int status, string code)
    {
        await using var service = await ServiceFixture.Start(path, new());
        var reply = await service.Send(method, url, body: body, key: Guid.NewGuid().ToString("D"));
        Assert.Equal((status, code), (reply.Status, reply.Code));
        Assert.NotEmpty(reply.Body["error"]!["details"]!.AsArray());
    }

    [Fact]
    public async Task InvalidMessagesDoNotReserveKey()
    {
        await using var service = await ServiceFixture.Start(path, new());
        string url = "/api/v1/jobs";
        string key = Guid.NewGuid().ToString("D");
        var tooLarge = await service.Send("POST", url, owner: null, body: new string(' ', 8193), key: key);
        Assert.Equal((413, "PAYLOAD_TOO_LARGE"), (tooLarge.Status, tooLarge.Code));
        var media = await service.Send("POST", url, owner: null, body: "{}", key: key, media: "text/plain");
        Assert.Equal((415, "UNSUPPORTED_MEDIA_TYPE"), (media.Status, media.Code));
        var auth = await service.Send("POST", url, owner: null, body: "{}", key: key);
        Assert.Equal((401, "UNAUTHORIZED"), (auth.Status, auth.Code));
        var noKey = await service.Send("POST", url, body: ServiceFixture.Body);
        Assert.Equal((400, "VALIDATION_ERROR"), (noKey.Status, noKey.Code));
        Assert.Equal(202, (await service.Create(Guid.Parse(key))).Status);
    }

    [Fact]
    public async Task StorageErrorsAreSafeAndTheSameKeyCanBeRetried()
    {
        await using var service = await ServiceFixture.Start(path, new());
        var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false };
        using var db = new DbContext(new DbContextOptionsBuilder().UseSqlite(connection.ToString()).Options);
        var key = Guid.NewGuid();
        using (db.Database.BeginTransaction())
        {
            var unavailable = await service.Create(key);
            Assert.Equal((503, "STORAGE_UNAVAILABLE"), (unavailable.Status, unavailable.Code));
            Assert.NotNull(unavailable.Body["error"]!["retry_at"]);
        }
        db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_insert BEFORE INSERT ON submissions BEGIN SELECT RAISE(ABORT, 'private-marker'); END");
        var failure = await service.Create(key);
        Assert.Equal((500, "INTERNAL_ERROR"), (failure.Status, failure.Code));
        Assert.DoesNotContain("private-marker", failure.Body.ToJsonString());
        Assert.DoesNotContain(path, failure.Body.ToJsonString());
        db.Database.ExecuteSqlRaw("DROP TRIGGER reject_insert");
        Assert.Equal(202, (await service.Create(key)).Status);
    }

    public void Dispose() => File.Delete(path);
}
