param(
    [string]$ApiUrl = "http://localhost:8080",
    [string]$WorkerHealthUrl = "http://localhost:8081",
    [string]$ReceiverHealthUrl = "http://localhost:8082",
    [string]$AdminKey = $(if ($env:HOOKRELAY_ADMIN_KEY) { $env:HOOKRELAY_ADMIN_KEY } else { "hookrelay-dev-admin-key" }),
    [int]$EventCount = 20
)

$ErrorActionPreference = "Stop"

function Wait-EndpointReady {
    param([string]$Url, [int]$TimeoutSeconds = 60)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $resp = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec 3
            if ($resp.StatusCode -eq 200) {
                Write-Host "Ready: $Url" -ForegroundColor Green
                return
            }
        }
        catch {
            Start-Sleep -Seconds 1
            continue
        }
        Start-Sleep -Seconds 1
    }

    throw "Timed out waiting for $Url"
}

Write-Host "Checking HookRelay service health..."
Wait-EndpointReady -Url "$ApiUrl/health/ready"
Wait-EndpointReady -Url "$WorkerHealthUrl/health/ready"
Wait-EndpointReady -Url "$ReceiverHealthUrl/health"

$suffix = Get-Date -Format "yyyyMMdd-HHmmss"
$tenantBody = @{ name = "Demo Tenant $suffix" } | ConvertTo-Json -Compress
$tenant = Invoke-RestMethod `
    -Method Post `
    -Uri "$ApiUrl/admin/tenants" `
    -Headers @{ "X-Admin-Key" = $AdminKey } `
    -ContentType "application/json" `
    -Body $tenantBody

Write-Host "Created tenant $($tenant.id) (key prefix: $($tenant.apiKey.prefix))"

$authHeaders = @{ Authorization = "Bearer $($tenant.apiKey.secret)" }
$endpointBody = @{
    url = "http://sample-receiver:8080/webhook"
    description = "Docker SampleReceiver"
    eventTypes = @("order.*", "demo.*")
    maxConcurrency = 8
} | ConvertTo-Json -Compress

$endpoint = Invoke-RestMethod `
    -Method Post `
    -Uri "$ApiUrl/v1/endpoints" `
    -Headers $authHeaders `
    -ContentType "application/json" `
    -Body $endpointBody

Write-Host "Created endpoint $($endpoint.id) -> $($endpoint.url)"
Write-Host "Sending $EventCount events..."

for ($i = 1; $i -le $EventCount; $i++) {
    $eventBody = @{
        eventType = "order.created"
        payload = @{
            orderId = $i
            amount = [Math]::Round(10.0 + ($i * 1.25), 2)
        }
    } | ConvertTo-Json -Compress

    $null = Invoke-RestMethod `
        -Method Post `
        -Uri "$ApiUrl/v1/events" `
        -Headers $authHeaders `
        -ContentType "application/json" `
        -Body $eventBody
}

$deadline = (Get-Date).AddSeconds(15)
$deliveries = @()
while ((Get-Date) -lt $deadline) {
    $page = Invoke-RestMethod `
        -Method Get `
        -Uri "$ApiUrl/v1/deliveries?endpointId=$($endpoint.id)&limit=200" `
        -Headers $authHeaders
    $deliveries = @($page.items)
    $pendingOrInFlight = @($deliveries | Where-Object { $_.status -eq "pending" -or $_.status -eq "in_flight" }).Count
    if ($deliveries.Count -ge $EventCount -and $pendingOrInFlight -eq 0) {
        break
    }
    Start-Sleep -Milliseconds 500
}

$endpointDetails = Invoke-RestMethod `
    -Method Get `
    -Uri "$ApiUrl/v1/endpoints/$($endpoint.id)" `
    -Headers $authHeaders

$grouped = $deliveries | Group-Object status | ForEach-Object { "$($_.Name)=$($_.Count)" }
Write-Host ""
Write-Host "Summary:" -ForegroundColor Cyan
Write-Host "  Endpoint status : $($endpointDetails.status) (consecutiveFailures=$($endpointDetails.consecutiveFailures))"
Write-Host "  Deliveries      : $($grouped -join ', ')"
Write-Host "  Grafana UI      : http://localhost:3000 (admin / admin -> Dashboards -> HookRelay -> HookRelay Overview)"
Write-Host ""
Write-Host "To trigger chaos mode (100% 500 responses + circuit breaker):" -ForegroundColor Yellow
Write-Host '  $env:SAMPLE_RECEIVER_FAILURE_RATE = "1.0"'
Write-Host '  docker compose --profile full up -d sample-receiver'
Write-Host '  .\deploy\demo.ps1 -EventCount 15'
Write-Host ""
Write-Host "To restore healthy receiver:" -ForegroundColor Yellow
Write-Host '  Remove-Item Env:SAMPLE_RECEIVER_FAILURE_RATE -ErrorAction SilentlyContinue'
Write-Host '  docker compose --profile full up -d sample-receiver'

