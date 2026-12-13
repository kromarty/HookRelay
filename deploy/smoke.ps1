param(
    [string]$ApiUrl = "http://localhost:8080",
    [string]$WorkerHealthUrl = "http://localhost:8081",
    [string]$ReceiverHealthUrl = "http://localhost:8082",
    [string]$GrafanaUrl = "http://localhost:3000",
    [string]$AdminKey = $(if ($env:HOOKRELAY_ADMIN_KEY) { $env:HOOKRELAY_ADMIN_KEY } else { "hookrelay-dev-admin-key" }),
    [int]$MetricsTimeoutSeconds = 90
)

$ErrorActionPreference = "Stop"

function Wait-HttpOk {
    param([string]$Url, [int]$TimeoutSeconds = 60)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 3
            if ($resp.StatusCode -eq 200) {
                Write-Host "OK: $Url" -ForegroundColor Green
                return
            }
        }
        catch {
            Start-Sleep -Seconds 1
            continue
        }
        Start-Sleep -Seconds 1
    }

    throw "Timed out waiting for 200 OK from $Url"
}

Write-Host "1. Verifying health endpoints..."
Wait-HttpOk -Url "$ApiUrl/health/live"
Wait-HttpOk -Url "$ApiUrl/health/ready"
Wait-HttpOk -Url "$WorkerHealthUrl/health/live"
Wait-HttpOk -Url "$WorkerHealthUrl/health/ready"
Wait-HttpOk -Url "$ReceiverHealthUrl/health"
Wait-HttpOk -Url "$GrafanaUrl/api/health"

Write-Host "2. Exercising API -> Worker -> SampleReceiver delivery..."
$suffix = Get-Date -Format "yyyyMMdd-HHmmss"
$tenant = Invoke-RestMethod `
    -Method Post `
    -Uri "$ApiUrl/admin/tenants" `
    -Headers @{ "X-Admin-Key" = $AdminKey } `
    -ContentType "application/json" `
    -Body (@{ name = "Smoke Tenant $suffix" } | ConvertTo-Json -Compress)

$authHeaders = @{ Authorization = "Bearer $($tenant.apiKey.secret)" }
$endpoint = Invoke-RestMethod `
    -Method Post `
    -Uri "$ApiUrl/v1/endpoints" `
    -Headers $authHeaders `
    -ContentType "application/json" `
    -Body (@{
        url = "http://sample-receiver:8080/webhook"
        description = "Smoke Receiver"
        eventTypes = @("smoke.*")
        maxConcurrency = 8
    } | ConvertTo-Json -Compress)

$eventResp = Invoke-RestMethod `
    -Method Post `
    -Uri "$ApiUrl/v1/events" `
    -Headers $authHeaders `
    -ContentType "application/json" `
    -Body (@{
        eventType = "smoke.ping"
        payload = @{ ts = $suffix }
    } | ConvertTo-Json -Compress)

$deliveryDeadline = (Get-Date).AddSeconds(20)
$delivered = $false
while ((Get-Date) -lt $deliveryDeadline) {
    $page = Invoke-RestMethod `
        -Method Get `
        -Uri "$ApiUrl/v1/deliveries?eventId=$($eventResp.eventId)" `
        -Headers $authHeaders
    if (@($page.items | Where-Object { $_.status -eq "succeeded" }).Count -eq 1) {
        $delivered = $true
        break
    }
    Start-Sleep -Milliseconds 300
}

if (-not $delivered) {
    throw "Smoke delivery for event $($eventResp.eventId) did not reach 'succeeded'."
}
Write-Host "OK: Delivery succeeded for event $($eventResp.eventId)" -ForegroundColor Green

Write-Host "3. Verifying Grafana dashboard, Prometheus datasource, and live OTLP metrics..."
$pair = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("admin:admin"))
$grafanaHeaders = @{ Authorization = "Basic $pair" }

$dash = Invoke-RestMethod -Uri "$GrafanaUrl/api/dashboards/uid/hookrelay-overview" -Headers $grafanaHeaders
if ($dash.dashboard.title -ne "HookRelay Overview" -or $dash.dashboard.panels.Count -lt 1) {
    throw "Grafana dashboard 'hookrelay-overview' was not provisioned properly."
}

$ds = Invoke-RestMethod -Uri "$GrafanaUrl/api/datasources/uid/prometheus" -Headers $grafanaHeaders
if ($ds.type -ne "prometheus") {
    throw "Grafana Prometheus datasource 'prometheus' not found."
}

$requiredQueries = @(
    "max(hookrelay_deliveries_pending)",
    "max by (status) (hookrelay_endpoints_by_status)",
    "sum by (result) (hookrelay_events_ingested_total)",
    "sum by (outcome, status_class) (hookrelay_deliveries_attempts_total)"
)

$metricsDeadline = (Get-Date).AddSeconds($MetricsTimeoutSeconds)
$allQueriesHaveData = $false
while ((Get-Date) -lt $metricsDeadline) {
    $missing = @()
    foreach ($query in $requiredQueries) {
        $encoded = [Uri]::EscapeDataString($query)
        $res = Invoke-RestMethod -Uri "$GrafanaUrl/api/datasources/proxy/uid/prometheus/api/v1/query?query=$encoded" -Headers $grafanaHeaders
        if ($res.status -ne "success" -or $res.data.result.Count -eq 0) {
            $missing += $query
        }
    }

    if ($missing.Count -eq 0) {
        $allQueriesHaveData = $true
        break
    }

    Start-Sleep -Seconds 3
}

if (-not $allQueriesHaveData) {
    throw "Timed out waiting for Prometheus metrics in Grafana: $($missing -join '; ')"
}
Write-Host "OK: Grafana dashboard '$($dash.dashboard.title)' and all live Prometheus queries verified." -ForegroundColor Green

Write-Host "4. Verifying container logs do not contain leaked secrets..."
$logs = docker compose logs api worker 2>&1 | Out-String
$secretPatterns = @(
    'whsec_[A-Za-z0-9+/=_-]{6,}',
    'v1=[0-9a-fA-F]{64}',
    'hr_live_[A-Za-z0-9_-]{9,}',
    [regex]::Escape($AdminKey),
    'hookrelay_dev'
)

foreach ($pattern in $secretPatterns) {
    if ($logs -match $pattern) {
        throw "Potential secret leak matched pattern '$pattern' in docker compose logs!"
    }
}
Write-Host "OK: Zero secret leaks detected in api/worker logs." -ForegroundColor Green

