# HookRelay

[![CI](https://github.com/kromarty/HookRelay/actions/workflows/ci.yml/badge.svg)](https://github.com/kromarty/HookRelay/actions/workflows/ci.yml)

A webhook delivery service built with **.NET 10**, **ASP.NET Core Minimal API**, and **PostgreSQL 17**. It ingests events over HTTP, fans them out transactionally to matching subscriber endpoints, and delivers signed webhooks with exponential backoff retries, per-endpoint circuit breaking, connection-time SSRF protection, delivery logs, replay, and OpenTelemetry observability.

## Key Features

- **Transactional outbox on PostgreSQL**: Event insertion and delivery fan-out execute in a single ACID transaction with UUIDv7 identifiers and `Idempotency-Key` deduplication (`SQLSTATE 23505` handling without `500` errors).
- **Competing-worker queue (`FOR UPDATE SKIP LOCKED`)**: Multiple `HookRelay.Worker` instances claim batches concurrently using lease fencing (`locked_by` + `attempt_count`) and automatic lease recovery after worker crashes.
- **Resilient delivery pipeline**: Exponential backoff with jitter (`Retry-After` support for `429`/`503`), per-endpoint PostgreSQL-backed circuit breaker with single-flight half-open probing, auto-disable on `410 Gone` or repeated trips, per-process endpoint concurrency limits, graceful shutdown draining, dead-letter tracking, single/bulk replay, and batched retention cleanup.
- **Security by default**: SHA-256 hashed API keys with constant-time comparison, Data Protection encrypted signing secrets (`whsec_`), 24-hour dual-signature secret rotation (`HookRelay.Verification`), 2-layer SSRF protection (DNS validation + `SocketsHttpHandler.ConnectCallback` against private/metadata/IPv4-mapped IPv6 ranges with redirects disabled), strict tenant isolation, and Serilog secret redaction.
- **Full observability**: OpenTelemetry metrics and distributed traces (`traceparent` propagation + `ActivityLink`), compact JSON structured logging, `/health/live` & `/health/ready` checks, and a pre-provisioned Grafana dashboard via `grafana/otel-lgtm`.

## Architecture

```mermaid
flowchart LR
    P[Producer] -->|POST /v1/events| API[HookRelay.Api]
    T[Tenant Admin] -->|/v1/api-keys, /v1/endpoints, /v1/deliveries| API
    API -->|1 ACID tx: event + deliveries| DB[(PostgreSQL 17)]
    W1[HookRelay.Worker 1] -->|LATERAL + SKIP LOCKED| DB
    W2[HookRelay.Worker 2] -->|LATERAL + SKIP LOCKED| DB
    W1 -->|Signed HTTP POST + SSRF guard| R[Receiver Endpoints]
    W2 -->|Signed HTTP POST + SSRF guard| R
    API -. OTLP .-> O[Grafana LGTM]
    W1 -. OTLP .-> O
    W2 -. OTLP .-> O
```

PostgreSQL acts as both the system of record and the delivery queue (see [ADR-0001](docs/adr/0001-postgres-as-queue.md)), eliminating dual-write races between database commits and an external message broker.

Strict unidirectional project dependencies are enforced at compile time ([ADR-0003](docs/adr/0003-solution-structure.md)):

`HookRelay.Verification` ← `HookRelay.Core` ← `HookRelay.Infrastructure` ← `HookRelay.Api` / `HookRelay.Worker`

- `HookRelay.Verification` has zero external dependencies and is shared by `Worker` and `SampleReceiver`.
- `HookRelay.Core` contains domain entities, validation, backoff, matching, and circuit breaker policies without EF Core or HTTP dependencies.
- `HookRelay.Api` and `HookRelay.Worker` do not reference each other.

## Quick Start (< 5 minutes)

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Docker (for PostgreSQL, Grafana LGTM, integration tests, and k6 load tests).

### Option A: Full containerized stack (one command)

```powershell
# 1. Build and start PostgreSQL, Grafana LGTM, API, Worker, and SampleReceiver
docker compose --profile full up -d --build

# 2. Run the interactive demo (creates tenant + endpoint, sends events, verifies delivery)
.\deploy\demo.ps1

# Or run the automated end-to-end smoke check (health, delivery, Grafana dashboard, Prometheus metrics, logs)
.\deploy\smoke.ps1

# 3. Optional: enable SampleReceiver chaos mode to observe retries and circuit breaking
$env:SAMPLE_RECEIVER_FAILURE_RATE = "1.0"
docker compose --profile full up -d sample-receiver
.\deploy\demo.ps1 -EventCount 15

# 4. Restore normal mode or stop the stack
Remove-Item Env:SAMPLE_RECEIVER_FAILURE_RATE -ErrorAction SilentlyContinue
docker compose --profile full down
```

> **Development / Demo Only:** The `docker-compose.yml` configuration binds all ports to `127.0.0.1`, sets a default development `Admin:ApiKey`, enables `Delivery:AllowHttp` and `Delivery:AllowPrivateNetworks` (bypassing SSRF private-network checks for local `sample-receiver` traffic), and stores Data Protection keys on the `dpkeys` volume without at-rest KMS/certificate encryption. Harden these settings before exposing HookRelay outside a local environment.

Containerized endpoints:
- API & OpenAPI: `http://localhost:8080` (`/health/live`, `/health/ready`, `/openapi/v1.json`)
- Worker health: `http://localhost:8081` (`/health/live`, `/health/ready`)
- SampleReceiver: `http://localhost:8082/health`
- Grafana UI: `http://localhost:3000` (`admin` / `admin` → **Dashboards → HookRelay → HookRelay Overview**)

### Option B: Local .NET development

```powershell
# 1. Start infrastructure dependencies (PostgreSQL + Grafana LGTM)
docker compose up -d

# 2. Configure the admin key for local API development
dotnet user-secrets --project src/HookRelay.Api set "Admin:ApiKey" "local-dev-admin-key"

# 3. Restore, build, and run all unit + Testcontainers integration tests
dotnet restore
dotnet build -c Release
dotnet test -c Release

# 4. Run API (http://localhost:5281) and Worker locally (two terminals).
#    Set Delivery__AllowHttp and Delivery__AllowPrivateNetworks on BOTH processes when delivering to local SampleReceiver:
$env:Delivery__AllowHttp = "true"
$env:Delivery__AllowPrivateNetworks = "true"
dotnet run --project src/HookRelay.Api

# Terminal 2:
$env:Delivery__AllowHttp = "true"
$env:Delivery__AllowPrivateNetworks = "true"
dotnet run --project src/HookRelay.Worker

# 5. Optional: run local SampleReceiver (listens on http://localhost:5207/webhook and /health; requires endpoint SigningSecret or AllowUnsigned=true):
dotnet run --project tools/HookRelay.SampleReceiver -- --SampleReceiver:SigningSecret="whsec_..."
# or unsigned mode for quick local smoke tests:
dotnet run --project tools/HookRelay.SampleReceiver -- --SampleReceiver:AllowUnsigned=true
```

In Development, the API listens on `http://localhost:5281` by default, interactive OpenAPI documentation is available at `http://localhost:5281/scalar` (alongside `/openapi/v1.json`), local `SampleReceiver` listens on `http://localhost:5207/webhook` (`/health`), and manual request flows are included in [`requests.http`](requests.http).

## Delivery Guarantees & Trade-offs

| Aspect | Guarantee / Behavior | Trade-off |
|---|---|---|
| **Delivery semantics** | **At-least-once** ([ADR-0002](docs/adr/0002-at-least-once-delivery.md)): accepted `202` events are never lost on process crash. Receivers deduplicate using the stable `HookRelay-Id` header. | Duplicate deliveries can occur if a worker crashes after the receiver returns `2xx` but before persisting the attempt result; `attempt_count` is incremented at claim time so poison deliveries cannot loop forever. |
| **Ordering** | Deliveries are scheduled by `next_attempt_at` and fair-queued across active endpoints. | **No strict FIFO ordering guarantee** per endpoint when retries or concurrent workers are active. |
| **Leases & fencing** | DB-clock `locked_until` (`LeaseSeconds = 60` > `RequestTimeoutSeconds = 10`) plus conditional updates checking `locked_by` and `attempt_count`. | Leases are not heartbeated/renewed mid-flight; HTTP attempts must finish well within `LeaseSeconds`. |
| **Concurrency limits** | Per-endpoint `maxConcurrency` enforced atomically at claim time (`LATERAL`) and in-memory (`EndpointConcurrencyLimiter`, [ADR-0004](docs/adr/0004-circuit-breaker.md)). | Enforced **per worker process** rather than globally; peak concurrency across $W$ workers can reach $W \times \text{maxConcurrency}$. |
| **Queue storage** | Single PostgreSQL database handles ingestion, outbox, scheduling, circuit state, and delivery history. | Suited for hundreds to low-thousands of deliveries/sec, not tens of thousands/sec without queue offloading and table partitioning. |
| **Single hot endpoint ceiling** | Successes on a healthy endpoint are recorded without locking its row ([ADR-0006](docs/adr/0006-lock-free-success-write.md)); failures and probes still take `FOR NO KEY UPDATE` to keep circuit breaker transitions consistent. | Throughput of one endpoint is bounded by its `maxConcurrency`: backlog drain with a `0 ms` receiver reaches ~`432 del/s` at `8` and ~`1187 del/s` at `32` (one tuned worker, median of 6 runs). Failures of one endpoint are still written one at a time. |

## Performance

Load tests were executed with `grafana/k6:2.4.0` ([`loadtests/`](loadtests/)) against an isolated containerized stack on a developer laptop (Windows 10, AMD Ryzen 7 5800H 8C/16T, 31.9 GB RAM, Docker Desktop WSL2, PostgreSQL 17.12), measuring 3 consecutive runs per configuration. Full methodology, `EXPLAIN (ANALYZE, BUFFERS)` query plans, bottleneck analysis, and reproduction commands are documented in [docs/PERFORMANCE.md](docs/PERFORMANCE.md) (in Russian).

| Scenario | Before (baseline) | After (TZ defaults + fixes, median 3×) | After (tuned profile, median 3×) | Notes |
|---|---|---|---|---|
| **Ingest (`500 RPS`, 30s)** | `485.42 req/s`, `p99 = 314.42 ms`, `0.26%` errors (`53300`) | **`500.01 req/s`**, **`p99 = 53.08 ms`**, **`0.00%` errors** (3/3 pass) | **`500.07 req/s`**, **`p99 = 36.34 ms`**, **`0.00%` errors** (2/3 pass) | Switching endpoint locks to `FOR KEY SHARE` / `FOR NO KEY UPDATE` eliminated ingest↔delivery lock contention; rare `p99` spikes align with WSL2 WAL `fsync` checkpoints. |
| **E2E — 1 Worker (`320 RPS`, 30s)** | `120.61 del/s`, `p50 = 24.03 s`, `37` retries | **`323.40 del/s`**, `p50 = 280.56 ms`, **`p99 = 611.28 ms`**, **`0` retries** (3/3 pass) | **`321.77 del/s`**, `p50 = 74.20 ms`, **`p99 = 140.07 ms`**, **`0` retries** (3/3 pass) | Meets both `TZ.md` §6 targets (`>= 500 req/s` @ `p99 < 100 ms` and `>= 300 del/s` @ `p99 < 2 s`) on default settings. |
| **E2E — 1 Worker (`500 RPS`, 30s)** | — | — | **`501.10 del/s`**, `p50 = 46.04 ms`, **`p99 = 119.78 ms`**, **`0` retries** (2/3 pass) | Single tuned worker (`ClaimBatchSize = 100`, `SenderConcurrency = 64`) keeps up with full 500/s ingestion. |
| **E2E — 2 Workers (`320 / 500 RPS`, 30s)** | `17.02 del/s`, `81.58%` errors (`53300`), `668` retries | — | **`322.53 / 501.58 del/s`**, `p50 = 37.11 / 48.90 ms`, **`p99 = 278.63 / 131.18 ms`**, **`0` duplicates** (3/3, 2/3 pass) | Halves `p50` latency at 320 RPS (`37.1 ms` vs `74.2 ms` tuned / `280.6 ms` default) and shares load via `SKIP LOCKED` with zero duplicates. |
| **Backlog Drain — 1 vs 2 Workers (8 endpoints)** | — | `200 ms` RTT (TZ defaults, `SenderConcurrency=32`, `maxConcurrency=8`): 1w **`151.10`** → 2w **`277.34 del/s`** (**`1.84×`**, **`0` dupes**) | `150 ms` RTT (tuned `64` senders, `maxConcurrency=16`): **`308.43`** → **`351.17 del/s`** (**`1.14×`** median, 2w range `312–413`; repeat runs `239–662 del/s`)<br>`0 ms` RTT (tuned, `maxConcurrency=8`): **`851.43`** → **`930.49 del/s`** (**`1.09×`**, peak `941.11`, **`0` dupes**) | Two workers outperform one by median with ~50/50 load split and `0` duplicates (consistently at TZ defaults / `200 ms`: `1.84×`); on `150 ms` tuned and `0 ms` runs, individual Docker/WSL2 runs show wide variance, and `0 ms` nears single-node WAL/`fsync` limits. |

Reproduce the default, tuned, or backlog-drain benchmark:

```powershell
# Default profile (TZ.md section 9 defaults, 1 worker)
docker compose -p hookrelay-bench -f docker-compose.yml --profile full up -d --build --scale worker=1
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario all

# Tuned profile (1 worker or 2 workers)
docker compose -p hookrelay-bench -f docker-compose.yml -f loadtests\docker-compose.scale.yml -f loadtests\docker-compose.tuned.yml --profile full up -d --scale worker=2
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 320 -Duration 30s
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 500 -MinDeliveryRps 0 -Duration 30s

# Backlog drain scaling (1 vs 2 workers at 200 ms receiver delay; clear env var afterward)
$env:SAMPLE_RECEIVER_FIXED_DELAY_MS = "200"
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -DrainEvents 4000 -DrainWorkers 1
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -DrainEvents 4000 -DrainWorkers 2
```

![HookRelay Grafana Overview](docs/images/grafana-overview.png)

## Security

- **API keys & admin key**: `X-Admin-Key` verified in constant time; tenant API keys (`hr_live_…`) stored only as SHA-256 hashes with a 16-char display prefix and verified via `CryptographicOperations.FixedTimeEquals`.
- **Encrypted webhook secrets**: `whsec_…` signing secrets are encrypted with ASP.NET Core Data Protection (shared application name `"HookRelay"` and mounted key volume in Docker; configure certificate/KMS key protection at rest for production).
- **Webhook signatures & replay protection**: HMAC-SHA256 over `{HookRelay-Id}.{HookRelay-Timestamp}.{rawBody}` (`v1=<hex>`), ±5-minute timestamp tolerance, and zero-downtime 24-hour dual-secret rotation implemented in [`HookRelay.Verification`](src/HookRelay.Verification/).
- **2-stage SSRF protection**: URL scheme/length/DNS validation at endpoint creation/update (`IHostResolver`) **plus** connection-time IP verification via `SocketsHttpHandler.ConnectCallback` (blocks loopback, private, link-local, CGNAT, multicast, metadata `169.254.169.254`, and IPv4-mapped IPv6 addresses to mitigate DNS rebinding). HTTP redirects are disabled (`AllowAutoRedirect = false`).
- **Payload & response bounds**: Request/payload size limits (`256 KB`, `413 Payload Too Large`), response reads capped at `64 KB` with `1024`-byte snippets, and Serilog log redaction (`SensitiveDataRedactor` + `RedactingCompactJsonFormatter`) covering secrets, signatures, Bearer tokens, and connection passwords (including exception messages).
- **Supply chain & isolation**: Tenant isolation is enforced by explicit `tenant_id` predicates and covered by automated tests for every resource; CI runs `dotnet list package --vulnerable --include-transitive` alongside weekly Dependabot checks.

## Repository Structure

```text
HookRelay.slnx
├── src/
│   ├── HookRelay.Verification/    # Zero-dependency HMAC signing & verification library
│   ├── HookRelay.Core/            # Domain entities, options, matching, backoff, circuit breaker policy
│   ├── HookRelay.Infrastructure/  # EF Core (PostgreSQL), claim/probe SQL, SSRF HTTP sender, Data Protection
│   ├── HookRelay.Api/             # Minimal API (/admin, /v1/*, /health/*, OpenAPI/Scalar)
│   └── HookRelay.Worker/          # Background dispatcher, half-open probes, retention, queue metrics
├── tools/
│   └── HookRelay.SampleReceiver/  # Reference receiver verifying signatures with configurable chaos mode
├── tests/
│   ├── HookRelay.UnitTests/       # Fast deterministic unit tests (FakeTimeProvider, Shouldly)
│   └── HookRelay.IntegrationTests/# Real PostgreSQL 17 (Testcontainers) + WebApplicationFactory tests
├── loadtests/                     # k6 scripts (ingest.js, e2e.js, drain.js), compose overrides, run.ps1
├── deploy/                        # Dockerfiles, Grafana provisioning & dashboard, demo.ps1, smoke.ps1
└── docs/                          # Specifications, API contract, architecture, performance report, ADRs (Russian)
```

## Architecture Decision Records

Detailed documentation lives in [`docs/`](docs/) (written in Russian):

| Document | Topic |
|---|---|
| [ADR-0001](docs/adr/0001-postgres-as-queue.md) | PostgreSQL as both storage and delivery queue (`LATERAL` + `SKIP LOCKED`, leases) |
| [ADR-0002](docs/adr/0002-at-least-once-delivery.md) | At-least-once delivery semantics and receiver deduplication (`HookRelay-Id`) |
| [ADR-0003](docs/adr/0003-solution-structure.md) | Pragmatic layered solution structure without redundant repository abstractions |
| [ADR-0004](docs/adr/0004-circuit-breaker.md) | DB-backed circuit breaker, half-open probe fencing, and local endpoint concurrency limits |
| [ADR-0005](docs/adr/0005-worker-health-endpoint.md) | Optional HTTP `/health/live` & `/health/ready` endpoint inside `HookRelay.Worker` |
| [ADR-0006](docs/adr/0006-lock-free-success-write.md) | Recording successful deliveries without locking the endpoint row |
| [TZ.md](docs/TZ.md) · [ARCHITECTURE.md](docs/ARCHITECTURE.md) · [API.md](docs/API.md) · [PERFORMANCE.md](docs/PERFORMANCE.md) | Requirements, system design, HTTP contract, and load-test report |

## What's Next

Planned Stage 7 / future extensions (out of core MVP scope):
- Offloading high-volume queuing to Kafka or RabbitMQ while retaining PostgreSQL transactional outbox + time-partitioned `deliveries` / `delivery_attempts` tables
- Global (cross-worker) per-endpoint concurrency and rate limits (e.g., Redis-backed)
- Publishing `HookRelay.Verification` as a standalone NuGet package
- Batch event ingestion (`POST /v1/events/batch`) and per-tenant ingestion rate limiting
- Minimal delivery log web UI

## License

MIT. See [LICENSE](LICENSE).
