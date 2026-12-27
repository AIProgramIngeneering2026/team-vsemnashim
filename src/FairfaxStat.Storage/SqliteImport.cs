using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Storage;

public static class SqliteImport
{
    public static int Run(string path, PostgresDatabase target)
    {
        // Upgrade a private snapshot so importing a pre-migration database never mutates the source.
        using var snapshot = new SqliteConnection("Data Source=:memory:");
        snapshot.Open();
        using (var original = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString()))
        {
            original.Open();
            original.BackupDatabase(snapshot);
        }
        using var source = new JobsDbContext(new DbContextOptionsBuilder<JobsDbContext>().UseSqlite(snapshot).Options);
        source.Database.Migrate();

        target.Migrate();
        using var db = target.Open();
        using var transaction = db.Database.BeginTransaction();
        db.Database.ExecuteSqlRaw("LOCK TABLE jobs IN SHARE ROW EXCLUSIVE MODE");
        if (db.Jobs.Any())
            throw new InvalidOperationException("Для импорта нужна пустая база PostgreSQL.");

        int count = 0;
        foreach (var job in source.Jobs.AsNoTracking().Include(j => j.Artifacts)
                     .OrderBy(j => EF.Property<long>(j, "Sequence")))
        {
            // Generate fresh sequence values in the original queue order.
            db.Jobs.Add(job);
            db.SaveChanges();
            db.ChangeTracker.Clear();
            count++;
        }
        foreach (var batch in source.Submissions.AsNoTracking().AsEnumerable().Chunk(100))
        {
            db.Submissions.AddRange(batch);
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }
        foreach (var batch in source.Proposals.AsNoTracking().AsEnumerable().Chunk(100))
        {
            db.Proposals.AddRange(batch);
            db.SaveChanges();
            db.ChangeTracker.Clear();
        }
        transaction.Commit();
        return count;
    }
}
