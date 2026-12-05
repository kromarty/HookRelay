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

_Full containerized run (`docker compose --profile full`) and demo walkthrough will be completed in stages 5–6._

## Architecture

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) (in Russian) and the decision records in [docs/adr](docs/adr).

## Guarantees and trade-offs

_To be completed in stage 6._

## Performance

_To be completed in stage 6 (see docs/PERFORMANCE.md)._

## License

MIT. See [LICENSE](LICENSE).
