using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FairfaxStat.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace FairfaxStat.Service.Tests;

public sealed class DatabaseTests(ITestOutputHelper output) : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"health-{Guid.NewGuid():N}.sqlite");
    private static string? Connection => Environment.GetEnvironmentVariable("FAIRFAX_TEST_POSTGRES");
    public static bool HasPostgres => !string.IsNullOrWhiteSpace(Connection);

    [Fact]
    public async Task LivenessDoesNotRequireStorageAndReadinessRecovers()
    {
        await using var app = FairfaxService.Build([], builder =>
        {
            builder.Configuration["ConnectionStrings:Jobs"] = null;
            builder.Configuration["Fairfax:DatabasePath"] = path;
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.Remove(builder.Services.Single(d => d.ImplementationType == typeof(JobWorker)));
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
        File.Move(path, path + ".backup");
        try
        {
            using var down = await client.GetAsync("/health/ready", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
            Assert.Equal("unavailable", await down.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.False(File.Exists(path));
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live", TestContext.Current.CancellationToken)).StatusCode);
        }
        finally
        {
            File.Move(path + ".backup", path);
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready", TestContext.Current.CancellationToken)).StatusCode);
        await app.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact(Skip = "Run scripts/test-postgres.ps1 for a disposable PostgreSQL instance.", SkipUnless = nameof(HasPostgres))]
    public async Task ImportedReportIsReadableAndConcurrentSubmissionsSurviveTheSwitch()
    {
        var key = Guid.NewGuid();
        Reply created, report;
        await using (var sqlite = await ServiceFixture.Start(path, new()))
        {
            created = await sqlite.Create(key);
            await sqlite.WaitTerminal(created.Location!);
            report = await sqlite.Send("GET", created.Location + "/result");
            Assert.Equal(200, report.Status);
        }
        static JsonElement Advice(string reason) => JsonSerializer.SerializeToElement(new
        {
            action = "review_report", reason, confidence = 1,
            evidence = new[] { new { field = "state", value = "succeeded" } }
        });
        var sourceProposals = new ProposalStore(new SqliteDatabase(path), TimeProvider.System);
        var proposal = sourceProposals.Save(Guid.Parse(created.Id), 1, Advice("Проверить полноту.")).Value;
        var decided = sourceProposals.Decide(proposal.JobId, 1, proposal.Id, "reject", "Уже проверено.").Value;

        var schema = $"test_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(Connection);
        await admin.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA {schema}";
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(Connection) { SearchPath = schema }.ToString();
            var target = new PostgresDatabase(connection);
            Assert.Equal(1, SqliteImport.Run(path, target));
            Assert.Throws<InvalidOperationException>(() => SqliteImport.Run(path, target));
            var proposals = new ProposalStore(target, TimeProvider.System);
            var imported = proposals.Find(proposal.JobId, 1).Value;
            Assert.True(JsonElement.DeepEquals(proposal.Advice, imported.Advice));
            Assert.Equal((proposal.Id, decided.Choice, decided.Comment, decided.DecidedAt),
                (imported.Id, imported.Choice, imported.Comment, imported.DecidedAt));
            var source = new FixtureSource();
            var app = FairfaxService.Build([], builder =>
            {
                builder.Configuration["ConnectionStrings:Jobs"] = connection;
                builder.Configuration["Fairfax:DeadlockApiKey"] = null;
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
                builder.Services.AddHttpClient("Deadlock").ConfigurePrimaryHttpMessageHandler(() => source);
            });
            await app.StartAsync(TestContext.Current.CancellationToken);
            await using var postgres = new ServiceFixture(app, new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
            var status = await postgres.Send("GET", created.Location!);
            var result = await postgres.Send("GET", created.Location + "/result");
            var replay = await postgres.Create(key);
            Assert.Equal((200, created.Id, "succeeded"), (status.Status, status.Id, (string?)status.Body["state"]));
            Assert.Equal(200, result.Status);
            Assert.True(JsonNode.DeepEquals(report.Body, result.Body));
            Assert.Equal((200, created.Id), (replay.Status, replay.Id));
            var restored = await postgres.Send("GET", created.Location + "/proposal");
            Assert.Equal(200, restored.Status);
            Assert.Equal("rejected", (string?)restored.Body["status"]);
            Assert.Equal(decided.Id, restored.Body["proposal_id"]!.GetValue<Guid>());
            Assert.Equal(decided.DecidedAt, restored.Body["decision"]!["decided_at"]!.GetValue<DateTimeOffset>());
            Assert.Equal(404, (await postgres.Send("GET", created.Location!, ServiceFixture.Other)).Status);
            Assert.Equal(0, source.Requests);
            output.WriteLine($"SQLite -> PostgreSQL {status.Id}: GET 200 succeeded, result 200 identical, replay 200");

            var next = Guid.NewGuid();
            var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => postgres.Create(next)));
            Assert.Single(replies, r => r.Status == 202);
            var id = Assert.Single(replies.Select(r => r.Id).Distinct());
            Assert.NotEqual(created.Id, id);
            var terminal = await postgres.WaitTerminal(replies[0].Location!);
            Assert.Equal("succeeded", (string?)terminal.Body["state"]);
            Assert.Equal(1, source.Requests);

            var jobId = Guid.Parse(id);
            var saved = await Task.WhenAll(new[] { "Сверить состав.", "Сверить данные." }.Select(reason =>
                Task.Run(() => proposals.Save(jobId, 1, Advice(reason)).Value, TestContext.Current.CancellationToken)));
            var proposalId = Assert.Single(saved.Select(p => p.Id).Distinct());
            Assert.True(JsonElement.DeepEquals(saved[0].Advice, saved[1].Advice));
            var decisions = await Task.WhenAll(new[] { "accept", "reject" }.Select(choice =>
                Task.Run(() => proposals.Decide(jobId, 1, proposalId, choice, "Проверено."), TestContext.Current.CancellationToken)));
            var winner = Assert.Single(decisions, r => r.IsSuccess).Value;
            Assert.Equal("DECISION_CONFLICT", Assert.Single(decisions, r => !r.IsSuccess).Error.Code);
            var stored = proposals.Find(jobId, 1).Value;
            Assert.Equal((winner.Choice, winner.DecidedAt), (stored.Choice, stored.DecidedAt));
            output.WriteLine($"PostgreSQL {jobId}: proposal {proposalId}, one {winner.Choice} and one DECISION_CONFLICT");
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA {schema} CASCADE";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    public void Dispose() => File.Delete(path);
}
