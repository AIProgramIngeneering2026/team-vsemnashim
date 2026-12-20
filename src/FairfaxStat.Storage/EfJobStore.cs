using System.Data.Common;
using System.Text.Json;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Storage;

public sealed class EfJobStore(JobDatabase database, TimeProvider clock) : IClientJobStore
{
    public TimeProvider Clock { get; } = clock;
    private static readonly Error NotFound = new("JOB_NOT_FOUND", "Задача не найдена", Details: [new("path", "job_id", "not_found")]);

    public Result<Job> Get(Guid id) => Read(db =>
        Found(db.Jobs.AsNoTracking().Include(job => job.Artifacts).SingleOrDefault(job => job.Id == id)));

    public Result<Job> GetStatus(string ownerHash, Guid id) => Read(db =>
        Found(Owned(db, ownerHash, id).Select(s => s.Job).SingleOrDefault()));

    private static IQueryable<Submission> Owned(JobsDbContext db, string ownerHash, Guid id) =>
        db.Submissions.AsNoTracking().Where(s => s.OwnerHash == ownerHash && s.JobId == id);

    private static Result<Job> Found(Job? job) => job is null ? Result<Job>.Fail(NotFound) : Result<Job>.Ok(job);

    public Result<JsonElement> GetReport(string ownerHash, Guid id) => Read(db =>
    {
        var result = Owned(db, ownerHash, id).Select(s => new
        {
            s.Job.State, Report = s.Job.Artifacts == null ? (JsonElement?)null : s.Job.Artifacts.Report
        }).SingleOrDefault();
        if (result is null)
            return Result<JsonElement>.Fail(NotFound);
        return result.State switch
        {
            JobState.Succeeded when result.Report is { } report => Result<JsonElement>.Ok(report),
            JobState.Succeeded => Result<JsonElement>.Fail(new("INTERNAL_ERROR", "Сохранённый отчёт недоступен.", true)),
            JobState.Failed => Result<JsonElement>.Fail(new("JOB_FAILED", "Обработка завершилась ошибкой.", Details: [new("job", "state", "failed")])),
            _ => Result<JsonElement>.Fail(new("RESULT_NOT_READY", "Отчёт ещё не готов.", true, Details: [new("job", "state", "not_ready")]))
        };
    });

    public Result<Job> Add(Job job) => Write(db => Insert(db, job));

    private static Result<Job> Insert(JobsDbContext db, Job job)
    {
        if (job.State != JobState.Queued || job.Attempts != 0 || db.Jobs.Any(j => j.Id == job.Id))
            return Result<Job>.Fail(new("INVALID_JOB_TRANSITION", "Задание уже принято или выполнялось."));
        if (db.Jobs.Count(j => j.State == JobState.Queued || j.State == JobState.Running || j.State == JobState.RetryWait) >= 100)
            return Result<Job>.Fail(new("QUEUE_FULL", "Очередь заполнена.", true, Details: [new("request", "queue", "full")]));
        db.Jobs.Add(job);
        return Result<Job>.Ok(job);
    }

    public Result<JobSubmission> CreateOrReplay(string ownerHash, Guid key, Job candidate) => Write(db =>
    {
        var existing = db.Submissions.AsNoTracking().Where(s => s.OwnerHash == ownerHash && s.RequestKey == key)
            .Select(s => s.Job).SingleOrDefault();
        if (existing is not null)
        {
            bool equivalent = existing.Operation == candidate.Operation && JsonElement.DeepEquals(existing.Parameters, candidate.Parameters);
            return equivalent ? Result<JobSubmission>.Ok(new(existing, false)) : Result<JobSubmission>.Fail(new(
                "IDEMPOTENCY_CONFLICT", "Ключ уже использован для другого запроса.", Details: [new("header", "Idempotency-Key", "conflict")]));
        }

        var inserted = Insert(db, candidate);
        if (!inserted.IsSuccess)
            return Result<JobSubmission>.Fail(inserted.Error);
        db.Submissions.Add(new Submission { OwnerHash = ownerHash, RequestKey = key, JobId = candidate.Id });
        return Result<JobSubmission>.Ok(new(candidate, true));
    });

