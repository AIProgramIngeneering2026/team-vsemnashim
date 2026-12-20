using FairfaxStat.Core.Execution;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using FairfaxStat.Storage;

namespace FairfaxStat.Service;

public sealed class JobWorker(SqliteJobStore store, Dispatcher dispatcher, ILogger<JobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var clock = store.Clock;
        DateTimeOffset nextRecovery = DateTimeOffset.MinValue;
        using var poll = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        do
        {
            if (clock.GetUtcNow() >= nextRecovery)
            {
                Advance(JobState.Running, store.Recover);
                nextRecovery = clock.GetUtcNow().AddSeconds(5);
            }
            Advance(JobState.RetryWait, store.Requeue);
            foreach (var id in Due(JobState.Queued))
            {
                Job? started = null;
                var run = await dispatcher.RunAsync(id, stoppingToken, job =>
                {
                    started = job;
                    LogJob(job, "job_started", "running");
                });
                if (run.IsSuccess)
                    LogTransition(run.Value);
                else
                    logger.LogWarning("dispatch_error {correlation_id} {job_id} {error_code}",
                        started?.CreationRequestId, id, run.Error.Code);
            }
        } while (await poll.WaitForNextTickAsync(stoppingToken));
    }

    private void LogTransition(Job job)
    {
        switch (job.State)
        {
            case JobState.Succeeded:
                LogJob(job, "job_finished", "succeeded");
                break;
            case JobState.Failed:
                LogJob(job, "job_finished", "failed", job.Error!.Code);
                break;
            case JobState.RetryWait:
                LogJob(job, "job_retry", "retry_wait", job.LastError!.Code);
                break;
        }
    }

    private void LogJob(Job job, string name, string outcome, string? error = null) =>
        logger.Log(error is null ? LogLevel.Information : LogLevel.Warning,
            "{event} {correlation_id} {job_id} {operation} {attempt} {outcome} {error_code}",
            name, job.CreationRequestId, job.Id, job.Operation, job.Attempts, outcome, error);

    private void Advance(JobState state, Func<Guid, Result<Job>> transition)
    {
        foreach (var id in Due(state))
        {
            var result = transition(id);
            if (result.IsSuccess)
                LogTransition(result.Value);
            else
                logger.LogWarning("transition_error {job_id} {error_code}", id, result.Error.Code);
        }
    }

    private IReadOnlyList<Guid> Due(JobState state)
    {
        var found = store.FindDue(state);
        if (found.IsSuccess)
            return found.Value;
        logger.LogWarning("Чтение очереди {State} завершилось с кодом {Code}.", state, found.Error.Code);
        return [];
    }
}
