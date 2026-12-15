param(
    [ValidateSet("ingest", "e2e", "drain", "all")]
    [string]$Scenario = "all",
    [string]$ApiUrl = "",
    [string]$AdminKey = $(if ($env:HOOKRELAY_ADMIN_KEY) { $env:HOOKRELAY_ADMIN_KEY } else { "hookrelay-dev-admin-key" }),
    [string]$TargetUrl = "http://sample-receiver:8080/webhook",
    [string]$ComposeProject = "hookrelay",
    [string]$K6Image = "grafana/k6:2.4.0",
    [int]$IngestRps = 500,
    [int]$E2eRps = 320,
    [int]$DrainEvents = 4000,
    [int]$DrainWorkers = 1,
    [switch]$UseTuned,
    [double]$MinDeliveryRps = -1,
    [string]$Duration = "30s",
    [int]$EndpointCount = 8,
    [int]$EndpointMaxConcurrency = 8,
    [int]$DrainTimeoutSeconds = 120,
    [switch]$UseDockerK6
)

$ErrorActionPreference = "Stop"

$loadtestsDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $loadtestsDir
$composeFile = Join-Path $repoRoot "docker-compose.yml"
$scaleComposeFile = Join-Path $loadtestsDir "docker-compose.scale.yml"
$tunedComposeFile = Join-Path $loadtestsDir "docker-compose.tuned.yml"
$composeFiles = @("-f", $composeFile, "-f", $scaleComposeFile)
if ($UseTuned) {
    $composeFiles += @("-f", $tunedComposeFile)
}
$k6Cmd = Get-Command k6 -ErrorAction SilentlyContinue
$useDocker = $UseDockerK6 -or ($null -eq $k6Cmd)

if ([string]::IsNullOrWhiteSpace($ApiUrl)) {
    $ApiUrl = if ($useDocker) { "http://api:8080" } else { "http://localhost:8080" }
}

function Invoke-K6Script {
    param(
        [string]$ScriptName,
        [hashtable]$EnvVars
    )

    Write-Host ""
    Write-Host "=== Running k6 scenario: $ScriptName (Project=$ComposeProject, API=$ApiUrl, Duration=$Duration) ===" -ForegroundColor Cyan

    if (-not $useDocker) {
        $prevValues = @{}
        foreach ($key in $EnvVars.Keys) {
            $prevValues[$key] = [Environment]::GetEnvironmentVariable($key, "Process")
            [Environment]::SetEnvironmentVariable($key, [string]$EnvVars[$key], "Process")
        }

        $prevPref = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $scriptPath = Join-Path $loadtestsDir $ScriptName
            $output = & $k6Cmd.Source run --quiet $scriptPath 2>&1
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prevPref
            foreach ($key in $EnvVars.Keys) {
                [Environment]::SetEnvironmentVariable($key, $prevValues[$key], "Process")
            }
        }
    }
    else {
        $networkName = "${ComposeProject}_default"
        $dockerArgs = @("run", "--rm", "--network", $networkName, "-v", "${loadtestsDir}:/scripts:ro")
        foreach ($key in $EnvVars.Keys) {
            $dockerArgs += "-e"
            $dockerArgs += "$key=$($EnvVars[$key])"
        }
        $dockerArgs += $K6Image
        $dockerArgs += "run"
        $dockerArgs += "--quiet"
        $dockerArgs += "/scripts/$ScriptName"

        $prevPref = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        try {
            $output = & docker @dockerArgs 2>&1
            $exitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $prevPref
        }
    }

    foreach ($line in $output) {
        Write-Host $line
    }

    $tenantId = $null
    foreach ($line in $output) {
        if ($line -match 'LOADTEST_TENANT_ID=([0-9a-fA-F-]+)') {
            $tenantId = $Matches[1]
            break
        }
    }

    return [pscustomobject]@{
        ExitCode = $exitCode
        TenantId = $tenantId
    }
}

function Wait-ApiReady {
    param([string]$HealthUri)

    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try {
            $resp = Invoke-WebRequest -Uri $HealthUri -UseBasicParsing -TimeoutSec 2
            if ($resp.StatusCode -eq 200) {
                return
            }
        }
        catch {
            # API still starting
        }
        Start-Sleep -Milliseconds 500
    }

    throw "Timed out waiting for API readiness at $HealthUri"
}

