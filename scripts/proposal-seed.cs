#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false
#:project ../src/FairfaxStat.Service/FairfaxStat.Service.csproj

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FairfaxStat.Core.MatchAnalysis.Metadata;
using FairfaxStat.Core.Results;
using FairfaxStat.Service;

// This small client also builds against P7. Only the demo driver knows the proposal routes.
var database = Environment.GetEnvironmentVariable("FAIRFAX_DEMO_DB");
var secret = Environment.GetEnvironmentVariable("FAIRFAX_DEMO_SECRET");
if (database is null || File.Exists(database) || secret is null)
    throw new InvalidOperationException("Запустите scripts/proposal-demo.cs с новой временной БД.");

var source = new Fixture();
await using var app = FairfaxService.Build([], builder =>
{
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Configuration["ConnectionStrings:Jobs"] = null;
    builder.Configuration["Fairfax:DatabasePath"] = database;
    builder.Configuration["Fairfax:DeadlockApiKey"] = null;
    builder.Services.AddSingleton<IMatchMetadataSource>(source);
});
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
client.DefaultRequestHeaders.Authorization = new("Bearer", secret);
using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/jobs")
{
    Content = JsonContent.Create(new { operation = "analyze_match", @params = new { match_id = "132598836" } })
};
request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
using var created = await client.SendAsync(request, deadline.Token);
if (created.StatusCode != HttpStatusCode.Accepted || created.Headers.Location is not { } url)
    throw new InvalidOperationException("Ожидался 202 с адресом Job.");
JsonElement job;
do
{
    await Task.Delay(250, deadline.Token);
    job = await client.GetFromJsonAsync<JsonElement>(url, deadline.Token);
} while (job.GetProperty("state").GetString() is not ("succeeded" or "failed"));

var report = await client.GetFromJsonAsync<JsonElement>(url + "/result", deadline.Token);
await app.StopAsync();
if (job.GetProperty("state").GetString() != "succeeded" || source.Calls != 1)
    throw new InvalidOperationException("Ожидалась успешная Job с одним вызовом источника.");
File.WriteAllText(database + ".json", JsonSerializer.Serialize(new { job, report }));
Console.WriteLine($"Before: job_id={job.GetProperty("job_id")}, GET /result 200, metadata_calls=1");

sealed class Fixture : IMatchMetadataSource
{
    private readonly byte[] data = File.ReadAllBytes("../tests/FairfaxStat.Core.Tests/Fixtures/match-132598836.json");
    public int Calls;

    public ValueTask<Result<ReadOnlyMemory<byte>>> ReadAsync(string matchId, CancellationToken cancellation,
        string? correlationId = null)
    {
        Interlocked.Increment(ref Calls);
        return ValueTask.FromResult(Result<ReadOnlyMemory<byte>>.Ok(data));
    }
}
