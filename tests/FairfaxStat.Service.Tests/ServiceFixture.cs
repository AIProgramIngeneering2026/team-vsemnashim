using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FairfaxStat.Service.Tests;

internal sealed class FixtureSource : HttpMessageHandler
{
    private readonly byte[] fixture = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "match.json"));
    internal string? AdditionalMatchId { get; init; }
    internal int Requests;
    internal string? CorrelationId;
    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource? Gate { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Requests);
        CorrelationId = request.Headers.TryGetValues("X-Correlation-ID", out var ids) ? ids.Single() : null;
        Started.TrySetResult();
        if (Gate is not null)
            await Gate.Task.WaitAsync(token);
        static string Url(string id) => $"https://api.deadlock-api.com/v1/matches/{id}/metadata?disable_steam=true";
        if (request.Method != HttpMethod.Get)
            return new(HttpStatusCode.MethodNotAllowed);
        var url = request.RequestUri?.AbsoluteUri;
        var content = fixture;
        if (AdditionalMatchId is { } extra && url == Url(extra))
        {
            var document = JsonNode.Parse(fixture)!;
            document["match_info"]!["match_id"] = ulong.Parse(extra, System.Globalization.CultureInfo.InvariantCulture);
            content = Encoding.UTF8.GetBytes(document.ToJsonString());
        }
        else if (url != Url("132598836"))
            return new(HttpStatusCode.NotFound);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };
        response.Content.Headers.ContentType = new("application/json");
        return response;
    }
}

internal sealed record Reply(int Status, JsonNode Body, string? Location, string CorrelationId)
{
    internal string? Code => Body["error"]?["code"]?.GetValue<string>();
    internal string Id => Body["job_id"]!.GetValue<string>();
}

internal sealed class ServiceFixture(WebApplication app, HttpClient client) : IAsyncDisposable
{
    internal const string Owner = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    internal const string Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    internal const string Body = """{"operation":"analyze_match","params":{"match_id":"132598836"}}""";
    private static readonly OpenApiContract Contract = new();

    internal static Task<ServiceFixture> Start(string path, FixtureSource source, TimeProvider? clock = null,
        ILoggerProvider? logs = null, Action<IServiceCollection>? services = null, DelegatingHandler? handler = null) =>
        StartConfigured(path, client => client.ConfigurePrimaryHttpMessageHandler(() => source), clock, logs, services, handler);

    internal static Task<ServiceFixture> StartWithServer(string path, Uri address) =>
        StartConfigured(path, client => client.ConfigureHttpClient(http => http.BaseAddress = address));

    private static async Task<ServiceFixture> StartConfigured(string path, Action<IHttpClientBuilder> configure,
        TimeProvider? clock = null, ILoggerProvider? logs = null, Action<IServiceCollection>? services = null,
        DelegatingHandler? handler = null)
    {
        var app = FairfaxService.Build([], builder =>
        {
            builder.Configuration["ConnectionStrings:Jobs"] = null;
            builder.Configuration["Fairfax:DatabasePath"] = path;
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            if (logs is not null)
                builder.Logging.AddProvider(logs);
            if (clock is not null)
                builder.Services.AddSingleton(clock);
            builder.Configuration["Fairfax:DeadlockApiKey"] = null;
            configure(builder.Services.AddHttpClient("Deadlock"));
            services?.Invoke(builder.Services);
        });
        await app.StartAsync();
        var client = handler is null ? new HttpClient() : new HttpClient(handler);
        client.BaseAddress = new Uri(app.Urls.Single());
        return new(app, client);
    }

    internal Task<Reply> Create(Guid key, string body = Body, string owner = Owner) =>
        Send("POST", "/api/v1/jobs", owner, body, key.ToString("D"));

    internal async Task<Reply> Send(string method, string url, string? owner = Owner, string? body = null,
        string? key = null, string media = "application/json")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (owner is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        if (key is not null)
            request.Headers.Add("Idempotency-Key", key);
        if (body is not null)
            request.Content = new StringContent(body, Encoding.UTF8, media);
        using var response = await client.SendAsync(request);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Contract.ValidateResponse(response, json);
        var correlationId = response.Headers.GetValues("X-Correlation-ID").Single();
        return new((int)response.StatusCode, json, response.Headers.Location?.OriginalString, correlationId);
    }

    internal async Task<Reply> WaitTerminal(string url)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var reply = await Send("GET", url);
            if (reply.Body["state"]?.GetValue<string>() is "succeeded" or "failed")
                return reply;
            await Task.Delay(100, deadline.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
