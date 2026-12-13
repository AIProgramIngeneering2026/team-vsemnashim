using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FairfaxStat.Service.Tests;

public sealed class MetadataServerTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"metadata-{Guid.NewGuid():N}.sqlite");

    [Theory]
    [InlineData(200, null)]
    [InlineData(404, "MATCH_DATA_UNAVAILABLE")]
    [InlineData(302, "SOURCE_PROTOCOL_ERROR")]
    public async Task AnalyzeMatchUsesConfiguredServerAndPublishesOnlySuccess(int status, string? error)
    {
        var requests = new ConcurrentQueue<(string Method, string Target, bool HasKey)>();
        var fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "match.json"));
        await using var server = await StartFake(async context =>
        {
            var request = context.Request;
            requests.Enqueue((request.Method, request.Path + request.QueryString, request.Headers.ContainsKey("X-API-KEY")));
            context.Response.StatusCode = status;
            if (status == 302)
                context.Response.Headers.Location = "/redirected";
            context.Response.ContentType = "application/json; charset=utf-8";
            await context.Response.Body.WriteAsync(fixture, context.RequestAborted);
        });
        await using var service = await ServiceFixture.StartWithServer(path, new Uri(server.Urls.Single()));

        var created = await service.Create(Guid.NewGuid());
        created.Status.Should().Be(202);
        var terminal = await service.WaitTerminal(created.Location!);
        var result = await service.Send("GET", created.Location + "/result");

        requests.Should().ContainSingle().Which.Should().Be(("GET", "/v1/matches/132598836/metadata?disable_steam=true", false));
        ((int?)terminal.Body["attempts"]).Should().Be(1);
        terminal.Code.Should().Be(error);
        if (error is not null)
        {
            ((string?)terminal.Body["state"]).Should().Be("failed");
            (result.Status, result.Code).Should().Be((409, "JOB_FAILED"));
            ((bool?)result.Body["error"]?["retryable"]).Should().BeFalse();
            return;
        }

        ((string?)terminal.Body["state"]).Should().Be("succeeded");
        result.Status.Should().Be(200);
        result.Id.Should().Be(created.Id);
        ((string?)result.Body["match_id"]).Should().Be("132598836");
        ((double?)result.Body["duration_s"]).Should().Be(2535);
        var expected = JsonNode.Parse(fixture)!["match_info"]!["players"]!.AsArray()
            .Select(player => ((int)player!["player_slot"]!, player["account_id"]!.ToString()));
        var actual = result.Body["players"]!.AsArray()
            .Select(player => ((int)player!["player_slot"]!, player["account_id"]!.GetValue<string>()));
        actual.Should().BeEquivalentTo(expected);
    }

    private static async Task<WebApplication> StartFake(RequestDelegate respond)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var server = builder.Build();
        server.Run(respond);
        await server.StartAsync(TestContext.Current.CancellationToken);
        return server;
    }

    public void Dispose() => File.Delete(path);
}
