using System.Text.Json;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Storage;

public sealed class ProposalStore(JobDatabase database, TimeProvider clock) : IProposalStore
{
    private static readonly Error NotFound = new("PROPOSAL_NOT_FOUND", "Предложение не найдено.");

    public Result<Proposal> Find(Guid jobId, int attempt) => database.Execute(db => Find(db, jobId, attempt));

    private static Result<Proposal> Find(JobsDbContext db, Guid jobId, int attempt) =>
        db.Proposals.AsNoTracking().SingleOrDefault(p => p.JobId == jobId && p.Attempt == attempt) is { } proposal
            ? Result<Proposal>.Ok(proposal)
            : Result<Proposal>.Fail(NotFound);

    public Result<Proposal> Save(Guid jobId, int attempt, JsonElement advice) => database.Execute(db =>
    {
        // Both providers enforce uniqueness across processes. Always return the winning row.
        db.Database.ExecuteSql($"""
            INSERT INTO proposals (id, job_id, attempt, advice)
            SELECT {Guid.NewGuid().ToString("D")}, id, attempts, {advice.GetRawText()} FROM jobs
            WHERE id = {jobId.ToString("D")} AND attempts = {attempt} AND state IN ('Succeeded', 'Failed')
            ON CONFLICT (job_id, attempt) DO NOTHING
            """);
        return Find(db, jobId, attempt);
    });

    public Result<Proposal> Decide(Guid jobId, int attempt, Guid proposalId, string choice, string comment) =>
        database.Execute(db =>
        {
            // The predicate is checked by the database when the row is locked, even in a race.
            var now = clock.GetUtcNow();
            db.Proposals.Where(p => p.Id == proposalId && p.JobId == jobId && p.Attempt == attempt && p.Choice == null)
                .ExecuteUpdate(update => update.SetProperty(p => p.Choice, choice)
                    .SetProperty(p => p.Comment, comment).SetProperty(p => p.DecidedAt, now));
            var saved = Find(db, jobId, attempt);
            if (!saved.IsSuccess || saved.Value.Id != proposalId)
                return Result<Proposal>.Fail(NotFound);
            return saved.Value.Choice == choice && saved.Value.Comment == comment
                ? saved
                : Result<Proposal>.Fail(new("DECISION_CONFLICT", "По предложению уже принято другое решение."));
        });
}
