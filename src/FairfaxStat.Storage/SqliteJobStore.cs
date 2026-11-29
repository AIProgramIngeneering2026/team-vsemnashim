using System.Text.Json;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using Microsoft.Data.Sqlite;

namespace FairfaxStat.Storage;

public sealed class SqliteJobStore(SqliteDatabase database, TimeProvider clock) : IClientJobStore
{
    public TimeProvider Clock { get; } = clock;
    private static readonly Error NotFound = new("JOB_NOT_FOUND", "Задача не найдена", Details: [new("path", "job_id", "not_found")]);

    public Result<Job> Get(Guid id) => Read(db => Find(db, id, artifacts: true));
    public Result<Job> GetStatus(string ownerHash, Guid id) => Read(db => Find(db, id, ownerHash));

    private static Result<Job> Find(SqliteConnection db, Guid id, string? owner = null, bool artifacts = false) =>
        JobRows.Find(db, id, owner, artifacts) is { } job ? Result<Job>.Ok(job) : Result<Job>.Fail(NotFound);

    public Result<JsonElement> GetReport(string ownerHash, Guid id) => Read(db =>
    {
        using var query = db.Sql("""
            SELECT j.state, a.report FROM jobs j JOIN submissions s ON s.job_id = j.id
            LEFT JOIN job_artifacts a ON a.job_id = j.id WHERE j.id = $id AND s.owner_hash = $owner
            """, ("id", id.ToString("D")), ("owner", ownerHash));
        using var row = query.ExecuteReader();
        if (!row.Read())
            return Result<JsonElement>.Fail(NotFound);
        return row.GetString(0) switch
        {
            "Succeeded" when !row.IsDBNull(1) => Result<JsonElement>.Ok(JsonSerializer.Deserialize<JsonElement>(row.GetString(1))),
            "Succeeded" => Result<JsonElement>.Fail(new("INTERNAL_ERROR", "Сохранённый отчёт недоступен.", true)),
            "Failed" => Result<JsonElement>.Fail(new("JOB_FAILED", "Обработка завершилась ошибкой.", Details: [new("job", "state", "failed")])),
            _ => Result<JsonElement>.Fail(new("RESULT_NOT_READY", "Отчёт ещё не готов.", true, Details: [new("job", "state", "not_ready")]))
        };
    });

    public Result<Job> Add(Job job) => Write(db => Insert(db, job));

    private static Result<Job> Insert(SqliteConnection db, Job job)
    {
        if (job.State != JobState.Queued || job.Attempts != 0 || JobRows.Find(db, job.Id) is not null)
            return Result<Job>.Fail(new("INVALID_JOB_TRANSITION", "Задание уже принято или выполнялось."));
        using var count = db.Sql("SELECT COUNT(*) FROM jobs WHERE state IN ('Queued','Running','RetryWait')");
        if ((long)count.ExecuteScalar()! >= 100)
            return Result<Job>.Fail(new("QUEUE_FULL", "Очередь заполнена.", true, Details: [new("request", "queue", "full")]));
        JobRows.Insert(db, job);
        return Result<Job>.Ok(job);
    }

    public Result<JobSubmission> CreateOrReplay(string ownerHash, Guid key, Job candidate) => Write(db =>
    {
        using var lookup = db.Sql("SELECT job_id FROM submissions WHERE owner_hash = $owner AND request_key = $key",
            ("owner", ownerHash), ("key", key.ToString("D")));
        if (lookup.ExecuteScalar() is string existingId)
        {
            var existing = JobRows.Find(db, Guid.Parse(existingId))!;
            bool equivalent = existing.Operation == candidate.Operation && JsonElement.DeepEquals(existing.Parameters, candidate.Parameters);
            return equivalent ? Result<JobSubmission>.Ok(new(existing, false)) : Result<JobSubmission>.Fail(new(
                "IDEMPOTENCY_CONFLICT", "Ключ уже использован для другого запроса.", Details: [new("header", "Idempotency-Key", "conflict")]));
        }

        var inserted = Insert(db, candidate);
        if (!inserted.IsSuccess)
            return Result<JobSubmission>.Fail(inserted.Error);
        using var bind = db.Sql("INSERT INTO submissions(owner_hash, request_key, job_id) VALUES($owner, $key, $id)",
            ("owner", ownerHash), ("key", key.ToString("D")), ("id", candidate.Id.ToString("D")));
        bind.ExecuteNonQuery();
        return Result<JobSubmission>.Ok(new(candidate, true));
    });

    public Result<Job> Start(Guid id) => Change(id, (db, job, now) =>
    {
        using var running = db.Sql("SELECT EXISTS(SELECT 1 FROM jobs WHERE state = 'Running')");
        return job.State == JobState.Queued && (long)running.ExecuteScalar()! != 0
            ? Result<Job>.Fail(new("WORKER_BUSY", "Обработчик занят.")) : job.Start(now);
    });
    public Result<Job> Complete(Guid id, Guid token, JobArtifacts artifacts) =>
        Change(id, (_, job, now) => job.Complete(token, artifacts, now));
    public Result<Job> Reject(Guid id, Guid token, Error reason) => Change(id, (_, job, now) => job.Reject(token, reason, now));
    public Result<Job> Requeue(Guid id) => Change(id, (_, job, now) => job.Requeue(now));
    public Result<Job> Recover(Guid id) => Change(id, (_, job, now) => job.Recover(now));

    private Result<Job> Change(Guid id, Func<SqliteConnection, Job, DateTimeOffset, Result<Job>> transition) => Write(db =>
    {
        var current = JobRows.Find(db, id);
        if (current is null)
            return Result<Job>.Fail(NotFound);
        var next = transition(db, current, Clock.GetUtcNow());
        if (next.IsSuccess)
            JobRows.SaveTransition(db, next.Value);
        return next;
    });

    public Result<IReadOnlyList<Guid>> FindDue(JobState state) => Read<IReadOnlyList<Guid>>(db =>
    {
        string condition = state switch
        {
            JobState.Queued => "AND NOT EXISTS (SELECT 1 FROM jobs WHERE state = 'Running') ORDER BY created_ticks, rowid LIMIT 1",
            JobState.RetryWait => "AND next_attempt_ticks <= $now ORDER BY next_attempt_ticks, rowid",
            JobState.Running => "AND lease_ticks <= $now",
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
        using var query = db.Sql($"SELECT id FROM jobs WHERE state = $state {condition}",
            ("state", state.ToString()), ("now", Clock.GetUtcNow().UtcTicks));
        using var rows = query.ExecuteReader();
        var ids = new List<Guid>();
        while (rows.Read())
            ids.Add(Guid.Parse(rows.GetString(0)));
        return Result<IReadOnlyList<Guid>>.Ok(ids);
    });

    private Result<T> Write<T>(Func<SqliteConnection, Result<T>> action) where T : notnull => Read(db =>
    {
        using var transaction = db.BeginTransaction(deferred: false);
        var result = action(db);
        if (result.IsSuccess)
            transaction.Commit();
        return result;
    });

    private Result<T> Read<T>(Func<SqliteConnection, Result<T>> action) where T : notnull
    {
        try
        {
            using var db = database.Open();
            return action(db);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 3 or 5 or 6 or 8 or 10 or 13 or 14)
        {
            return Result<T>.Fail(new("STORAGE_UNAVAILABLE", "Хранилище временно недоступно.", true,
                Details: [new("request", "storage", "unavailable")]));
        }
        catch (SqliteException)
        {
            return Result<T>.Fail(new("INTERNAL_ERROR", "Не удалось выполнить операцию хранилища.", true));
        }
    }
}
