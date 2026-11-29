using FairfaxStat.Service;

await using var app = FairfaxService.Build(args);
await app.RunAsync();