function Wait-TenantDrain {
    param(
        [string]$TenantId,
        [int]$TimeoutSeconds
    )

    if ([string]::IsNullOrWhiteSpace($TenantId)) {
        return
    }

    Write-Host "Waiting for deliveries of tenant $TenantId to drain..."
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $sql = "SELECT COUNT(*) FROM deliveries WHERE tenant_id = '$TenantId'::uuid AND status IN ('pending', 'in_flight');"
        $remainingRaw = ($sql | docker compose -p $ComposeProject -f $composeFile exec -T postgres psql -U hookrelay -d hookrelay -t -A).Trim()
        if ([int]$remainingRaw -eq 0) {
            Write-Host "Tenant queue drained." -ForegroundColor Green
            return
        }
        Start-Sleep -Seconds 1
    }

    throw "Timed out waiting for tenant $TenantId deliveries to drain."
}

function Show-TenantSqlSummary {
    param([string]$TenantId)

    if ([string]::IsNullOrWhiteSpace($TenantId)) {
        return $null
    }

    $sql = @"
WITH ev AS (
    SELECT COUNT(*) AS total_events,
           MIN(created_at) AS min_ev_at,
           MAX(created_at) AS max_ev_at
    FROM events
    WHERE tenant_id = '$TenantId'::uuid
)
SELECT
    ev.total_events,
    COUNT(*) AS total_deliveries,
    COUNT(*) FILTER (WHERE d.status = 'succeeded') AS succeeded,
    COUNT(*) FILTER (WHERE d.status = 'failed') AS failed,
    COUNT(*) FILTER (WHERE d.status IN ('pending', 'in_flight')) AS remaining,
    COUNT(*) FILTER (WHERE d.attempt_count > 1) AS multi_attempt_deliveries,
    ROUND(
        ev.total_events::numeric /
        NULLIF(EXTRACT(EPOCH FROM (ev.max_ev_at - ev.min_ev_at)), 0),
        2
    ) AS real_ingest_events_per_sec,
    ROUND(
        (COUNT(*) FILTER (WHERE d.status = 'succeeded'))::numeric /
        NULLIF(EXTRACT(EPOCH FROM (MAX(d.completed_at) - MIN(da.started_at))), 0),
        2
    ) AS sustained_deliveries_per_sec,
    ROUND((PERCENTILE_CONT(0.50) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (da.started_at - e.created_at)) * 1000))::numeric, 2) AS first_attempt_p50_ms,
    ROUND((PERCENTILE_CONT(0.95) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (da.started_at - e.created_at)) * 1000))::numeric, 2) AS first_attempt_p95_ms,
    ROUND((PERCENTILE_CONT(0.99) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (da.started_at - e.created_at)) * 1000))::numeric, 2) AS first_attempt_p99_ms,
    ROUND((MAX(EXTRACT(EPOCH FROM (da.started_at - e.created_at)) * 1000))::numeric, 2) AS first_attempt_max_ms,
    ROUND((PERCENTILE_CONT(0.50) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (d.completed_at - e.created_at)) * 1000))::numeric, 2) AS completed_p50_ms,
    ROUND((PERCENTILE_CONT(0.95) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (d.completed_at - e.created_at)) * 1000))::numeric, 2) AS completed_p95_ms,
    ROUND((PERCENTILE_CONT(0.99) WITHIN GROUP (ORDER BY EXTRACT(EPOCH FROM (d.completed_at - e.created_at)) * 1000))::numeric, 2) AS completed_p99_ms
FROM deliveries d
JOIN events e ON e.id = d.event_id
CROSS JOIN ev
LEFT JOIN delivery_attempts da ON da.delivery_id = d.id AND da.attempt_no = 1
WHERE d.tenant_id = '$TenantId'::uuid
GROUP BY ev.total_events, ev.min_ev_at, ev.max_ev_at;
"@

    Write-Host ""
    Write-Host "=== PostgreSQL Delivery Summary (tenant $TenantId) ===" -ForegroundColor Yellow
    $sql | docker compose -p $ComposeProject -f $composeFile exec -T postgres psql -U hookrelay -d hookrelay -x | Out-Host

    $intervalSql = @"
