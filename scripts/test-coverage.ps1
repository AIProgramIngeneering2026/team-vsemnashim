[CmdletBinding()]
param([ValidateRange(0, 100)][int]$MinimumLineCoverage = 80)

$ErrorActionPreference = 'Stop'
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $run = Join-Path (Get-Location) ('artifacts/coverage/' + [guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path $run
    dotnet tool restore
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить dotnet-coverage.' }

    dotnet test --solution FairfaxStat.sln --configuration Release --results-directory $run --coverage --coverage-settings (Join-Path (Get-Location) 'tests/coverage.config')
    if ($LASTEXITCODE -ne 0) { throw 'Ошибка сборки или тестов.' }

    # Newer SDKs can write an aggregate under merged/ alongside the per-project reports.
    $mergedPrefix = (Join-Path $run 'merged') + [IO.Path]::DirectorySeparatorChar
    $reports = @(Get-ChildItem -LiteralPath $run -Recurse -File -Filter '*.coverage' | Where-Object {
        -not $_.FullName.StartsWith($mergedPrefix, [StringComparison]::Ordinal)
    })
    $projectCount = @(Get-ChildItem tests -Recurse -File -Filter '*.Tests.csproj').Count
    if ($reports.Count -ne $projectCount -or $reports.Count -eq 0) {
        throw "Получено отчётов: $($reports.Count), тестовых проектов: $projectCount."
    }

    $output = Join-Path $run 'coverage.cobertura.xml'
    dotnet tool run dotnet-coverage -- merge @($reports.FullName) --output $output --output-format cobertura
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось объединить отчёты покрытия.' }

    [xml]$report = Get-Content -Raw -LiteralPath $output
    $packages = @($report.coverage.packages.package | ForEach-Object { $_.name })
    foreach ($module in 'FairfaxStat.Core', 'FairfaxStat.Api', 'FairfaxStat.Storage', 'FairfaxStat.Service') {
        if ($module -notin $packages) { throw "В отчёте отсутствует $module." }
    }
    $covered = [long]$report.coverage.'lines-covered'
    $total = [long]$report.coverage.'lines-valid'
    if ($total -le 0) { throw 'В отчёте нет измеренных строк.' }
    Write-Host ('Покрытие строк: {0}/{1} ({2:F2}%). Порог: {3}%. Отчёт: {4}' -f $covered, $total, (100 * $covered / $total), $MinimumLineCoverage, $output)
    if (100 * $covered -lt $MinimumLineCoverage * $total) { throw 'Покрытие ниже порога.' }
}
finally {
    Pop-Location
}
