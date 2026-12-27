using System.Text.Json;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Tests.Proposals;

public sealed class ProposalAgentTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    private static readonly JsonElement Data = JsonElement.Parse("""{"match_id":"132598836","extra":"private"}""");
    private static readonly CancellationToken Token = CancellationToken.None;

    private static Job Running() => Job.Create("analyze_match", Data, [new("fetch_match_metadata", 1)], Now)
        .Start(Now).Value with { CreationRequestId = Guid.NewGuid().ToString() };

    [Theory]
    [InlineData(null, "review_report", """{"state":"succeeded"}""")]
    [InlineData("MATCH_DATA_UNAVAILABLE", "check_source", """{"state":"failed","error_code":"MATCH_DATA_UNAVAILABLE"}""")]
    [InlineData("SOURCE_ACCESS_DENIED", "check_source", """{"state":"failed","error_code":"SOURCE_ACCESS_DENIED"}""")]
    [InlineData("WORKER_LOST", "inspect_failure", """{"state":"failed","error_code":"WORKER_LOST"}""")]
    public async Task OnlyTheFinalOutcomeIsPassedToTheMock(string? code, string action, string expected)
    {
        var running = Running();
        var token = running.RunToken!.Value;
        var job = code is null
            ? running.Complete(token, new(Data, Data), Now).Value
            : running.Reject(token, new(code, "private"), Now).Value;
        var probe = new Probe();
        var reply = await new ProposalAgent(probe, TimeProvider.System).AnalyzeAsync(job, Token);

        Assert.Equal(expected, JsonSerializer.Serialize(probe.Input));
        Assert.Null(probe.Context!.CorrelationId);
        Assert.Equal(job.Id, probe.Context.JobId);
        Assert.Equal(job.Attempts, probe.Context.Attempt);
        Assert.Equal(action, reply.Value.GetProperty("action").GetString());
        Assert.DoesNotContain("private", reply.Value.GetRawText());
        Assert.True(new MockProposalTool().AcceptsOutput(probe.Input!, reply.Value, probe.Context));
    }

    [Fact]
    public async Task AnUnfinishedJobDoesNotInvokeTheTool()
    {
        var probe = new Probe();
        var result = await new ProposalAgent(probe, TimeProvider.System).AnalyzeAsync(Running(), Token);
        Assert.Equal("JOB_NOT_FINISHED", result.Error.Code);
        Assert.Null(probe.Input);
    }

    private const string Valid = """
        {"action":"review_report","reason":"Проверить разделы","confidence":0.8,"evidence":[{"field":"state","value":"succeeded"}]}
        """;

    [Theory]
    [InlineData("0")]
    [InlineData("-0.0")]
    [InlineData("1")]
    [InlineData("10E-1")]
    [InlineData("1e-50")]
    [InlineData("0.999999999999999999999999999999999")]
    public async Task ConfidenceIsInclusive(string value)
    {
        var result = await Analyze(Valid.Replace("0.8", value));
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData("0.8", "-0.01")]
    [InlineData("0.8", "-1e-50")]
    [InlineData("0.8", "101E-2")]
    [InlineData("0.8", "1.0000000000000000000000000000000001")]
    [InlineData("0.8", "1e100")]
    [InlineData("0.8", "\"0.8\"")]
    [InlineData("0.8", "null")]
    [InlineData("0.8", "0.8,\"decision\":\"accept\"")]
    [InlineData("0.8", "0.8,\"confidence\":0.2")]
    [InlineData("Проверить разделы", "  ")]
    [InlineData("review_report", "check_source")]
    [InlineData("review_report", "retry")]
    [InlineData("\"reason\"", "\"status\"")]
    [InlineData("\"state\"", "\"error_code\"")]
    [InlineData("\"state\"", "\"match_id\"")]
    [InlineData("\"succeeded\"", "\"failed\"")]
    [InlineData("\"succeeded\"", "\"succeeded\",\"choice\":\"accept\"")]
    [InlineData("""{"field":"state","value":"succeeded"}""", "")]
    [InlineData("""{"field":"state","value":"succeeded"}""", "null")]
    public async Task TheToolCannotVouchForItsOwnMalformedOutput(string from, string to)
    {
        var result = await Analyze(Valid.Replace(from, to));
        Assert.Equal("AGENT_OUTPUT_INVALID", result.Error.Code);
        Assert.True(result.Error.Retryable);
    }

    private static Task<Result<JsonElement>> Analyze(string json)
    {
        var job = Running();
        job = job.Complete(job.RunToken!.Value, new(Data, Data), Now).Value;
        return new ProposalAgent(new Probe(json), TimeProvider.System).AnalyzeAsync(job, Token);
    }

    private sealed class Probe(string? output = null) : ITool<ProposalInput, JsonElement>
    {
        private readonly MockProposalTool mock = new();
        public ProposalInput? Input { get; private set; }
        public ToolContext? Context { get; private set; }
        public ToolDescriptor Descriptor => mock.Descriptor;
        public bool AcceptsOutput(ProposalInput input, JsonElement output, ToolContext context) => true;

        public ValueTask<Result<JsonElement>> RunAsync(ProposalInput input, ToolContext context, CancellationToken cancellation)
        {
            Input = input;
            Context = context;
            return output is null
                ? mock.RunAsync(input, context, cancellation)
                : ValueTask.FromResult(Result<JsonElement>.Ok(JsonElement.Parse(output)));
        }
    }
}
