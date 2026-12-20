using FairfaxStat.Service;
using FairfaxStat.Storage;

if (args is ["--import-sqlite", var path])
{
    var connection = Environment.GetEnvironmentVariable("ConnectionStrings__Jobs")
        ?? throw new InvalidOperationException("Задайте ConnectionStrings__Jobs для импорта.");
    var count = SqliteImport.Run(path, new PostgresDatabase(connection));
    Console.WriteLine($"Перенесено Job в PostgreSQL — {count}.");
    return;
}

await using var app = FairfaxService.Build(args);
await app.RunAsync();
