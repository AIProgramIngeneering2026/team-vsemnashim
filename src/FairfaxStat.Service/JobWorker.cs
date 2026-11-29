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
                var run = await dispatcher.RunAsync(id, stoppingToken);
                if (!run.IsSuccess)
                    logger.LogWarning("Обработка Job {JobId} завершилась с кодом {Code}.", id, run.Error.Code);
            }
        } while (await poll.WaitForNextTickAsync(stoppingToken));
    }

    private void Advance(JobState state, Func<Guid, Result<Job>> transition)
    {
        foreach (var id in Due(state))
        {
            var result = transition(id);
            if (!result.IsSuccess)
                logger.LogWarning("Переход Job {JobId} завершился с кодом {Code}.", id, result.Error.Code);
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
