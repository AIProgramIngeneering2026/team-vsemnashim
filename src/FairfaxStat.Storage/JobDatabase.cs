using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace FairfaxStat.Storage;

public abstract class JobDatabase
{
    internal abstract JobsDbContext Open();
    public abstract void Migrate();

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
