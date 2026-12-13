# HookRelay

A webhook delivery service built with .NET 10, ASP.NET Core and PostgreSQL. It accepts events over HTTP and delivers them to your customers' endpoints with signed requests, retries with backoff, circuit breaking, a delivery log and replay.

> **Status:** under development. See [docs/PROGRESS.md](docs/PROGRESS.md).
> This README is a skeleton and is completed in stage 6 (see [docs/STAGES.md](docs/STAGES.md)).

## What it demonstrates

- At-least-once delivery with an outbox-style atomic write (event + deliveries in one transaction)
- PostgreSQL as a queue: `FOR UPDATE SKIP LOCKED`, leases, multiple competing workers
- Idempotent ingestion, exponential backoff with jitter, dead-letter and replay
- Per-endpoint circuit breaker and concurrency limits
- SSRF protection at connection time, HMAC-SHA256 signatures, encrypted secrets
- Observability with OpenTelemetry and Grafana, load tests with k6

## Quick start

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and Docker (for PostgreSQL, Grafana LGTM, and integration tests).

```powershell
# 1. Start PostgreSQL and Grafana LGTM (OTLP + Tempo + Prometheus + Loki)
docker compose up -d

# 2. Restore, build, and run tests
dotnet restore
dotnet build -c Release
dotnet test -c Release

# 3. Run the API and Worker locally
dotnet run --project src/HookRelay.Api
dotnet run --project src/HookRelay.Worker
```

Useful local endpoints (Development):
- API health checks: `GET /health/live`, `GET /health/ready`
- OpenAPI & Scalar UI: `/openapi/v1.json`, `/scalar`
- Grafana UI: `http://localhost:3000` (`admin` / `admin`)

## 5-minute demo (full containerized stack)

Run the entire system (PostgreSQL, Grafana LGTM, API, Worker, and SampleReceiver) with one command:

```powershell
# 1. Build and start all services
docker compose --profile full up -d --build

# 2. Run the interactive demo (creates tenant + endpoint, sends events, checks deliveries)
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

> **Development / Demo Only:** The `docker-compose.yml` configuration binds all ports to `127.0.0.1`, sets a default development `Admin:ApiKey`, enables `Delivery:AllowHttp` and `Delivery:AllowPrivateNetworks` (disabling SSRF protection for local `sample-receiver` traffic), and stores Data Protection keys on the `dpkeys` volume without at-rest key encryption. Do **not** expose this compose configuration directly to untrusted networks or use it in production without hardening.

Containerized endpoints:
- API: `http://localhost:8080` (`/health/live`, `/health/ready`, `/openapi/v1.json`)
- Worker health: `http://localhost:8081` (`/health/live`, `/health/ready`)
- SampleReceiver: `http://localhost:8082/health`
- Grafana dashboard: `http://localhost:3000` (`admin` / `admin` → **Dashboards → HookRelay → HookRelay Overview**)

## Architecture

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (in Russian) and the decision records in [docs/adr](docs/adr).

## Guarantees and trade-offs

_To be completed in stage 6._

## Performance

_To be completed in stage 6 (see docs/PERFORMANCE.md)._

## License

MIT. See [LICENSE](LICENSE).