WITH bounds AS (
    SELECT MIN(created_at) AS t0
    FROM events
    WHERE tenant_id = '$TenantId'::uuid
),
ing AS (
    SELECT FLOOR(EXTRACT(EPOCH FROM (e.created_at - b.t0)) / 5.0)::int AS bucket,
           COUNT(*) AS cnt
    FROM events e CROSS JOIN bounds b
    WHERE e.tenant_id = '$TenantId'::uuid
    GROUP BY 1
),
del AS (
    SELECT FLOOR(EXTRACT(EPOCH FROM (d.completed_at - b.t0)) / 5.0)::int AS bucket,
           COUNT(*) AS cnt
    FROM deliveries d CROSS JOIN bounds b
    WHERE d.tenant_id = '$TenantId'::uuid
      AND d.status = 'succeeded'
      AND d.completed_at IS NOT NULL
    GROUP BY 1
),
all_buckets AS (
    SELECT bucket FROM ing
    UNION
    SELECT bucket FROM del
)
SELECT
    (ab.bucket * 5) AS from_sec,
    ((ab.bucket + 1) * 5) AS to_sec,
    ROUND(COALESCE(i.cnt, 0) / 5.0, 1) AS ingest_per_sec,
    ROUND(COALESCE(d.cnt, 0) / 5.0, 1) AS delivered_per_sec
FROM all_buckets ab
LEFT JOIN ing i ON i.bucket = ab.bucket
LEFT JOIN del d ON d.bucket = ab.bucket
ORDER BY ab.bucket;
"@

    Write-Host "=== 5-Second Intervals (events.created_at vs deliveries.completed_at) ===" -ForegroundColor Yellow
    $intervalSql | docker compose -p $ComposeProject -f $composeFile exec -T postgres psql -U hookrelay -d hookrelay | Out-Host

    $statsSql = @"
SELECT
    COALESCE(ROUND(((COUNT(*) FILTER (WHERE d.status = 'succeeded'))::numeric / NULLIF(EXTRACT(EPOCH FROM (MAX(d.completed_at) - MIN(da.started_at))), 0)), 2), 0),
    COUNT(*) FILTER (WHERE d.status = 'succeeded'),
    COUNT(*) FILTER (WHERE d.status = 'failed'),
    COUNT(*) FILTER (WHERE d.status IN ('pending', 'in_flight')),
    COUNT(*)
FROM deliveries d
LEFT JOIN delivery_attempts da ON da.delivery_id = d.id AND da.attempt_no = 1
WHERE d.tenant_id = '$TenantId'::uuid;
"@
    $statsRaw = ($statsSql | docker compose -p $ComposeProject -f $composeFile exec -T postgres psql -U hookrelay -d hookrelay -t -A -F "|").Trim()
    $parts = $statsRaw -split '\|'
    $parsedRate = 0.0
    $succeeded = 0
    $failedCount = 0
    $remaining = 0
    $totalDeliveries = 0
    if ($parts.Length -ge 5) {
        [void][double]::TryParse($parts[0], [System.Globalization.NumberStyles]::Any, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$parsedRate)
        [void][int]::TryParse($parts[1], [ref]$succeeded)
        [void][int]::TryParse($parts[2], [ref]$failedCount)
        [void][int]::TryParse($parts[3], [ref]$remaining)
        [void][int]::TryParse($parts[4], [ref]$totalDeliveries)
    }

    return [pscustomobject]@{
        SustainedDeliveriesPerSec = $parsedRate
        Succeeded                 = $succeeded
        Failed                    = $failedCount
        Remaining                 = $remaining
        TotalDeliveries           = $totalDeliveries
    }
}

$failed = $false

if ($Scenario -in @("ingest", "all")) {
    $ingestResult = Invoke-K6Script -ScriptName "ingest.js" -EnvVars @{
        API_URL                  = $ApiUrl
        ADMIN_KEY                = $AdminKey
        TARGET_URL               = $TargetUrl
        ENDPOINT_COUNT           = 1
        ENDPOINT_MAX_CONCURRENCY = $EndpointMaxConcurrency
        TARGET_RPS               = $IngestRps
        DURATION                 = $Duration
    }

    if ($ingestResult.TenantId) {
        try {
            Wait-TenantDrain -TenantId $ingestResult.TenantId -TimeoutSeconds $DrainTimeoutSeconds
        }
        catch {
            Write-Warning $_.Exception.Message
            $failed = $true
        }
        finally {
            $null = Show-TenantSqlSummary -TenantId $ingestResult.TenantId
        }
    }

    if ($ingestResult.ExitCode -ne 0) {
        Write-Warning "k6 ingest.js exited with code $($ingestResult.ExitCode) (threshold or execution check failed)."
        $failed = $true
    }
}

