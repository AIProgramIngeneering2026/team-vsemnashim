#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:project ../src/FairfaxStat.Service/FairfaxStat.Service.csproj

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FairfaxStat.Service;

var database = Path.Combine(Path.GetTempPath(), $"incident-{Guid.NewGuid():N}.sqlite");
var fakeBuilder = WebApplication.CreateBuilder();
fakeBuilder.Logging.ClearProviders();
fakeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
await using var fake = fakeBuilder.Build();
var calls = 0;
fake.MapGet("/v1/matches/{id}/metadata", () =>
{
    Interlocked.Increment(ref calls);
    return Results.NotFound();
});
await fake.StartAsync();

try
{
    await using var api = FairfaxService.Build([], builder =>
    {
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["ConnectionStrings:Jobs"] = null;
        builder.Configuration["Fairfax:DatabasePath"] = database;
        builder.Configuration["Fairfax:DeadlockApiKey"] = null;
        builder.Services.AddHttpClient("Deadlock", client => client.BaseAddress = new Uri(fake.Urls.Single()));
    });
    await api.StartAsync();
    using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/jobs")
    {
        Content = JsonContent.Create(new { operation = "analyze_match", @params = new { match_id = "132598836" } })
    };
    request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var created = await http.SendAsync(request, deadline.Token);
    if (created.StatusCode != HttpStatusCode.Accepted || created.Headers.Location is not { } url)
        throw new InvalidOperationException("Ожидался ответ 202 с адресом Job.");
    while (true)
    {
        await Task.Delay(250, deadline.Token);
        using var status = await http.GetFromJsonAsync<JsonDocument>(url, deadline.Token);
        var job = status!.RootElement;
        if (job.GetProperty("state").GetString() is not ("failed" or "succeeded"))
            continue;
        if (job.GetProperty("state").GetString() != "failed" ||
            job.GetProperty("error").GetProperty("code").GetString() != "MATCH_DATA_UNAVAILABLE" ||
            job.GetProperty("attempts").GetInt32() != 1 || calls != 1)
            throw new InvalidOperationException("Ожидался один вызов и отказ MATCH_DATA_UNAVAILABLE.");
        break;
    }
    await api.StopAsync();
}
finally
{
    await fake.StopAsync();
    File.Delete(database);
}
