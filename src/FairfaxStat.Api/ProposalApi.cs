using System.Text;
using System.Text.Json;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FairfaxStat.Api;

public sealed class ProposalApi(ProposalAgent agent, IProposalStore store, TimeProvider clock, ILogger<ProposalApi> logger)
{
    // JobApi has already resolved the Job with the caller's owner hash.
    internal async Task Handle(HttpContext context, Job job, byte[]? decisionBody)
    {
        if (job.State is not (JobState.Succeeded or JobState.Failed))
        {
            await ApiResponse.Fail(context, ProposalAgent.NotFinished, clock);
            return;
        }

        Result<Proposal> result;
        if (decisionBody is not null)
        {
            result = Decide(job, decisionBody);
        }
        else
        {
            result = store.Find(job.Id, job.Attempts);
            if (context.Request.Method == "POST" && !result.IsSuccess && result.Error.Code == "PROPOSAL_NOT_FOUND")
            {
                var advice = await agent.AnalyzeAsync(job, context.RequestAborted);
                if (!advice.IsSuccess)
                {
                    logger.LogWarning("{event} {correlation_id} {job_id} {reason}", "proposal_refused",
                        context.TraceIdentifier, job.Id, advice.Error.Details.FirstOrDefault()?.Reason ?? advice.Error.Code);
                    await ApiResponse.Fail(context, advice.Error, clock);
                    return;
                }
                result = store.Save(job.Id, job.Attempts, advice.Value);
            }
        }

        if (!result.IsSuccess)
        {
            await ApiResponse.Fail(context, result.Error, clock);
            return;
        }
        var proposal = result.Value;
        var status = proposal.Choice switch { "accept" => "accepted", "reject" => "rejected", _ => "pending" };
        if (context.Request.Method == "POST")
            logger.LogInformation("{event} {correlation_id} {job_id} {proposal_id} {outcome}",
                decisionBody is null ? "proposal_analysis" : "proposal_decision",
                context.TraceIdentifier, job.Id, proposal.Id, status);
        await ApiResponse.Json(context, 200, new
        {
            job_id = job.Id, attempt = proposal.Attempt, proposal_id = proposal.Id, status, advice = proposal.Advice,
            decision = proposal.Choice is null ? null : new
            {
                choice = proposal.Choice, comment = proposal.Comment, decided_at = proposal.DecidedAt?.UtcDateTime
            }
        });
    }

    private Result<Proposal> Decide(Job job, byte[] body)
    {
        static Result<Proposal> Invalid(string field) =>
            Result<Proposal>.Fail(ApiInput.Validation("body", field, "invalid_decision"));
        static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null;

        Guid id;
        string? choice, comment;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 3)
                return Invalid("");
            if (!ApiInput.IsUuid(Text(root, "proposal_id"), out id))
                return Invalid("/proposal_id");
            choice = Text(root, "choice");
            if (choice is not ("accept" or "reject"))
                return Invalid("/choice");
            comment = Text(root, "comment");
            if (string.IsNullOrWhiteSpace(comment) || comment.Contains('\0') || comment.EnumerateRunes().Count() > 500)
                return Invalid("/comment");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Result<Proposal>.Fail(ApiInput.InvalidJson());
        }
        return store.Decide(job.Id, job.Attempts, id, choice, comment);
    }
}
