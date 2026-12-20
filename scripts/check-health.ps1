# Run only on a disposable Compose stack. This stops its database briefly.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

function Get-ApiInstance {
    $id = docker compose ps -q api
    if (-not $id) { throw 'Контейнер api не запущен.' }
    docker inspect --format '{{.Id}} {{.State.StartedAt}} {{.RestartCount}}' $id
}

function Test-Probes([int]$Expected) {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(60)
    do {
        try {
            $live = Invoke-WebRequest "$url/health/live" -SkipHttpErrorCheck -TimeoutSec 6
            $ready = Invoke-WebRequest "$url/health/ready" -SkipHttpErrorCheck -TimeoutSec 6
            if ($live.StatusCode -eq 200 -and $ready.StatusCode -eq $Expected) {
                if ((Get-ApiInstance) -ne $instance) { throw 'Контейнер api перезапущен.' }
                Write-Output "live=$($live.StatusCode) ready=$($ready.StatusCode) api=$instance"
                return
            }
        } catch [System.Net.Http.HttpRequestException] {
            # Docker may expose the port before the application finishes its migrations.
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTimeOffset]::UtcNow -lt $deadline)
    throw "Не получены ответы live=200 и ready=$Expected."
}

Push-Location (Join-Path $PSScriptRoot '..')
try {
    $instance = Get-ApiInstance
    $url = 'http://' + (docker compose port api 8080)
    Test-Probes 200
    try {
        docker compose stop db
        Test-Probes 503
    } finally {
        docker compose start db
    }
    Test-Probes 200
} finally {
    Pop-Location
}
