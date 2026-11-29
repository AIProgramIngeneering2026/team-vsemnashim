using System.Globalization;
using Microsoft.Data.Sqlite;

namespace FairfaxStat.Storage;

public sealed class SqliteDatabase(string path)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(path), ForeignKeys = true, DefaultTimeout = 3, Pooling = false
    }.ToString();

    internal SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void Migrate()
    {
        var assembly = typeof(SqliteDatabase).Assembly;
        const string prefix = "FairfaxStat.Storage.Migrations.";
        var scripts = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        using var db = Open();
        using var transaction = db.BeginTransaction(deferred: false);
        foreach (string name in scripts)
        {
            int version = int.Parse(name.AsSpan(prefix.Length, 3), CultureInfo.InvariantCulture);
            if (version > 0)
            {
                using var applied = db.Sql("SELECT COUNT(*) FROM schema_migrations WHERE version = $version", ("version", version));
                if ((long)applied.ExecuteScalar()! != 0)
                    continue;
            }

            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            using var migration = db.Sql(reader.ReadToEnd());
            migration.ExecuteNonQuery();
            if (version > 0)
            {
                using var mark = db.Sql("INSERT INTO schema_migrations(version) VALUES ($version)", ("version", version));
                mark.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }
}

internal static class SqlCommands
{
    internal static SqliteCommand Sql(this SqliteConnection connection, string text,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue("$" + name, value ?? DBNull.Value);
        return command;
    }
}
