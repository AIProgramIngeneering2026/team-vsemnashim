using System.Net;
using System.Net.Http.Headers;

namespace FairfaxStat.Service.Tests;

public sealed class MetadataSourceTests
{
    [Theory]
    [InlineData(301, "SOURCE_PROTOCOL_ERROR", false)]
    [InlineData(403, "SOURCE_ACCESS_DENIED", false)]
    [InlineData(404, "MATCH_DATA_UNAVAILABLE", false)]
    [InlineData(429, "SOURCE_RATE_LIMITED", true)]
    [InlineData(500, "SOURCE_UNAVAILABLE", true)]
    [InlineData(503, "SOURCE_UNAVAILABLE", true)]
    [InlineData(504, "SOURCE_QUERY_TIMEOUT", false)]
    public async Task ClassifiesSourceStatusWithoutRetrying(int status, string code, bool retry)
    {
        using var handler = new Handler(() =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return response;
        });
        using var client = new HttpClient(handler) { BaseAddress = new("https://api.deadlock-api.com/") };
        var result = await new HttpMatchMetadataSource(client, TimeProvider.System).ReadAsync("123", TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(code, result.Error.Code);
        Assert.Equal(retry, result.Error.Retryable);
        Assert.Equal(retry, result.Error.RetryAt.HasValue);
    }

    [Fact]
    public async Task RejectsOversizeAndUnexpectedMedia()
    {
        using var handler = new Handler(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentType = new("application/json");
            response.Content.Headers.ContentLength = 32 * 1024 * 1024 + 1;
            return response;
        });
        using var client = new HttpClient(handler) { BaseAddress = new("https://api.deadlock-api.com/") };
        var source = new HttpMatchMetadataSource(client, TimeProvider.System);
        Assert.Equal("SOURCE_RESPONSE_TOO_LARGE", (await source.ReadAsync("1", TestContext.Current.CancellationToken)).Error.Code);
        using var wrong = new HttpClient(new Handler(() => new(HttpStatusCode.OK) { Content = new StringContent("text") }))
        { BaseAddress = client.BaseAddress };
        Assert.Equal("SOURCE_PROTOCOL_ERROR", (await new HttpMatchMetadataSource(wrong, TimeProvider.System).ReadAsync("1", TestContext.Current.CancellationToken)).Error.Code);
    }

    private sealed class Handler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(response());
        }
    }
}
