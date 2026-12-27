using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FairfaxStat.Api;

public sealed class JobApi(Dispatcher dispatcher, IClientJobStore store, ProposalApi proposals, ILogger<JobApi> logger)
{
    public async Task Handle(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            await Dispatch(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            await Fail(context, ex.StatusCode == 413 ? ApiInput.TooLarge() : ApiInput.InvalidJson());
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            logger.LogError("Ошибка HTTP {correlation_id} ({error_type}).", context.TraceIdentifier, ex.GetType().Name);
            await Fail(context, new("INTERNAL_ERROR", "Внутренняя ошибка сервиса.", true));
        }
    }

    private async Task Dispatch(HttpContext context)
    {
        var request = context.Request;
        var segments = (request.Path.Value ?? "").Split('/');
        bool create = segments is ["", "api", "v1", "jobs"];
        bool status = segments is ["", "api", "v1", "jobs", { Length: > 0 }];
        bool result = segments is ["", "api", "v1", "jobs", { Length: > 0 }, "result"];
        bool proposal = segments is ["", "api", "v1", "jobs", { Length: > 0 }, "proposal"];
        bool decision = segments is ["", "api", "v1", "jobs", { Length: > 0 }, "proposal", "decision"];
        if (!create && !status && !result && !proposal && !decision)
        {
            await Fail(context, new("ROUTE_NOT_FOUND", "Маршрут не найден.", Details: [new("request", "path", "not_found")]));
            return;
        }
        string method = create || decision ? "POST" : "GET";
        if (request.Method != method && !(proposal && request.Method == "POST"))
        {
            context.Response.Headers.Allow = proposal ? "GET, POST" : method;
            await Fail(context, new("METHOD_NOT_ALLOWED", "Метод не поддерживается.", Details: [new("request", "method", "not_allowed")]));
            return;
        }

        byte[] body = [];
        if (create || decision)
        {
            var read = await ApiInput.ReadBody(request, context.RequestAborted);
            if (!read.IsSuccess)
            {
                await Fail(context, read.Error);
                return;
            }
            body = read.Value;
        }
        var owner = ApiInput.Owner(request);
        if (!owner.IsSuccess)
        {
            await Fail(context, owner.Error);
            return;
        }
        if (request.QueryString.HasValue)
        {
            await Fail(context, ApiInput.Validation("query", "query", "unexpected"));
            return;
        }

        if (create)
        {
            await Create(context, owner.Value, body);
            return;
        }
        if (!decision && await request.Body.ReadAsync(new byte[1], context.RequestAborted) > 0)
        {
            await Fail(context, ApiInput.Validation("body", "body", "unexpected"));
            return;
        }
        if (!ApiInput.IsUuid(segments[4], out var id))
        {
            await Fail(context, ApiInput.Validation("path", "job_id", "expected_uuid_v4"));
            return;
        }
        context.Items["job_id"] = id;
        if (result)
        {
            var report = store.GetReport(owner.Value, id);
            if (report.IsSuccess)
                await ApiResponse.Json(context, 200, report.Value);
            else
                await Fail(context, report.Error);
            return;
        }
        var found = store.GetStatus(owner.Value, id);
        if (!found.IsSuccess)
            await Fail(context, found.Error);
        else if (proposal || decision)
            await proposals.Handle(context, found.Value, decision ? body : null);
        else
            await ApiResponse.Json(context, 200, ApiResponse.Status(found.Value));
    }

    private async Task Create(HttpContext context, string owner, byte[] body)
    {
        var keys = context.Request.Headers["Idempotency-Key"];
        if (keys.Count != 1 || !ApiInput.IsUuid(keys[0], out var key))
        {
            await Fail(context, ApiInput.Validation("header", "Idempotency-Key", "expected_uuid_v4"));
            return;
        }
        var input = ApiInput.Parse(body);
        if (!input.IsSuccess)
        {
            await Fail(context, input.Error);
            return;
        }
        var candidate = dispatcher.Prepare(input.Value.Operation, input.Value.Parameters);
        if (!candidate.IsSuccess)
        {
            await Fail(context, candidate.Error);
            return;
        }
        var accepted = store.CreateOrReplay(owner, key, candidate.Value with { CreationRequestId = context.TraceIdentifier });
        if (!accepted.IsSuccess)
        {
            await Fail(context, accepted.Error);
            return;
        }
        var job = accepted.Value.Job;
        context.Items["job_id"] = job.Id;
        context.Response.Headers.Location = $"/api/v1/jobs/{job.Id:D}";
        await ApiResponse.Json(context, accepted.Value.Created ? 202 : 200, ApiResponse.Status(job));
    }

    private Task Fail(HttpContext context, Error error) => ApiResponse.Fail(context, error, store.Clock);
}
