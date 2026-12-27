using System.Text.Json;
using AwesomeAssertions;
using FairfaxStat.Core.Jobs;
using Microsoft.Data.Sqlite;

namespace FairfaxStat.Storage.Tests;

public sealed class SqliteJobStoreTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"fairfax-{Guid.NewGuid():N}.sqlite");
    private readonly TestClock clock = new();
    private readonly SqliteDatabase database;
    private readonly EfJobStore store;

    public SqliteJobStoreTests()
    {
        database = new(path);
        database.Migrate();
        store = new(database, clock);
    }

    [Fact]
    public void MigrationsInstallVersionedSchemaOnlyOnce()
    {
        database.Migrate();
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_InitialJobs'"));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE type='table' AND name IN ('jobs','submissions','job_artifacts')"));
    }

    [Fact]
    public void MigrationPreservesLegacyReportsKeysAndQueueOrder()
    {
        File.Delete(path);
        Execute(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-v1.sql")));
        var finished = Guid.Parse("abcdef00-0000-4000-8000-000000000001");
        var first = Guid.Parse("ffff0000-0000-4000-8000-000000000002");
        var second = Guid.Parse("aaaa0000-0000-4000-8000-000000000003");
        var key = Guid.Parse("bbbb0000-0000-4000-8000-000000000004");
        long now = clock.GetUtcNow().UtcTicks;
        Execute($$"""
            INSERT INTO jobs (id, operation, parameters, versions, state, attempts, created_ticks, updated_ticks, finished_ticks)
            VALUES ('{{finished}}', 'analyze_match', '{"match_id":"1"}', '[{"Name":"fixture","Version":1}]', 'Succeeded', 1, {{now}}, {{now}}, {{now}}),
                   ('{{first}}', 'analyze_match', '{"match_id":"2"}', '[]', 'Queued', 0, {{now}}, {{now}}, NULL),
                   ('{{second}}', 'analyze_match', '{"match_id":"3"}', '[]', 'Queued', 0, {{now}}, {{now}}, NULL);
            INSERT INTO submissions VALUES ('alice', '{{key}}', '{{finished}}');
            INSERT INTO job_artifacts VALUES ('{{finished}}', '{"value":42}', '{"value":123}');
            """);

        database.Migrate();
        database.Migrate();

        var replay = store.CreateOrReplay("alice", key, Candidate("1")).Value;
        Assert.False(replay.Created);
        Assert.Equal(finished, replay.Job.Id);
        Assert.Equal(JobState.Succeeded, replay.Job.State);
        Assert.Equal(clock.GetUtcNow(), replay.Job.FinishedAt);
        Assert.Equal(new ToolKey("fixture", 1), Assert.Single(replay.Job.Versions));
        Assert.Equal(42, store.Get(finished).Value.Artifacts!.Snapshot.GetProperty("value").GetInt32());
        Assert.Equal(123, store.GetReport("alice", finished).Value.GetProperty("value").GetInt32());
        Assert.Equal("JOB_NOT_FOUND", store.GetReport("bob", finished).Error.Code);
        Assert.Equal(first, Assert.Single(store.FindDue(JobState.Queued).Value));
        var token = store.Start(first).Value.RunToken!.Value;
        Assert.True(store.Complete(first, token, Artifacts(2)).IsSuccess);
        Assert.Equal(second, Assert.Single(store.FindDue(JobState.Queued).Value));
    }

    [Fact]
    public void MissingDatabaseReturnsUnavailableAndDoesNotRecreateFile()
    {
        File.Delete(path);
        Assert.Equal("STORAGE_UNAVAILABLE", store.Get(Guid.NewGuid()).Error.Code);
        Assert.Equal("STORAGE_UNAVAILABLE", store.CreateOrReplay("alice", Guid.NewGuid(), Candidate()).Error.Code);
        Assert.Equal("STORAGE_UNAVAILABLE", new ProposalStore(database, clock).Find(Guid.NewGuid(), 1).Error.Code);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ProposalBelongsToTheCompletedAttemptAndExactReplayPreservesTime()
    {
        var proposals = new ProposalStore(database, clock);
        var id = store.Add(Candidate()).Value.Id;
        var advice = JsonSerializer.SerializeToElement(new
        {
            action = "check_source", reason = "Нет данных матча.", confidence = 1,
            evidence = new[] { new { field = "error_code", value = "MATCH_DATA_UNAVAILABLE" } }
        });
        var first = store.Start(id).Value;
        Assert.Equal("PROPOSAL_NOT_FOUND", proposals.Save(id, first.Attempts, advice).Error.Code);
        store.Reject(id, first.RunToken!.Value, new("SOURCE_UNAVAILABLE", "Источник недоступен.", true));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(store.Requeue(id).IsSuccess);
        var second = store.Start(id).Value;
        store.Reject(id, second.RunToken!.Value, new("MATCH_DATA_UNAVAILABLE", "Нет данных матча."));

        Assert.Equal("PROPOSAL_NOT_FOUND", proposals.Save(id, 1, advice).Error.Code);
        var proposal = proposals.Save(id, 2, advice).Value;
        Assert.Null(proposal.Choice);
        Assert.Null(proposal.DecidedAt);
        Assert.Equal("PROPOSAL_NOT_FOUND", proposals.Decide(id, 1, proposal.Id, "reject", "Нет").Error.Code);
        Assert.Equal("PROPOSAL_NOT_FOUND", proposals.Decide(id, 2, Guid.NewGuid(), "reject", "Нет").Error.Code);

        const string comment = " Сверю вручную ";
        var decided = proposals.Decide(id, 2, proposal.Id, "accept", comment).Value;
        Assert.Equal(clock.GetUtcNow(), decided.DecidedAt);
        clock.Advance(TimeSpan.FromMinutes(5));
        var reopened = new ProposalStore(new SqliteDatabase(path), clock);
        var replay = reopened.Decide(id, 2, proposal.Id, "accept", comment).Value;
        Assert.Equal(decided.DecidedAt, replay.DecidedAt);
        Assert.Equal(comment, replay.Comment);
        Assert.Equal("DECISION_CONFLICT", reopened.Decide(id, 2, proposal.Id, "accept", comment.Trim()).Error.Code);
        Assert.Equal("DECISION_CONFLICT", reopened.Decide(id, 2, proposal.Id, "reject", comment).Error.Code);
        Assert.True(JsonElement.DeepEquals(advice, reopened.Find(id, 2).Value.Advice));
    }

    [Fact]
    public async Task ConcurrentClientsCannotBothTakeTheLastQueueSlot()
    {
        for (int i = 0; i < 99; i++)
            Assert.True(store.Add(Candidate()).IsSuccess);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() =>
            new EfJobStore(new SqliteDatabase(path), clock).CreateOrReplay("alice", Guid.NewGuid(), Candidate()))));
        Assert.Single(attempts, result => result.IsSuccess);
        Assert.All(attempts.Where(result => !result.IsSuccess), result => Assert.Equal("QUEUE_FULL", result.Error.Code));
        Assert.Equal(100L, Scalar("SELECT COUNT(*) FROM jobs"));
    }

    [Fact]
    public async Task ConcurrentSubmissionsSurviveReopenAndAreScopedToOwner()
    {
        var key = Guid.NewGuid();
        var attempts = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            new EfJobStore(new SqliteDatabase(path), clock).CreateOrReplay("alice", key, Candidate()).Value)));
        Assert.Single(attempts, a => a.Created);
        var id = Assert.Single(attempts.Select(a => a.Job.Id).Distinct());
        var reopened = new EfJobStore(new SqliteDatabase(path), clock);
        Assert.Equal(id, reopened.CreateOrReplay("alice", key, Candidate()).Value.Job.Id);
        Assert.Equal("IDEMPOTENCY_CONFLICT", reopened.CreateOrReplay("alice", key, Candidate("2")).Error.Code);
        Assert.NotEqual(id, reopened.CreateOrReplay("bob", key, Candidate()).Value.Job.Id);
        Assert.Equal("JOB_NOT_FOUND", reopened.GetStatus("bob", id).Error.Code);
        Assert.Equal("18446744073709551615", reopened.GetStatus("alice", id).Value.Parameters.GetProperty("match_id").GetString());
    }

    [Fact]
    public void FailedKeyWriteRollsBackJobAndAllowsRetry()
    {
        Execute("CREATE TRIGGER fail_key BEFORE INSERT ON submissions BEGIN SELECT RAISE(ABORT,'test'); END");
        var key = Guid.NewGuid();
        Assert.False(store.CreateOrReplay("alice", key, Candidate()).IsSuccess);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM jobs"));
        Execute("DROP TRIGGER fail_key");
        Assert.True(store.CreateOrReplay("alice", key, Candidate()).Value.Created);
    }

    [Fact]
    public void FailedArtifactWriteRollsBackStateAndLateCompletionCannotReplaceReport()
    {
        var job = store.CreateOrReplay("alice", Guid.NewGuid(), Candidate()).Value.Job;
        var token = store.Start(job.Id).Value.RunToken!.Value;
        Execute("CREATE TRIGGER fail_report BEFORE INSERT ON job_artifacts BEGIN SELECT RAISE(ABORT,'test'); END");
        Assert.False(store.Complete(job.Id, token, Artifacts(1)).IsSuccess);
        Assert.Equal(JobState.Running, store.Get(job.Id).Value.State);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM job_artifacts"));
        Execute("DROP TRIGGER fail_report");
        Assert.True(store.Complete(job.Id, token, Artifacts(2)).IsSuccess);
        Assert.False(store.Complete(job.Id, token, Artifacts(3)).IsSuccess);
        var reopened = new EfJobStore(new SqliteDatabase(path), clock);
        Assert.Equal(2, reopened.GetReport("alice", job.Id).Value.GetProperty("value").GetInt32());
        Assert.Equal(2, reopened.Get(job.Id).Value.Artifacts!.Snapshot.GetProperty("value").GetInt32());
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM job_artifacts"));
    }

    [Fact]
    public void test_get_report_when_succeeded_job_loses_artifacts_returns_retryable_internal_error()
    {
        var job = store.CreateOrReplay("alice", Guid.NewGuid(), Candidate()).Value.Job;
        var running = store.Start(job.Id).Value;
        store.Complete(job.Id, running.RunToken!.Value, Artifacts(42)).IsSuccess.Should().BeTrue();
        Execute("DELETE FROM job_artifacts");

        var report = store.GetReport("alice", job.Id);

        store.GetStatus("alice", job.Id).Value.State.Should().Be(JobState.Succeeded);
        report.Error.Code.Should().Be("INTERNAL_ERROR");
        report.Error.Retryable.Should().BeTrue();
    }

    [Fact]
    public void RecoveryUsesPersistedLeaseRetryTimeAndRunToken()
    {
        var first = store.Add(Candidate()).Value;
        var second = store.Add(Candidate()).Value;
        var token = store.Start(first.Id).Value.RunToken!.Value;
        var reopened = new EfJobStore(new SqliteDatabase(path), clock);
        Assert.Empty(reopened.FindDue(JobState.Running).Value);
        Assert.Equal("WORKER_BUSY", reopened.Start(second.Id).Error.Code);
        clock.Advance(Job.LeaseDuration);
        Assert.Equal(first.Id, Assert.Single(reopened.FindDue(JobState.Running).Value));
        Assert.Equal(JobState.RetryWait, reopened.Recover(first.Id).Value.State);
        Assert.Empty(reopened.FindDue(JobState.RetryWait).Value);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(first.Id, Assert.Single(reopened.FindDue(JobState.RetryWait).Value));
        reopened.Requeue(first.Id);
        var retry = reopened.Start(first.Id).Value;
        Assert.Equal(2, retry.Attempts);
        Assert.Equal("STALE_ATTEMPT", reopened.Complete(first.Id, token, Artifacts(1)).Error.Code);
        Assert.True(reopened.Complete(first.Id, retry.RunToken!.Value, Artifacts(2)).IsSuccess);
    }

    [Fact]
    public void ReplayIsCheckedBeforeCapacityAndRefusedKeyIsReusable()
    {
        var key = Guid.NewGuid();
        var accepted = store.CreateOrReplay("alice", key, Candidate()).Value;
        for (int i = 1; i < 100; i++)
            Assert.True(store.Add(Candidate()).IsSuccess);
        var nextKey = Guid.NewGuid();
        Assert.Equal("QUEUE_FULL", store.CreateOrReplay("alice", nextKey, Candidate()).Error.Code);
        Assert.False(store.CreateOrReplay("alice", key, Candidate()).Value.Created);
        var running = store.Start(accepted.Job.Id).Value;
        store.Complete(running.Id, running.RunToken!.Value, Artifacts(1));
        Assert.True(store.CreateOrReplay("alice", nextKey, Candidate()).Value.Created);
    }

    private Job Candidate(string match = "18446744073709551615") => Job.Create("analyze_match",
        JsonSerializer.SerializeToElement(new { match_id = match }), [new("fixture", 1)], clock.GetUtcNow());

    private static JobArtifacts Artifacts(int value)
    {
        var json = JsonSerializer.SerializeToElement(new { value });
        return new(json, json);
    }

    private object? Scalar(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private void Execute(string sql) => Scalar(sql);
    public void Dispose() => File.Delete(path);

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
