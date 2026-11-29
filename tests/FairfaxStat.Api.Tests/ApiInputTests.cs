using System.Text;
using System.Text.Json;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Http;

namespace FairfaxStat.Api.Tests;

public sealed class ApiInputTests
{
    [Theory]
    [InlineData("""{"operation":"a","operation":"b","params":{}}""", "INVALID_JSON")]
    [InlineData("""{"operation":"a","params":{"match_id":"1","match_id":"2"}}""", "INVALID_JSON")]
    [InlineData("""{"operation":"a","params":{"extra":[[[[[[[[]]]]]]]]}}""", "VALIDATION_ERROR")]
    [InlineData("""{"operation":"a","params":{},"state":"succeeded"}""", "VALIDATION_ERROR")]
    [InlineData("""{"operation":"a","params":null}""", "VALIDATION_ERROR")]
    [InlineData("""{"operation":123,"params":{}}""", "VALIDATION_ERROR")]
    [InlineData("", "INVALID_JSON")]
    public void InvalidInputsAreClassified(string body, string code) =>
        Assert.Equal(code, ApiInput.Parse(Encoding.UTF8.GetBytes(body)).Error.Code);

    [Fact]
    public void InvalidUtf8IsRejected() => Assert.Equal("INVALID_JSON", ApiInput.Parse([0xff]).Error.Code);

    [Theory]
    [InlineData(8192, true)]
    [InlineData(8193, false)]
    public async Task CountsStreamedBytesWithoutContentLength(int count, bool accepted)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/json; charset=utf-8";
        request.Body = new MemoryStream(new byte[count]);
        var result = await ApiInput.ReadBody(request, TestContext.Current.CancellationToken);
        Assert.Equal(accepted, result.IsSuccess);
        if (!accepted)
            Assert.Equal("PAYLOAD_TOO_LARGE", result.Error.Code);
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/json; charset=utf-16")]
    [InlineData("application/json; boundary=123")]
    public async Task RequiresUncompressedUtf8Json(string contentType)
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = contentType;
        Assert.Equal("UNSUPPORTED_MEDIA_TYPE", (await ApiInput.ReadBody(request, TestContext.Current.CancellationToken)).Error.Code);
        request.ContentType = "application/json";
        request.Headers.ContentEncoding = "gzip";
        Assert.Equal("UNSUPPORTED_MEDIA_TYPE", (await ApiInput.ReadBody(request, TestContext.Current.CancellationToken)).Error.Code);
    }

    [Theory]
    [InlineData("8b0f5a4e-92ac-4f70-9317-d262f0f7cc29", true)]
    [InlineData("8B0F5A4E-92AC-4F70-9317-D262F0F7CC29", false)]
    [InlineData("8b0f5a4e-92ac-1f70-9317-d262f0f7cc29", false)]
    [InlineData("8b0f5a4e-92ac-4f70-0317-d262f0f7cc29", false)]
    public void RequiresLowercaseUuidV4(string value, bool valid) =>
        Assert.Equal(valid, ApiInput.IsUuid(value, out _));

    [Theory]
    [InlineData("INVALID_JOB_TRANSITION", 409, "INVALID_JOB_TRANSITION")]
    [InlineData("unexpected_private_code", 500, "INTERNAL_ERROR")]
    public async Task CoreErrorsUseSafeHttpEnvelope(string code, int status, string publicCode)
    {
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        await ApiResponse.Fail(context, new Error(code, "Ошибка ядра"), TimeProvider.System);
        Assert.Equal(status, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var json = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(publicCode, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.True(ApiInput.IsUuid(json.RootElement.GetProperty("request_id").GetString(), out _));
    }
}
