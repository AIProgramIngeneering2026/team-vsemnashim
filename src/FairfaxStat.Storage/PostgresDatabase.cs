using FairfaxStat.Core.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FairfaxStat.Storage;

public sealed class PostgresDatabase(string connection) : JobDatabase
{
    private readonly DbContextOptions<PostgresJobsDbContext> options =
        new DbContextOptionsBuilder<PostgresJobsDbContext>().UseNpgsql(connection).Options;

    internal override JobsDbContext Open() => new PostgresJobsDbContext(options);

    public override void Migrate()
    {
        using var db = Open();
        db.Database.Migrate();
    }
}

internal sealed class PostgresJobsDbContext(DbContextOptions<PostgresJobsDbContext> options) : JobsDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        // Reserve the nullable column for the creation request even on a pre-diagnostics build.
        model.Entity<Job>().Property<string>("CreationRequestId").HasColumnName("creation_request_id").IsRequired(false);
    }
}

internal sealed class PostgresDesignTimeFactory : IDesignTimeDbContextFactory<PostgresJobsDbContext>
{
    public PostgresJobsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<PostgresJobsDbContext>().UseNpgsql().Options);
}
