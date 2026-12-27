using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Http;

namespace FairfaxStat.Api;

internal static class ApiResponse
{
    internal static object Status(Job job) => new
    {
        job_id = job.Id, operation = job.Operation, match_id = job.Parameters.GetProperty("match_id").GetString(),
        state = job.State switch
        {
            JobState.RetryWait => "retry_wait",
            _ => job.State.ToString().ToLowerInvariant()
        },
        attempts = job.Attempts, max_attempts = Job.MaxAttempts,
        created_at = job.CreatedAt.UtcDateTime, updated_at = job.UpdatedAt.UtcDateTime,
        finished_at = job.FinishedAt?.UtcDateTime, next_attempt_at = job.NextAttemptAt?.UtcDateTime,
        error = PublicError(job.Error), last_error = PublicError(job.LastError), result_url = job.ResultUrl
    };

    private static object? PublicError(Error? error) => error is null ? null : new
    {
        code = error.Code, message = error.Message, retryable = error.Retryable,
        retry_at = error.RetryAt?.UtcDateTime, details = error.Details.Select(d => new { location = d.Location, field = d.Field, reason = d.Reason })
    };

    internal static Task Fail(HttpContext context, Error error, TimeProvider clock)
    {
        int status = error.Code switch
        {
            "INVALID_JSON" or "VALIDATION_ERROR" or "UNKNOWN_TOOL" => 400,
            "UNAUTHORIZED" => 401,
            "JOB_NOT_FOUND" or "ROUTE_NOT_FOUND" or "PROPOSAL_NOT_FOUND" => 404,
            "METHOD_NOT_ALLOWED" => 405,
            "IDEMPOTENCY_CONFLICT" or "RESULT_NOT_READY" or "JOB_FAILED" or "INVALID_JOB_TRANSITION" => 409,
            "JOB_NOT_FINISHED" or "DECISION_CONFLICT" => 409,
            "PAYLOAD_TOO_LARGE" => 413,
            "UNSUPPORTED_MEDIA_TYPE" => 415,
            "AGENT_OUTPUT_INVALID" => 502,
            "STORAGE_UNAVAILABLE" or "QUEUE_FULL" => 503,
            "AGENT_TIMEOUT" => 504,
            _ => 500
        };
        if (status == 500)
            error = new("INTERNAL_ERROR", "Внутренняя ошибка сервиса.", true);
        if (status == 401)
            context.Response.Headers.WWWAuthenticate = "Bearer";
        if (status == 503)
        {
            context.Response.Headers.RetryAfter = "5";
            error = error with { Retryable = true, RetryAt = clock.GetUtcNow().AddSeconds(5) };
        }
        var requestId = ApiInput.IsUuid(context.TraceIdentifier, out var id) ? id : Guid.NewGuid();
        return Json(context, status, new { request_id = requestId, error = PublicError(error) });
    }

    internal static Task Json<T>(HttpContext context, int status, T body)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body, cancellationToken: context.RequestAborted);
    }
}
