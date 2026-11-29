using System.Text.Json;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Jobs;

public sealed record JobSubmission(Job Job, bool Created);

public interface IClientJobStore : IJobStore
{
    Result<JobSubmission> CreateOrReplay(string ownerHash, Guid key, Job candidate);
    Result<Job> GetStatus(string ownerHash, Guid id);
    Result<JsonElement> GetReport(string ownerHash, Guid id);
}
