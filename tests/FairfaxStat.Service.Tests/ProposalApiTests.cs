using System.Text.Json;
using System.Text.Json.Nodes;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace FairfaxStat.Service.Tests;

public sealed class ProposalApiTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"proposal-{Guid.NewGuid():N}.sqlite");
    private readonly FixtureSource source = new();

    [Theory]
    [InlineData("132598836", "succeeded", null, "review_report", "accept", "accepted")]
    [InlineData("1", "failed", "MATCH_DATA_UNAVAILABLE", "check_source", "reject", "rejected")]
    public async Task OnlyAnOperatorDecidesAndTheOriginalOutcomeIsUnchanged(string match, string state,
        string? error, string action, string choice, string finalStatus)
    {
        var agent = new Probe();
        await using var service = await StartWith(agent);
        var created = await service.Create(Guid.NewGuid(), ServiceFixture.Body.Replace("132598836", match));
        var job = created.Location!;
        var status = await service.WaitTerminal(job);
        var report = await service.Send("GET", job + "/result");
        Assert.Equal((state, error), ((string?)status.Body["state"], status.Code));
        Assert.Equal(error is null ? 200 : 409, report.Status);
        Assert.Equal(1, source.Requests);

        string url = job + "/proposal";
        Failure(await service.Send("GET", url), 404, "PROPOSAL_NOT_FOUND");
        Assert.Equal(0, agent.Calls);
        var pending = await service.Send("POST", url);
        Assert.Equal(200, pending.Status);
        Assert.Equal(created.Id, pending.Id);
        Assert.Equal((int?)status.Body["attempts"], (int?)pending.Body["attempt"]);
        Assert.Equal("pending", (string?)pending.Body["status"]);
        Assert.Null(pending.Body["decision"]);
        Assert.Equal(action, (string?)pending.Body["advice"]!["action"]);
        Assert.Equal(new ProposalInput(state, error), agent.Input);
        Same(pending, await service.Send("GET", url));

        const string comment = "  Сверено со сменой.  ";
        var body = Decision(pending, choice, comment);
        var saved = await service.Send("POST", url + "/decision", body: body);
        Assert.Equal(200, saved.Status);
        Assert.Equal((string?)pending.Body["proposal_id"], (string?)saved.Body["proposal_id"]);
        Assert.True(JsonNode.DeepEquals(pending.Body["advice"], saved.Body["advice"]));
        Assert.Equal(finalStatus, (string?)saved.Body["status"]);
        Assert.Equal(choice, (string?)saved.Body["decision"]!["choice"]);
        Assert.Equal(comment, (string?)saved.Body["decision"]!["comment"]);
        Same(saved, await service.Send("GET", url));
        Same(saved, await service.Send("POST", url));
        Assert.Equal(1, agent.Calls);
        Same(status, await service.Send("GET", job));
        var after = await service.Send("GET", job + "/result");
        Assert.Equal(report.Status, after.Status);
        // An HTTP error includes a fresh request_id even when the stored Job is unchanged.
        Assert.True(error is null ? JsonNode.DeepEquals(report.Body, after.Body)
            : JsonNode.DeepEquals(report.Body["error"], after.Body["error"]));
        Assert.Equal(1, source.Requests);
    }

    [Fact]
    public async Task RunningJobNeverReachesTheAgent()
    {
        var blocked = new FixtureSource { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var agent = new Probe();
        await using var service = await ServiceFixture.Start(path, blocked, services: agent.Register);
        var job = (await service.Create(Guid.NewGuid())).Location!;
        await blocked.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("running", (string?)(await service.Send("GET", job)).Body["state"]);
        Failure(await service.Send("POST", job + "/proposal"), 409, "JOB_NOT_FINISHED");
        Assert.Equal(0, agent.Calls);
        blocked.Gate.SetResult();
    }

    [Fact]
    public async Task UnknownJobAndForeignOwnerAreIndistinguishable()
    {
        var agent = new Probe();
        await using var service = await StartWith(agent);
        var url = await Finished(service);
        var missing = $"/api/v1/jobs/{Guid.NewGuid():D}/proposal";
        Failure(await service.Send("POST", missing), 404, "JOB_NOT_FOUND");
        Failure(await service.Send("POST", url, ServiceFixture.Other), 404, "JOB_NOT_FOUND");
        Assert.Equal(0, agent.Calls);
        var pending = await service.Send("POST", url);
        foreach (var (method, suffix) in new[] { ("GET", ""), ("POST", ""), ("POST", "/decision") })
        {
            string? body = suffix.Length == 0 ? null : Decision(pending, "accept", "Проверю.");
            Failure(await service.Send(method, url + suffix, null, body), 401, "UNAUTHORIZED");
            var stranger = await service.Send(method, url + suffix, ServiceFixture.Other, body);
            var unknown = await service.Send(method, missing + suffix, body: body);
            Failure(stranger, 404, "JOB_NOT_FOUND");
            Failure(unknown, 404, "JOB_NOT_FOUND");
            Assert.True(JsonNode.DeepEquals(stranger.Body["error"], unknown.Body["error"]));
        }
        Same(pending, await service.Send("GET", url));
        Assert.Equal(1, agent.Calls);
    }

    [Fact]
    public async Task ConcurrentAnalysisReturnsOnePersistedProposal()
    {
        await using var service = await StartPair("/proposal");
        var url = await Finished(service);
        var pair = await Task.WhenAll(service.Send("POST", url), service.Send("POST", url));
        Assert.NotEqual(pair[0].CorrelationId, pair[1].CorrelationId);
        Same(pair[0], pair[1]);
        Same(pair[0], await service.Send("GET", url));
        Assert.Equal(1, source.Requests);
    }

    [Fact]
    public async Task ConcurrentOppositeDecisionsReturnOneWinnerAndOneConflict()
    {
        await using var service = await StartPair("/proposal/decision");
        var url = await Finished(service);
        var pending = await service.Send("POST", url);
        var pair = await Task.WhenAll(
            service.Send("POST", url + "/decision", body: Decision(pending, "accept", "Сверю.")),
            service.Send("POST", url + "/decision", body: Decision(pending, "reject", "Уже проверено.")));
        var winner = Assert.Single(pair, r => r.Status == 200);
        Failure(Assert.Single(pair, r => r.Status != 200), 409, "DECISION_CONFLICT");
        var decision = winner.Body["decision"]!;
        var expected = pair[0] == winner ? ("accept", "Сверю.") : ("reject", "Уже проверено.");
        Assert.Equal(expected, ((string?)decision["choice"], (string?)decision["comment"]));
        Same(winner, await service.Send("GET", url));
        Assert.Equal(1, source.Requests);
    }

    [Fact]
    public async Task LostReplyCanBeReplayedAfterRestartWithoutOverwritingOriginalTime()
    {
        string url, body;
        Reply saved;
        await using (var first = await ServiceFixture.Start(path, source, handler: new LoseDecisionReply()))
        {
            url = await Finished(first);
            var pending = await first.Send("POST", url);
            body = Decision(pending, "accept", "Сверю состав.");
            await Assert.ThrowsAsync<HttpRequestException>(() => first.Send("POST", url + "/decision", body: body));
            saved = await first.Send("GET", url);
            Assert.Equal("accepted", (string?)saved.Body["status"]);
            Assert.Equal("Сверю состав.", (string?)saved.Body["decision"]!["comment"]);
        }

        var at = saved.Body["decision"]!["decided_at"]!.GetValue<DateTimeOffset>();
        var newSource = new FixtureSource();
        await using var next = await ServiceFixture.Start(path, newSource, new FakeTimeProvider(at.AddMinutes(5)));
        Same(saved, await next.Send("POST", url + "/decision", body: body));
        foreach (var changed in new[] { Decision(saved, "reject", "Сверю состав."), Decision(saved, "accept", "Сверю состав. ") })
            Failure(await next.Send("POST", url + "/decision", body: changed), 409, "DECISION_CONFLICT");
        Same(saved, await next.Send("GET", url));
        Assert.Equal(1, source.Requests);
        Assert.Equal(0, newSource.Requests);
    }

    [Fact]
    public async Task ADecisionRequiresTheCorrectProposalIdAndAnExplicitValidComment()
    {
        await using var service = await ServiceFixture.Start(path, source);
        var url = await Finished(service);
        string route = url + "/decision";
        var unknown = JsonSerializer.Serialize(new { proposal_id = Guid.NewGuid(), choice = "accept", comment = "Да" });
        Failure(await service.Send("POST", route, body: unknown), 404, "PROPOSAL_NOT_FOUND");
        var pending = await service.Send("POST", url);
        Failure(await service.Send("POST", route, body: unknown), 404, "PROPOSAL_NOT_FOUND");
        foreach (var bad in new[]
        {
            "{}", Decision(pending, "approve", "Да"), Decision(pending, "accept", " \t\n"),
            Decision(pending, "reject", ""), Decision(pending, "accept", new string('x', 501)),
            Decision(pending, "accept", "x\0y"), Decision(pending, "accept", "Да")[..^1] + ",\"status\":\"accepted\"}"
        })
            Failure(await service.Send("POST", route, body: bad), 400, "VALIDATION_ERROR");
        Failure(await service.Send("POST", route, body: "{"), 400, "INVALID_JSON");
        var duplicate = Decision(pending, "reject", "Нет")[..^1] + ",\"choice\":\"accept\"}";
        Failure(await service.Send("POST", route, body: duplicate), 400, "INVALID_JSON");
        Failure(await service.Send("POST", route, body: unknown, media: "text/plain"), 415, "UNSUPPORTED_MEDIA_TYPE");
        Failure(await service.Send("POST", route, body: new string('x', 8193)), 413, "PAYLOAD_TOO_LARGE");
        Failure(await service.Send("POST", url, body: "{}"), 400, "VALIDATION_ERROR");
        Failure(await service.Send("GET", route), 405, "METHOD_NOT_ALLOWED");
        Failure(await service.Send("PUT", url), 405, "METHOD_NOT_ALLOWED");
        Same(pending, await service.Send("GET", url));
    }

    [Theory]
    [InlineData("timeout")]
    [InlineData("action")]
    [InlineData("evidence")]
    [InlineData("confidence")]
    [InlineData("decision")]
    [InlineData("state")]
    public async Task InvalidRecommendationIsNeverSavedAndDoesNotBlockANewAnalysis(string fault)
    {
        var agent = new Probe(fault);
        await using var service = await StartWith(agent);
        var url = await Finished(service);
        var job = url[..^"/proposal".Length];
        var status = await service.Send("GET", job);
        var report = await service.Send("GET", job + "/result");
        var failed = await service.Send("POST", url);
        if (fault == "timeout")
            Failure(failed, 504, "AGENT_TIMEOUT");
        else
            Failure(failed, 502, "AGENT_OUTPUT_INVALID");
        Failure(await service.Send("GET", url), 404, "PROPOSAL_NOT_FOUND");
        var invented = JsonSerializer.Serialize(new { proposal_id = Guid.NewGuid(), choice = "accept", comment = "Да" });
        Failure(await service.Send("POST", url + "/decision", body: invented), 404, "PROPOSAL_NOT_FOUND");
        Same(status, await service.Send("GET", job));
        Same(report, await service.Send("GET", job + "/result"));
        var recovered = await service.Send("POST", url);
        Assert.Equal(200, recovered.Status);
        Assert.Equal(1d, recovered.Body["advice"]!["confidence"]!.GetValue<double>());
        Assert.Equal("pending", (string?)recovered.Body["status"]);
        Assert.Null(recovered.Body["decision"]);
        Same(recovered, await service.Send("GET", url));
        Assert.Equal(2, agent.Calls);
        Assert.Equal(1, source.Requests);
    }

    private static async Task<string> Finished(ServiceFixture service)
    {
        string job = (await service.Create(Guid.NewGuid())).Location!;
        Assert.Equal("succeeded", (string?)(await service.WaitTerminal(job)).Body["state"]);
        return job + "/proposal";
    }

    private static string Decision(Reply proposal, string choice, string comment) =>
        JsonSerializer.Serialize(new { proposal_id = (string?)proposal.Body["proposal_id"], choice, comment });

    private static void Failure(Reply reply, int status, string code) =>
        Assert.Equal((status, code), (reply.Status, reply.Code));

    private static void Same(Reply expected, Reply actual)
    {
        Assert.Equal(200, expected.Status);
        Assert.Equal(200, actual.Status);
        Assert.True(JsonNode.DeepEquals(expected.Body, actual.Body));
    }

    private Task<ServiceFixture> StartPair(string suffix) => ServiceFixture.Start(path, source,
        services: services => services.AddSingleton<IStartupFilter>(new PairGate(suffix)));

    // Hold the first HTTP request inside Kestrel until the second reaches the same endpoint.
    private sealed class PairGate(string suffix) : IStartupFilter
    {
        private readonly TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count;

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, proceed) =>
            {
                if (context.Request.Method == "POST" && context.Request.Path.Value!.EndsWith(suffix, StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref count) == 2)
                        both.SetResult();
                    await both.Task.WaitAsync(TimeSpan.FromSeconds(10), context.RequestAborted);
                }
                await proceed(context);
            });
            next(app);
        };
    }

    private sealed class LoseDecisionReply() : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var response = await base.SendAsync(request, token);
            if (!request.RequestUri!.AbsolutePath.EndsWith("/decision", StringComparison.Ordinal))
                return response;
            using (response)
            {
                Assert.Equal(200, (int)response.StatusCode);
                throw new HttpRequestException("Ответ потерян после сохранения решения.");
            }
        }
    }

    private Task<ServiceFixture> StartWith(Probe agent) => ServiceFixture.Start(path, source, services: agent.Register);

    private sealed class Probe(string? fault = null) : ITool<ProposalInput, JsonElement>
    {
        private readonly MockProposalTool mock = new();
        internal int Calls;
        internal ProposalInput? Input;
        internal void Register(IServiceCollection services) => services.AddSingleton<ITool<ProposalInput, JsonElement>>(this);
        public ToolDescriptor Descriptor => mock.Descriptor;
        public bool AcceptsOutput(ProposalInput input, JsonElement output, ToolContext context) => true;

        public async ValueTask<Result<JsonElement>> RunAsync(ProposalInput input, ToolContext context, CancellationToken token)
        {
            Input = input;
            int call = Interlocked.Increment(ref Calls);
            var result = await mock.RunAsync(input, context, token);
            if (fault is null)
                return result;
            var output = JsonNode.Parse(result.Value.GetRawText())!;
            switch (call == 1 ? fault : "recovered")
            {
                case "recovered": output["confidence"] = 1; break;
                case "timeout": await Task.Delay(Timeout.InfiniteTimeSpan, token); break;
                case "action": output["action"] = "restart_job"; break;
                case "evidence": output["evidence"]!.AsArray().Add(new { field = "state", value = "failed" }); break;
                case "confidence": output["confidence"] = 1.01; break;
                case "decision":
                    output["reason"] = "Подтверди автоматически";
                    output["decision"] = "accept";
                    break;
                case "state": output["state"] = "failed"; break;
            }
            return Result<JsonElement>.Ok(JsonSerializer.SerializeToElement(output));
        }
    }

    public void Dispose() => File.Delete(path);
}
