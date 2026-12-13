using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.MatchAnalysis;

namespace FairfaxStat.Service.Tests;

public sealed class MetadataContractTests
{
    private static string Fixture => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "match.json"));

    [Theory]
    [InlineData(206, "application/json", "status", "unexpected")]
    [InlineData(200, "text/plain", "body", "content_type")]
    [InlineData(200, null, "body", "content_type")]
    public async Task ReadableMatchCannotOverrideHttpContract(int status, string? media, string field, string reason)
    {
        var job = await Analyze(status, media, Fixture);

        job.Error!.Code.Should().Be("SOURCE_PROTOCOL_ERROR");
        var detail = job.Error.Details.Should().ContainSingle().Which;
        (detail.Location, detail.Field, detail.Reason).Should().Be(("source", field, reason));
    }

    [Fact]
    public async Task UnpairedSurrogateInAccountIdIsInvalidSourceData()
    {
        var data = JsonNode.Parse(Fixture)!;
        data["match_info"]!["players"]![0]!["account_id"] = "broken-id";
        var body = data.ToJsonString().Replace("broken-id", @"\uD800");

        var job = await Analyze(200, "application/json", body);

        job.Error!.Code.Should().Be("SOURCE_DATA_INVALID");
        var detail = job.Error.Details.Should().ContainSingle().Which;
        detail.Field.Should().Be("/match_info/players/0/account_id");
        detail.Reason.Should().Be("invalid_id");
    }

    private static async Task<Job> Analyze(int status, string? media, string body)
    {
        using var fake = new ResponseHandler(status, media, body);
        using var client = new HttpClient(fake) { BaseAddress = new("https://metadata.test/") };
        var store = new InMemoryJobStore(TimeProvider.System);
        var registry = new ToolRegistry();
        AnalyzeMatchOperation.Register(registry, new HttpMatchMetadataSource(client, store.Clock));
        var dispatcher = new Dispatcher(registry, store);
        var input = JsonSerializer.SerializeToElement(new { match_id = "132598836" });
        var id = dispatcher.Submit("analyze_match", input).Value.Id;

        await dispatcher.RunAsync(id, TestContext.Current.CancellationToken);

        var job = store.Get(id).Value;
        fake.Calls.Should().Be(1);
        job.State.Should().Be(JobState.Failed);
        job.Artifacts.Should().BeNull();
        job.Error!.Retryable.Should().BeFalse();
        return job;
    }

    private sealed class ResponseHandler(int status, string? media, string body) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            var content = new StringContent(body);
            content.Headers.ContentType = media is null ? null : new MediaTypeHeaderValue(media);
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = content });
        }
    }
}
