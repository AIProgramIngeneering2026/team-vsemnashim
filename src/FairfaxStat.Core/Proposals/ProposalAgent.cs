using System.Text.Json;
using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Proposals;

// The caller has already checked ownership. This path cannot enqueue or transition a Job.
public sealed class ProposalAgent(ITool<ProposalInput, JsonElement> tool, TimeProvider clock)
{
    public static readonly Error NotFinished = new("JOB_NOT_FINISHED", "Дождитесь завершения задания.", true);

    public async Task<Result<JsonElement>> AnalyzeAsync(Job job, CancellationToken cancellation)
    {
        if (job.Operation != "analyze_match" || job.State is not (JobState.Succeeded or JobState.Failed))
            return Result<JsonElement>.Fail(NotFinished);
        var input = job.State == JobState.Succeeded
            ? new ProposalInput("succeeded", null)
            : new ProposalInput("failed", job.Error!.Code);
        var context = new ToolContext(job.Id, job.Attempts, [MockProposalTool.Key],
            clock.GetUtcNow() + MockProposalTool.Budget, clock);
        using var timeout = new CancellationTokenSource(MockProposalTool.Budget, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var reply = await tool.RunAsync(input, context, linked.Token).AsTask().WaitAsync(linked.Token);
            cancellation.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested || clock.GetUtcNow() >= context.DeadlineAt)
                return Result<JsonElement>.Fail(MockProposalTool.TimeoutError);
            if (!reply.IsSuccess)
                return reply.Error.Code == MockProposalTool.TimeoutError.Code
                    ? Result<JsonElement>.Fail(MockProposalTool.TimeoutError)
                    : Invalid("tool_failed");

            // Validate the original JSON even if a replacement Tool approves its own output.
            if (Advice.Validate(input, reply.Value) is { } reason)
                return Invalid(reason);
            return tool.AcceptsOutput(input, reply.Value, context) ? reply : Invalid("tool_rejected");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Result<JsonElement>.Fail(MockProposalTool.TimeoutError);
        }
        catch (Exception)
        {
            return Invalid("tool_failed");
        }
    }

    private static Result<JsonElement> Invalid(string reason) => Result<JsonElement>.Fail(
        new("AGENT_OUTPUT_INVALID", "Агент не вернул допустимый совет.", true,
            Details: [new("source", "/advice", reason)]));
}
