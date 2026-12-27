using System.Text.Json;
using FairfaxStat.Core.Results;

namespace FairfaxStat.Core.Proposals;

public sealed record Proposal(Guid Id, Guid JobId, int Attempt, JsonElement Advice,
    string? Choice, string? Comment, DateTimeOffset? DecidedAt);

public interface IProposalStore
{
    Result<Proposal> Find(Guid jobId, int attempt);
    Result<Proposal> Save(Guid jobId, int attempt, JsonElement advice);
    Result<Proposal> Decide(Guid jobId, int attempt, Guid proposalId, string choice, string comment);
}