if ($Scenario -in @("e2e", "all")) {
    $e2eResult = Invoke-K6Script -ScriptName "e2e.js" -EnvVars @{
        API_URL                  = $ApiUrl
        ADMIN_KEY                = $AdminKey
        TARGET_URL               = $TargetUrl
        ENDPOINT_COUNT           = $EndpointCount
        ENDPOINT_MAX_CONCURRENCY = $EndpointMaxConcurrency
        TARGET_RPS               = $E2eRps
        DURATION                 = $Duration
    }

    $e2eSummary = $null
    if ($e2eResult.TenantId) {
        try {
            Wait-TenantDrain -TenantId $e2eResult.TenantId -TimeoutSeconds $DrainTimeoutSeconds
        }
        catch {
            Write-Warning $_.Exception.Message
            $failed = $true
        }
        finally {
            $e2eSummary = Show-TenantSqlSummary -TenantId $e2eResult.TenantId
        }
    }

    $effectiveMinDeliveryRps = if ($MinDeliveryRps -ge 0) {
        $MinDeliveryRps
    } elseif ($E2eRps -ge 300) {
        300.0
    } else {
        0.0
    }

    if ($effectiveMinDeliveryRps -gt 0 -and $null -ne $e2eSummary) {
        if ($e2eSummary.SustainedDeliveriesPerSec -lt $effectiveMinDeliveryRps) {
            Write-Warning "Sustained delivery throughput $($e2eSummary.SustainedDeliveriesPerSec) del/s is below target $effectiveMinDeliveryRps del/s."
            $failed = $true
        }
    }

    if ($e2eResult.ExitCode -ne 0) {
        Write-Warning "k6 e2e.js exited with code $($e2eResult.ExitCode) (threshold or execution check failed)."
        $failed = $true
    }
}

if ($Scenario -eq "drain") {
    Write-Host "Building/updating stack and stopping workers for backlog accumulation (project=$ComposeProject, tuned=$UseTuned)..." -ForegroundColor Cyan
    & docker compose -p $ComposeProject @composeFiles --profile full up -d --build --scale worker=0 | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to scale worker=0 for backlog accumulation."
    }

    $healthBase = if ($ApiUrl -match '^http://api(:\d+)?$') { "http://127.0.0.1:8080" } else { $ApiUrl.TrimEnd('/') }
    Wait-ApiReady -HealthUri "$healthBase/health/ready"

    $drainSeedResult = Invoke-K6Script -ScriptName "drain.js" -EnvVars @{
        API_URL                  = $ApiUrl
        ADMIN_KEY                = $AdminKey
        TARGET_URL               = $TargetUrl
        ENDPOINT_COUNT           = $EndpointCount
        ENDPOINT_MAX_CONCURRENCY = $EndpointMaxConcurrency
        TOTAL_EVENTS             = $DrainEvents
    }

    if ($drainSeedResult.ExitCode -ne 0) {
        Write-Warning "k6 drain.js exited with code $($drainSeedResult.ExitCode)."
        $failed = $true
    }

    $drainSummary = $null
    if ($drainSeedResult.TenantId) {
        try {
            Write-Host "Starting $DrainWorkers worker(s) to drain backlog..." -ForegroundColor Cyan
            & docker compose -p $ComposeProject @composeFiles --profile full up -d --scale worker=$DrainWorkers | Out-Host
            if ($LASTEXITCODE -ne 0) {
                throw "Failed to scale worker=$DrainWorkers."
            }

            Wait-TenantDrain -TenantId $drainSeedResult.TenantId -TimeoutSeconds $DrainTimeoutSeconds
        }
        catch {
            Write-Warning $_.Exception.Message
            $failed = $true
        }
        finally {
            $drainSummary = Show-TenantSqlSummary -TenantId $drainSeedResult.TenantId
            Write-Host "Note: deliveries.locked_by is cleared on completion; inspect per-worker split in Prometheus:" -ForegroundColor DarkGray
            Write-Host "  docker compose -p $ComposeProject exec -T lgtm curl -s 'http://localhost:9090/api/v1/query?query=hookrelay_deliveries_attempts_total'" -ForegroundColor DarkGray
        }

        if ($null -eq $drainSummary -or $drainSummary.Succeeded -ne $DrainEvents -or $drainSummary.Failed -gt 0 -or $drainSummary.Remaining -gt 0) {
            $actualSucceeded = if ($null -eq $drainSummary) { 0 } else { $drainSummary.Succeeded }
            $actualFailed = if ($null -eq $drainSummary) { 0 } else { $drainSummary.Failed }
            $actualRemaining = if ($null -eq $drainSummary) { 0 } else { $drainSummary.Remaining }
            Write-Warning "Drain completeness check failed: succeeded=$actualSucceeded (expected $DrainEvents), failed=$actualFailed, remaining=$actualRemaining."
            $failed = $true
        }
    }
}

if ($failed) {
    exit 1
}
