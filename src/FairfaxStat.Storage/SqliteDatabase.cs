using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FairfaxStat.Storage;

public sealed class SqliteDatabase(string path) : JobDatabase
{
    private readonly DbContextOptions<JobsDbContext> runtimeOptions = Options(path, SqliteOpenMode.ReadWrite);
    private readonly DbContextOptions<JobsDbContext> migrationOptions = Options(path, SqliteOpenMode.ReadWriteCreate);

    internal override JobsDbContext Open() => new(runtimeOptions);

    internal static DbContextOptions<JobsDbContext> Options(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), Mode = mode, ForeignKeys = true, DefaultTimeout = 3, Pooling = false
        };
        return new DbContextOptionsBuilder<JobsDbContext>().UseSqlite(connection.ToString()).Options;
    }

    public override void Migrate()
    {
        using var db = new JobsDbContext(migrationOptions);
        db.Database.Migrate();
    }
}

internal sealed class JobsDesignTimeFactory : IDesignTimeDbContextFactory<JobsDbContext>
{
    public JobsDbContext CreateDbContext(string[] args) =>
        new(SqliteDatabase.Options("fairfax.sqlite", SqliteOpenMode.ReadWriteCreate));
}
