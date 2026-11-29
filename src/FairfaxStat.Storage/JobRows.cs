using System.Collections.Immutable;
using System.Text.Json;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Results;
using Microsoft.Data.Sqlite;

namespace FairfaxStat.Storage;

internal static class JobRows
{
    internal static Job? Find(SqliteConnection db, Guid id, string? owner = null, bool artifacts = false)
    {
        var columns = artifacts ? "j.*, a.snapshot, a.report" : "j.*";
        var join = artifacts ? " LEFT JOIN job_artifacts a ON a.job_id = j.id" : "";
        var scope = owner is null ? "" : " AND EXISTS (SELECT 1 FROM submissions s WHERE s.job_id = j.id AND s.owner_hash = $owner)";
        using var query = db.Sql($"SELECT {columns} FROM jobs j{join} WHERE j.id = $id{scope}",
            ("id", id.ToString("D")), ("owner", owner));
        using var row = query.ExecuteReader();
        if (!row.Read())
            return null;

        string? Text(string field) => row[field] as string;
        DateTimeOffset? Time(string field) => row[field] is long ticks ? new(ticks, TimeSpan.Zero) : null;
        Error? ReadError(string field) => Text(field) is { } json ? JsonSerializer.Deserialize<Error>(json) : null;
        return new Job
        {
            Id = id, Operation = (string)row["operation"],
            Parameters = JsonSerializer.Deserialize<JsonElement>((string)row["parameters"]),
            Versions = JsonSerializer.Deserialize<ImmutableArray<ToolKey>>((string)row["versions"]),
            State = Enum.Parse<JobState>((string)row["state"]), Attempts = Convert.ToInt32(row["attempts"]),
            CreatedAt = Time("created_ticks")!.Value, UpdatedAt = Time("updated_ticks")!.Value,
            FinishedAt = Time("finished_ticks"), NextAttemptAt = Time("next_attempt_ticks"),
            DeadlineAt = Time("deadline_ticks"), LeaseUntil = Time("lease_ticks"),
            RunToken = Text("run_token") is { } raw ? Guid.Parse(raw) : null,
            Error = ReadError("error"), LastError = ReadError("last_error"),
            Artifacts = artifacts && Text("report") is { } report
                ? new(JsonSerializer.Deserialize<JsonElement>((string)row["snapshot"]), JsonSerializer.Deserialize<JsonElement>(report))
                : null
        };
    }

    internal static void Insert(SqliteConnection db, Job job)
    {
        using var insert = db.Sql("""
            INSERT INTO jobs(id, operation, parameters, versions, state, attempts, created_ticks, updated_ticks)
            VALUES($id, $operation, $parameters, $versions, 'Queued', 0, $created, $updated)
            """, ("id", job.Id.ToString("D")), ("operation", job.Operation), ("parameters", job.Parameters.GetRawText()),
            ("versions", JsonSerializer.Serialize(job.Versions)), ("created", job.CreatedAt.UtcTicks), ("updated", job.UpdatedAt.UtcTicks));
        insert.ExecuteNonQuery();
    }

    internal static void SaveTransition(SqliteConnection db, Job job)
    {
        using var update = db.Sql("""
            UPDATE jobs SET state = $state, attempts = $attempts, updated_ticks = $updated,
                finished_ticks = $finished, next_attempt_ticks = $next, run_token = $token,
                deadline_ticks = $deadline, lease_ticks = $lease, error = $error, last_error = $last
            WHERE id = $id
            """, ("state", job.State.ToString()), ("attempts", job.Attempts), ("updated", job.UpdatedAt.UtcTicks),
            ("finished", job.FinishedAt?.UtcTicks), ("next", job.NextAttemptAt?.UtcTicks), ("token", job.RunToken?.ToString("D")),
            ("deadline", job.DeadlineAt?.UtcTicks), ("lease", job.LeaseUntil?.UtcTicks),
            ("error", job.Error is null ? null : JsonSerializer.Serialize(job.Error)),
            ("last", job.LastError is null ? null : JsonSerializer.Serialize(job.LastError)), ("id", job.Id.ToString("D")));
        update.ExecuteNonQuery();

        if (job.Artifacts is { } artifacts)
        {
            using var insert = db.Sql("INSERT INTO job_artifacts(job_id, snapshot, report) VALUES($id, $snapshot, $report)",
                ("id", job.Id.ToString("D")), ("snapshot", artifacts.Snapshot.GetRawText()), ("report", artifacts.Report.GetRawText()));
            insert.ExecuteNonQuery();
        }
    }
}
