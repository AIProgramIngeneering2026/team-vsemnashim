namespace FairfaxStat.Service;

internal sealed class RequestEvents(ILogger<RequestEvents> logger) : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(LogAsync);
        next(app);
    };

    private async Task LogAsync(HttpContext context, RequestDelegate next)
    {
        var correlationId = Guid.NewGuid().ToString("D");
        context.TraceIdentifier = correlationId;
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        try
        {
            await next(context);
        }
        finally
        {
            var method = context.Request.Method is "GET" or "POST" ? context.Request.Method : "other";
            logger.LogInformation("{event} {correlation_id} {job_id} {method} {status}",
                "http_request", correlationId, context.Items["job_id"], method, context.Response.StatusCode);
        }
    }
}
