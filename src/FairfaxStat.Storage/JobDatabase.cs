using System.Data.Common;
using FairfaxStat.Core.Results;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Storage;

public abstract class JobDatabase
{
    internal abstract JobsDbContext Open();
    public abstract void Migrate();

    internal Result<T> Execute<T>(Func<JobsDbContext, Result<T>> action) where T : notnull
    {
        try
        {
            using var db = Open();
            return action(db);
        }
        catch (DbUpdateException ex) when (ex.InnerException is DbException cause) { return StorageError<T>(cause); }
        catch (DbException ex) { return StorageError<T>(ex); }
        catch (InvalidOperationException ex) when (ex.InnerException is Npgsql.NpgsqlException cause)
        {
            return StorageError<T>(cause);
        }
    }

    private static Result<T> StorageError<T>(DbException ex) where T : notnull =>
        Result<T>.Fail(ex is SqliteException { SqliteErrorCode: 3 or 5 or 6 or 8 or 10 or 13 or 14 }
            or Npgsql.NpgsqlException { IsTransient: true }
            ? new("STORAGE_UNAVAILABLE", "Хранилище временно недоступно.", true, Details: [new("request", "storage", "unavailable")])
            : new("INTERNAL_ERROR", "Не удалось выполнить операцию хранилища.", true));

    public async Task<bool> IsReadyAsync(CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await using var db = Open();
            // Check the tables used for admission even before the first submission.
            await db.Jobs.AnyAsync(timeout.Token);
            await db.Submissions.AnyAsync(timeout.Token);
            return true;
        }
        catch (InvalidOperationException ex) when (ex.InnerException is DbException)
        {
            return false;
        }
        catch (Exception ex) when (ex is DbException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }
}
