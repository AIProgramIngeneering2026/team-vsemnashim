using System.Net;
using System.Text.Json;
using FairfaxStat.Api;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.MatchAnalysis;
using FairfaxStat.Core.MatchAnalysis.Metadata;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Storage;

namespace FairfaxStat.Service;

public static class FairfaxService
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        // Default request and HttpClient logs include raw paths, query strings and match IDs.
        builder.Logging.ClearProviders().AddJsonConsole(options =>
        {
            options.UseUtcTimestamp = true;
            options.TimestampFormat = "O";
        });
        builder.Logging.AddFilter((category, _) =>
            category?.StartsWith("FairfaxStat.", StringComparison.Ordinal) == true ||
            category == "Microsoft.Hosting.Lifetime");
        builder.Services.AddSingleton<IStartupFilter, RequestEvents>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<JobDatabase>(sp =>
        {
            if (builder.Configuration.GetConnectionString("Jobs") is { } connection)
                return new PostgresDatabase(connection);
            string path = Path.GetFullPath(builder.Configuration["Fairfax:DatabasePath"] ?? "data/fairfax.sqlite",
                builder.Environment.ContentRootPath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return new SqliteDatabase(path);
        });
        builder.Services.AddSingleton<EfJobStore>();
        builder.Services.AddSingleton<IJobStore>(sp => sp.GetRequiredService<EfJobStore>());
        builder.Services.AddSingleton<IClientJobStore>(sp => sp.GetRequiredService<EfJobStore>());
        builder.Services.AddHttpClient("Deadlock", client =>
        {
            client.BaseAddress = new Uri("https://api.deadlock-api.com/");
            client.Timeout = Timeout.InfiniteTimeSpan; // Dispatcher enforces the budget for the whole streamed response.
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            if (builder.Configuration["Fairfax:DeadlockApiKey"] is { Length: > 0 } key)
                client.DefaultRequestHeaders.Add("X-API-KEY", key);
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        }).AddTypedClient<IMatchMetadataSource, HttpMatchMetadataSource>();
        builder.Services.AddSingleton(sp =>
        {
            var registry = new ToolRegistry();
            AnalyzeMatchOperation.Register(registry, sp.GetRequiredService<IMatchMetadataSource>());
            return registry;
        });
        builder.Services.AddSingleton<Dispatcher>();
        builder.Services.AddSingleton<ITool<ProposalInput, JsonElement>, MockProposalTool>();
        builder.Services.AddSingleton<ProposalAgent>();
        builder.Services.AddSingleton<IProposalStore, ProposalStore>();
        builder.Services.AddSingleton<ProposalApi>();
        builder.Services.AddSingleton<JobApi>();
        builder.Services.AddHostedService<JobWorker>();
        configure?.Invoke(builder);

        var app = builder.Build();
        var database = app.Services.GetRequiredService<JobDatabase>();
        database.Migrate();
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value;
            if (context.Request.Method != "GET" || path is not ("/health/live" or "/health/ready"))
            {
                await next(context);
                return;
            }

            bool available = path == "/health/live" || await database.IsReadyAsync(context.RequestAborted);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = available ? 200 : 503;
            await context.Response.WriteAsync(available ? "ok" : "unavailable", context.RequestAborted);
        });
        app.Run(app.Services.GetRequiredService<JobApi>().Handle);
        return app;
    }
}
