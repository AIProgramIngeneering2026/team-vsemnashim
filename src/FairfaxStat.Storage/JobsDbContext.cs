using System.Collections.Immutable;
using System.Text.Json;
using FairfaxStat.Core.Jobs;
using FairfaxStat.Core.Proposals;
using FairfaxStat.Core.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace FairfaxStat.Storage;

internal class JobsDbContext(DbContextOptions options) : DbContext(options)
{
    internal DbSet<Job> Jobs => Set<Job>();
    internal DbSet<Submission> Submissions => Set<Submission>();
    internal DbSet<Proposal> Proposals => Set<Proposal>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        configuration.Properties<Guid>().HaveConversion<string>();
        configuration.Properties<DateTimeOffset>().HaveConversion<UtcTicks>();
        configuration.Properties<JsonElement>().HaveConversion<JsonText>();
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        var jobs = model.Entity<Job>();
        jobs.ToTable("jobs", table =>
        {
            table.HasCheckConstraint("jobs_state", "state IN ('Queued','Running','RetryWait','Succeeded','Failed')");
            table.HasCheckConstraint("jobs_attempts", "attempts BETWEEN 0 AND 3");
        });
        jobs.Property<long>("Sequence").HasColumnName("sequence").ValueGeneratedOnAdd();
        jobs.HasKey("Sequence");
        jobs.HasAlternateKey(job => job.Id);
        jobs.Property(job => job.Id).HasColumnName("id").ValueGeneratedNever();
        jobs.Property(job => job.CreationRequestId).HasColumnName("creation_request_id");
        jobs.Property(job => job.Operation).HasColumnName("operation");
        jobs.Property(job => job.Parameters).HasColumnName("parameters");
        jobs.Property(job => job.Versions).HasColumnName("versions").HasConversion<JsonValue<ImmutableArray<ToolKey>>>();
        jobs.Property(job => job.State).HasColumnName("state").HasConversion<string>();
        jobs.Property(job => job.Attempts).HasColumnName("attempts");
        jobs.Property(job => job.CreatedAt).HasColumnName("created_ticks");
        jobs.Property(job => job.UpdatedAt).HasColumnName("updated_ticks");
        jobs.Property(job => job.FinishedAt).HasColumnName("finished_ticks");
        jobs.Property(job => job.NextAttemptAt).HasColumnName("next_attempt_ticks");
        jobs.Property(job => job.RunToken).HasColumnName("run_token");
        jobs.Property(job => job.DeadlineAt).HasColumnName("deadline_ticks");
        jobs.Property(job => job.LeaseUntil).HasColumnName("lease_ticks");
        jobs.Property(job => job.Error).HasColumnName("error").HasConversion<JsonValue<Error>>();
        jobs.Property(job => job.LastError).HasColumnName("last_error").HasConversion<JsonValue<Error>>();
        jobs.Ignore(job => job.ResultUrl);
        jobs.HasIndex(job => new { job.State, job.CreatedAt }).HasDatabaseName("jobs_queue");
        jobs.HasIndex(job => job.State).IsUnique().HasFilter("state = 'Running'").HasDatabaseName("jobs_one_worker");

        var submissions = model.Entity<Submission>();
        submissions.ToTable("submissions");
        submissions.HasKey(s => new { s.OwnerHash, s.RequestKey });
        submissions.Property(s => s.OwnerHash).HasColumnName("owner_hash");
        submissions.Property(s => s.RequestKey).HasColumnName("request_key");
        submissions.Property(s => s.JobId).HasColumnName("job_id");
        submissions.HasOne(s => s.Job).WithOne().HasForeignKey<Submission>(s => s.JobId)
            .HasPrincipalKey<Job>(job => job.Id);

        var artifacts = model.Entity<JobArtifacts>();
        artifacts.ToTable("job_artifacts");
        artifacts.Property<Guid>("JobId").HasColumnName("job_id");
        artifacts.HasKey("JobId");
        artifacts.Property(a => a.Snapshot).HasColumnName("snapshot");
        artifacts.Property(a => a.Report).HasColumnName("report");
        jobs.HasOne(job => job.Artifacts).WithOne().HasForeignKey<JobArtifacts>("JobId")
            .HasPrincipalKey<Job>(job => job.Id);

        var proposals = model.Entity<Proposal>();
        proposals.ToTable("proposals", table =>
        {
            table.HasCheckConstraint("proposals_attempt", "attempt BETWEEN 1 AND 3");
            table.HasCheckConstraint("proposals_decision",
                "(choice IS NULL AND decision_comment IS NULL AND decided_ticks IS NULL) OR " +
                "(choice IS NOT NULL AND choice IN ('accept','reject') AND decided_ticks IS NOT NULL " +
                "AND decision_comment IS NOT NULL AND length(trim(decision_comment)) > 0 AND length(decision_comment) <= 500)");
        });
        proposals.HasKey(p => p.Id);
        proposals.Property(p => p.Id).HasColumnName("id").ValueGeneratedNever();
        proposals.Property(p => p.JobId).HasColumnName("job_id");
        proposals.Property(p => p.Attempt).HasColumnName("attempt");
        proposals.Property(p => p.Advice).HasColumnName("advice");
        proposals.Property(p => p.Choice).HasColumnName("choice");
        proposals.Property(p => p.Comment).HasColumnName("decision_comment");
        proposals.Property(p => p.DecidedAt).HasColumnName("decided_ticks");
        proposals.HasIndex(p => new { p.JobId, p.Attempt }).IsUnique();
        proposals.HasOne<Job>().WithMany().HasForeignKey(p => p.JobId).HasPrincipalKey(job => job.Id);
    }

    private sealed class UtcTicks() : ValueConverter<DateTimeOffset, long>(
        time => time.UtcTicks, ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

    private sealed class JsonText() : ValueConverter<JsonElement, string>(
        json => json.GetRawText(), text => JsonSerializer.Deserialize<JsonElement>(text, JsonSerializerOptions.Default));

    private sealed class JsonValue<T>() : ValueConverter<T, string>(
        value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
        text => JsonSerializer.Deserialize<T>(text, JsonSerializerOptions.Default)!);
}

internal sealed class Submission
{
    public required string OwnerHash { get; init; }
    public Guid RequestKey { get; init; }
    public Guid JobId { get; init; }
    public Job Job { get; init; } = null!;
}