    public Result<Job> Start(Guid id) => Change(id, (db, job, now) =>
        job.State == JobState.Queued && db.Jobs.Any(j => j.State == JobState.Running)
            ? Result<Job>.Fail(new("WORKER_BUSY", "Обработчик занят.")) : job.Start(now));

    public Result<Job> Complete(Guid id, Guid token, JobArtifacts artifacts) =>
        Change(id, (_, job, now) => job.Complete(token, artifacts, now));
    public Result<Job> Reject(Guid id, Guid token, Error reason) => Change(id, (_, job, now) => job.Reject(token, reason, now));
    public Result<Job> Requeue(Guid id) => Change(id, (_, job, now) => job.Requeue(now));
    public Result<Job> Recover(Guid id) => Change(id, (_, job, now) => job.Recover(now));

    private Result<Job> Change(Guid id, Func<JobsDbContext, Job, DateTimeOffset, Result<Job>> transition) => Write(db =>
    {
        var current = db.Jobs.SingleOrDefault(job => job.Id == id);
        if (current is null)
            return Result<Job>.Fail(NotFound);
        var next = transition(db, current, Clock.GetUtcNow());
        if (next.IsSuccess)
        {
            var entry = db.Entry(current);
            entry.CurrentValues.SetValues(next.Value);
            if (next.Value.Artifacts is { } artifacts)
                entry.Reference(job => job.Artifacts).CurrentValue = artifacts;
        }
        return next;
    });

    public Result<IReadOnlyList<Guid>> FindDue(JobState state) => Read<IReadOnlyList<Guid>>(db =>
    {
        var now = Clock.GetUtcNow();
        var jobs = db.Jobs.Where(job => job.State == state);
        var due = state switch
        {
            JobState.Queued => jobs.Where(_ => !db.Jobs.Any(job => job.State == JobState.Running))
                .OrderBy(job => job.CreatedAt).ThenBy(job => EF.Property<long>(job, "Sequence")).Take(1),
            JobState.RetryWait => jobs.Where(job => job.NextAttemptAt <= now)
                .OrderBy(job => job.NextAttemptAt).ThenBy(job => EF.Property<long>(job, "Sequence")),
            JobState.Running => jobs.Where(job => job.LeaseUntil <= now)
                .OrderBy(job => job.LeaseUntil).ThenBy(job => EF.Property<long>(job, "Sequence")),
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        return Result<IReadOnlyList<Guid>>.Ok(due.Select(job => job.Id).ToArray());
    });

    private Result<T> Write<T>(Func<JobsDbContext, Result<T>> action) where T : notnull => Read(db =>
    {
        // Reserve the writer before reading capacity, replay keys or attempt ownership.
        using var transaction = db.Database.BeginTransaction();
        if (db.Database.IsNpgsql())
            db.Database.ExecuteSqlRaw("LOCK TABLE jobs IN SHARE ROW EXCLUSIVE MODE");
        var result = action(db);
        if (result.IsSuccess)
        {
            db.SaveChanges();
            transaction.Commit();
        }
        return result;
    });

    private static Result<T> StorageError<T>(DbException ex) where T : notnull =>
        Result<T>.Fail(ex is SqliteException { SqliteErrorCode: 3 or 5 or 6 or 8 or 10 or 13 or 14 }
            or Npgsql.NpgsqlException { IsTransient: true }
            ? new("STORAGE_UNAVAILABLE", "Хранилище временно недоступно.", true, Details: [new("request", "storage", "unavailable")])
            : new("INTERNAL_ERROR", "Не удалось выполнить операцию хранилища.", true));

    private Result<T> Read<T>(Func<JobsDbContext, Result<T>> action) where T : notnull
    {
        try
        {
            using var db = database.Open();
            return action(db);
        }
        catch (DbUpdateException ex) when (ex.InnerException is DbException cause) { return StorageError<T>(cause); }
        catch (DbException ex) { return StorageError<T>(ex); }
        catch (InvalidOperationException ex) when (ex.InnerException is Npgsql.NpgsqlException cause)
        {
            return StorageError<T>(cause);
        }
    }
}
