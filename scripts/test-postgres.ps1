# Run against a private throwaway PostgreSQL instance, with a random loopback port.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$previous = $env:FAIRFAX_TEST_POSTGRES
$previousPassword = $env:POSTGRES_PASSWORD
$container = $null
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $container = docker run -d --rm --env POSTGRES_PASSWORD -p 127.0.0.1::5432 postgres:16-alpine
    $port = (docker port $container 5432/tcp).Split(':')[-1]
    $env:FAIRFAX_TEST_POSTGRES = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD;Timeout=3"
    docker exec $container sh -ec 'for i in $(seq 1 45); do pg_isready -q -h 127.0.0.1 -U postgres && exit 0; sleep 1; done; exit 1'
    dotnet test --project tests/FairfaxStat.Service.Tests/FairfaxStat.Service.Tests.csproj --filter-class FairfaxStat.Service.Tests.DatabaseTests --output Detailed
}
finally {
    $env:FAIRFAX_TEST_POSTGRES = $previous
    $env:POSTGRES_PASSWORD = $previousPassword
    if ($container) { docker stop $container | Out-Null }
    Pop-Location
}
