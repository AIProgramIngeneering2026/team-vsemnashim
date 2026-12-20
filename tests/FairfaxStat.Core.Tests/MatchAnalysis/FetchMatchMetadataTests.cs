using System.Text;
using AwesomeAssertions;
using NSubstitute;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.MatchAnalysis.Metadata;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Tests.MatchAnalysis;

public sealed class FetchMatchMetadataTests
{
    private const string Valid = """{"match_info":{"match_id":9007199254740993,"duration_s":12,"players":[{"player_slot":1,"account_id":0,"hero_id":76,"team":0}]}}""";
    private const string Id = "9007199254740993";
    private static readonly ToolContext Context = new(Guid.NewGuid(), 1, [FetchMatchMetadataTool.Key],
        DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System);

    private sealed class Source(string payload) : IMatchMetadataSource
    {
        public int Calls { get; private set; }
        public ValueTask<Result<ReadOnlyMemory<byte>>> ReadAsync(string matchId, CancellationToken cancellation, string? correlationId = null)
        {
            Calls++;
            return ValueTask.FromResult(Result<ReadOnlyMemory<byte>>.Ok(Encoding.UTF8.GetBytes(payload)));
        }
    }

    [Fact]
    public async Task Minimal_snapshot_keeps_exact_ids_and_performs_one_read()
    {
        var source = new Source(Valid);
        var result = await new FetchMatchMetadataTool(source).RunAsync(new(Id), Context, TestContext.Current.CancellationToken);
        Assert.Equal(Id, result.Value.MatchId);
        Assert.Equal("0", Assert.Single(result.Value.Players).AccountId);
        Assert.Equal(1, source.Calls);
    }

    [Theory]
    [InlineData("9007199254740993", "9007199254740992", "/match_info/match_id")]
    [InlineData("9007199254740993", "9e15", "/match_info/match_id")]
    [InlineData("\"duration_s\":12", "\"duration_s\":0", "/match_info/duration_s")]
    [InlineData("\"hero_id\":76", "\"hero_id\":7,\"hero_id\":6", "body")]
    public async Task Invalid_source_is_distinct_from_invalid_job_input(string before, string after, string field)
    {
        var tool = new FetchMatchMetadataTool(new Source(Valid.Replace(before, after)));
        var result = await tool.RunAsync(new(Id), Context, TestContext.Current.CancellationToken);
        Assert.Equal("SOURCE_DATA_INVALID", result.Error.Code);
        Assert.Equal(field, Assert.Single(result.Error.Details).Field);
    }

    [Fact]
    public async Task Wrong_attempt_context_is_rejected_before_reading()
    {
        var source = new Source(Valid);
        var tool = new FetchMatchMetadataTool(source);
        var result = await tool.RunAsync(new(Id), Context with { Attempt = 0 }, TestContext.Current.CancellationToken);
        Assert.Equal("TOOL_INPUT_INVALID", result.Error.Code);
        Assert.Equal("/attempt", Assert.Single(result.Error.Details).Field);
        Assert.Equal(0, source.Calls);
    }

    [Fact]
    public async Task test_fetch_when_source_is_rate_limited_preserves_retry_and_reads_once()
    {
        var source = Substitute.For<IMatchMetadataSource>();
        var cancellation = TestContext.Current.CancellationToken;
        var retryAt = DateTimeOffset.UnixEpoch.AddMinutes(1);
        var error = new Error("SOURCE_RATE_LIMITED", "Busy", true, retryAt);
        source.ReadAsync(Id, cancellation).Returns(ValueTask.FromResult(Result<ReadOnlyMemory<byte>>.Fail(error)));
        var tool = new FetchMatchMetadataTool(source);

        var result = await tool.RunAsync(new(Id), Context, cancellation);

        result.Error.Code.Should().Be("SOURCE_RATE_LIMITED");
        result.Error.Retryable.Should().BeTrue();
        result.Error.RetryAt.Should().Be(retryAt);
        await source.Received(1).ReadAsync(Id, cancellation);
        source.ReceivedCalls().Should().ContainSingle();
    }

    [Theory]
    [InlineData("007")]
    [InlineData("0")]
    [InlineData("18446744073709551616")]
    public async Task test_fetch_with_noncanonical_match_id_rejects_before_reading(string matchId)
    {
        var source = Substitute.For<IMatchMetadataSource>();
        var tool = new FetchMatchMetadataTool(source);

        var result = await tool.RunAsync(new(matchId), Context, TestContext.Current.CancellationToken);

        result.Error.Code.Should().Be("TOOL_INPUT_INVALID");
        result.Error.Details.Should().ContainSingle().Which.Field.Should().Be("/match_id");
        await source.DidNotReceive().ReadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
