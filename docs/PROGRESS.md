# PROGRESS

Единственная «память» между сеансами с агентами. Агент читает файл в начале и обновляет в конце каждого сеанса. Держите файл коротким: старое сворачивайте в одну строку.

## Текущее состояние

- Текущий этап: **5. Наблюдаемость и эксплуатация — завершён**; следующий: **6. Производительность и документация**
- Последнее обновление: 2026-12-15
- Сборка и тесты: `dotnet build -c Release` — 0 предупреждений, 0 ошибок; `dotnet test -c Release --no-build` — 306 unit + 198 integration пройдены (504/504, 0 пропущено); 5/5 прогонов `GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases` пройдены; `dotnet list package --vulnerable --include-transitive` — 0/8 проектов с уязвимостями

## Статус этапов

| Этап | Статус | Дата завершения | Примечание |
|---|---|---|---|
| 0. Каркас | завершён | 2026-12-05 | Каркас, хосты, ревью + фиксы, тесты (33/33), Grafana OTLP, CI #3 (`643f94c`) зелёный |
| 1. Домен, tenant'ы, endpoint'ы | завершён | 2026-12-06 | Схема БД + миграция `Initial`, `X-Admin-Key`, API-ключи, CRUD endpoint'ов + Data Protection, SSRF, ревью + фиксы, тесты (199/199) |
| 2. Приём событий | завершён | 2026-12-06 | `POST /v1/events` (идемпотентность `23505`, fan-out + `FOR SHARE`, `413`), `GET /v1/events` и `GET /v1/events/{id}`, `traceparent`, ревью + фиксы, тесты (244/244) |
| 3. Диспетчер (MVP) | завершён | 2026-12-07 | MVP диспетчера, `Verification`, `BackoffCalculator`, claim + `EXPLAIN`, `WebhookSender`, `DeliveryResultWriter`, `GET /v1/deliveries*`, `SampleReceiver`, ревью + фиксы, тесты (351/351) |
| 4. Надёжность и защита | завершён | 2026-12-08 | `ADR-0004`, circuit breaker + half-open probe, `410`/`Retry-After`/авто-`disabled`, SSRF `ConnectCallback`, `maxConcurrency` + graceful shutdown, восстановление, replay + ротация + ping, retention, ревью + фиксы, тесты (431/431), коммит `70d45e4` |
| 5. Наблюдаемость и эксплуатация | завершён | 2026-12-14 | Метрики/трейсы OTel (`ADR-0005`), Serilog + редакция (вкл. `@x` и незакрытые кавычки), `/health/ready`, Dockerfiles + `profile: full`, Grafana (provisioning + `max`), `demo.ps1`/`smoke.ps1`, 3 раунда ревью + фиксы, тесты (504/504) |
| 6. Производительность и документация | не начат | | |
| 7. Расширения | не начат | | |

## Журнал сеансов (новые записи сверху)

### 2026-12-15 — Устранение гонки синхронизации в `GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases`
- Сделано:
  - `tests/HookRelay.IntegrationTests/ReliabilityTests.cs`: в части 2 теста `GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases` ожидание статуса `DeliveryStatus.InFlight` в PostgreSQL перед `worker2.StopAsync(...)` заменено на `TaskCompletionSource probeRequestStarted`, сигнализируемый в обработчике `POST /hook` при фактическом начале HTTP-запроса (исключён флейк, возникавший на CI при остановке воркера между `COMMIT` в `ClaimProbesAsync` и запуском `WebhookSender.SendAsync`);
  - все проверки теста сохранены без изменений.
- Пакеты: новых пакетов не добавлялось.
- Следующий шаг: локальный коммит фикса и переход к этапу 6 («Производительность и документация»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), 5 прогонов `GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases` подряд (5/5 зелёные), `dotnet test -c Release --no-build` (306 unit + 198 integration = 504/504 зелёные).

### 2026-12-14 — Приёмка и завершение этапа 5
- Сделано:
  - подтверждены все 3 критерия приёмки этапа 5 из `docs/STAGES.md`: стек `docker compose --profile full up -d --build` поднялся и прошёл `.\deploy\smoke.ps1` (все `/health/live`, `/health/ready`, `/health`, Grafana `/api/health`, доставка `succeeded`, дашборд `HookRelay Overview`, Prometheus datasource и 4 OTLP-запроса);
  - подтверждён режим хаоса (`SAMPLE_RECEIVER_FAILURE_RATE=1.0` + `.\deploy\demo.ps1 -EventCount 12`): endpoint перешёл в `circuit_open` (`consecutiveFailures=12`), в Grafana/Prometheus зафиксированы `hookrelay_endpoints_circuit_opened_total = 1` и `hookrelay_endpoints_by_status{status="circuit_open"} = 1` (`active=8`, `disabled=0`);
  - подтверждено отсутствие секретов в логах контейнеров `api` и `worker` (до и после хаоса), а также в `git diff` и новых файлах;
  - проверен `git diff -- tests/`: 0 пропущенных (`Skip`), 0 отключённых и 0 ослабленных тестов (разделение `HealthEndpointTests` на `ApiFactory` и `DatabaseApiFactory` согласовано с владельцем).
- Решения: зафиксирован [ADR-0005](adr/0005-worker-health-endpoint.md); все принятые решения этапа 5 отражены в разделе «Решения и отклонения от документов».
- Пакеты: новых пакетов в решение не добавлялось; в `HookRelay.Infrastructure` подключены уже имевшиеся `Microsoft.AspNetCore.DataProtection` (`10.0.15`, MIT) и `Serilog.Formatting.Compact` (`3.1.0`, Apache-2.0), в `HookRelay.Worker` добавлен `<FrameworkReference Include="Microsoft.AspNetCore.App" />`, из `Directory.Packages.props` удалены 3 неиспользуемых записи (`Microsoft.AspNetCore.DataProtection.Abstractions`, `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Options.DataAnnotations`); `dotnet list package --vulnerable --include-transitive` уязвимостей не выявил (0/8 проектов).
- Проблемы и техдолг: известная редкая гонка таймингов в тесте этапа 4 `ReliabilityTests.GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases` (в финальном полном прогоне тест прошёл с первого раза); в рабочем дереве остаётся неотслеживаемый файл `Review.md` (не включать в коммит).
- Открытые вопросы: —
- Следующий шаг: ручная проверка владельцем (читаемость дашборда Grafana за 10 с, Dockerfile'ы, отсутствие секретов в образах), удаление/исключение `Review.md`, локальный коммит этапа 5 и переход к этапу 6 («Производительность и документация»).
- Как проверить: `dotnet build -c Release`, `dotnet test -c Release`, `dotnet list package --vulnerable --include-transitive`, `docker compose --profile full up -d --build` + `.\deploy\smoke.ps1`.

### 2026-12-13 — Доработка этапа 5 по итогам ревью (`Review.md`, 3-й раунд)
- Сделано:
  - `SensitiveDataRedactor` и `RedactingCompactJsonFormatter`: расширена регулярка `ConnectionPasswordRegex` для паролей в одинарных/двойных кавычках (`\"`, `""`), с `\` и с незакрытой кавычкой до конца строки (`""|$`, `(?:'|$)`); редактирование `Exception` (`@x`) и свойств перенесено в `RedactingCompactJsonFormatter` **до** сериализации в JSON (`CompactJsonFormatter`), что гарантирует валидный JSON при любых спецсимволах в секретах; добавлены 3 unit-теста в `SensitiveDataRedactionTests` (включая `Redact_TruncatedQuotedPassword_MasksUntilEndOfString`);
  - `EventService` и `ObservabilityTests`: для клиентских 4xx-исходов `ingest` (`validation_failed`, `payload_too_large`) статус спана оставлен `Unset` вместо `Error` (сохранены теги `hookrelay.ingest.status`; `ActivityStatusCode.Error` на `deliver` сохраняется);
  - обновлены актуальные результаты проверки в `docs/PROGRESS.md` (306 unit + 198 integration = 504/504).
- Пакеты: новых пакетов не добавлялось.
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (306 unit + 198 integration = 504/504 зелёные).

### 2026-12-13 — Вторая доработка этапа 5 по итогам ревью (`Review.md`)
- Сделано: устранены все 9 замечаний второго ревью (Major 1–3, Minor 4–6, Nit 7–9):
  - `HookRelayTelemetry`: заданы `InstrumentAdvice` с границами бакетов в секундах для `hookrelay.delivery.attempt.duration` (`0.005..60`), `hookrelay.delivery.lag` (`0.01..3600`) и `hookrelay.claim.batch_size` (`1..500`);
  - `Api/Program.cs` и `Worker/WorkerHost.cs`: удалён `.AddHttpClientInstrumentation()` из `.WithMetrics(...)` (сохранён в `.WithTracing(...)`), чтобы исключить высококардинальные метки `server.address`/`server.port`/`dns.question.name` с хостами endpoint'ов tenant'ов;
  - `SensitiveDataRedactor`: из `BearerTokenRegex` и `ConnectionPasswordRegex` исключён `\`, а `WebhookSecretRegex` и `FullApiKeyRegex` переведены на lookahead вместо завершающего `\b` (полностью маскируются base64-хвосты `==` у `whsec_`);
  - `DataProtectionKeysOptions` / `DataProtectionExtensions` / `docker-compose.yml`: добавлен флаг `RequireKeysPath` (включён в Docker `api` и `worker`) и `DataProtectionKeysPathWarningHostedService` (логирует `Warning` вне `Development`, если `KeysPath` не задан);
  - `WebhookSender` / `EventService`: неуспешные попытки доставки, ошибки подготовки (`PreparationError`) и отменённые попытки (`outcome = cancelled`) помечаются `ActivityStatusCode.Error`;
  - `DatabaseConnectivityProbe`: таймаут проверки использует `TimeProvider`; `QueueMetricsWorker`: вынесена именованная константа `StalenessMultiplier = 3`;
  - добавлены 11 unit-тестов (`EmptyClaimFilterProcessorTests`, `SensitiveDataRedactionTests`, `OptionsValidationTests`, `WebhookSenderTests`) и 4 интеграционных проверки (`OpenTelemetryMetrics_ExportedFromApiAndWorker_UsesSecondBucketsAndZeroHighCardinalityTags`, `ParentSpanId` + `ActivityStatusCode.Error`, `DataProtection_ProductionWithEmptyKeysPath_LogsStartupWarning`, `ValidateOnStart` для `RequireKeysPath`).
- Пакеты: новых пакетов не добавлялось; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build`, `dotnet list package --vulnerable --include-transitive`, `docker compose --profile full up -d --build` + `.\deploy\smoke.ps1`.

### 2026-12-13 — Доработка этапа 5 по итогам первого ревью (`Review.md`)
- Сделано: устранены все замечания первого ревью (3 Major + 12 Minor + 1 Nit по Spec; 2 Major + 5 Minor + 5 Nit по Standards):
  - `deploy/grafana/dashboards/hookrelay-overview.json` и `deploy/grafana/provisioning/datasources/hookrelay-datasources.yaml`: gauge-выражения `hookrelay_deliveries_pending` и `hookrelay_endpoints_by_status` переведены с `sum` на `max` / `max by (status)`, добавлен явный provisioning датасорсов (`prometheus`, `tempo`, `loki`, `pyroscope`), смонтированный в `docker-compose.yml`;
  - `HookRelayLogEnricher` перенесён в `HookRelay.Infrastructure/Observability/` (удалены копии из `Api` и `Worker`), добавлен `RedactingCompactJsonFormatter`, в `Api` и `Worker` для `System.Net.Http.HttpClient` выставлен минимальный уровень `Warning`;
  - `DataProtectionKeysOptions` + `AddHookRelayDataProtection()` через `IConfigureOptions<KeyManagementOptions>` в `Infrastructure`, `DatabaseOptions.HealthCheckTimeoutSeconds` (`3`), сужены `catch` в health-проверках (`NpgsqlException`/`TimeoutException`/`SocketException`) и добавлен `try/catch` в `WorkerHealthServer`;
  - `QueueMetricsSnapshot` вынесен в DI-синглтон с `TimeProvider` и TTL-проверкой, `QueueMetricsWorker` создаёт gauge-метрики через `IMeterFactory`;
  - в `DeliveryClaimer` (`ClaimSql`/`ProbeClaimSql`) возвращается `previous_status`, `hookrelay.delivery.lag` пишется только для доставок из `pending`, фильтрация пустых `claim`-спанов перенесена в `EmptyClaimFilterProcessor`, в `EventService` спан `ingest` начинается до валидации, в `DeliveryDispatcher` таймаут shutdown учитывается в `hookrelay.deliveries.attempts` (`outcome=timeout`);
  - оформлен [ADR-0005](adr/0005-worker-health-endpoint.md), синхронизированы разделы 11 и 13 [ARCHITECTURE.md](ARCHITECTURE.md), порты в `docker-compose.yml` привязаны к `127.0.0.1`, добавлено предупреждение о безопасности демо-профиля в `README.md` и скрипт [deploy/smoke.ps1](file:///D:/Users/repos/HookRelay/deploy/smoke.ps1);
  - добавлены unit- и интеграционные тесты (`RedactingCompactJsonFormatter`, `QueueMetricsSnapshot`, `DatabaseOptions.HealthCheckTimeoutSeconds`, `DisableParallelization = true` в `PostgresDatabaseSuite`, сквозной тест `DataProtection` на реальных `ApiFactory` + `WorkerHost`, негативные сценарии в логах, конфликт порта `WorkerHealthServer`, проверка `lag` при reclaim и спан отказа валидации).
- Пакеты: новых пакетов не добавлялось; в `HookRelay.Infrastructure.csproj` подключены уже имевшиеся `Microsoft.AspNetCore.DataProtection` (`10.0.15`, MIT) и `Serilog.Formatting.Compact` (`3.1.0`, Apache-2.0); из `Directory.Packages.props` удалены неиспользуемые `Microsoft.AspNetCore.DataProtection.Abstractions`, `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Options.DataAnnotations`.
- Как проверить: см. актуальную запись выше.

### 2026-12-13 — Этап 5 — Наблюдаемость и эксплуатация
- Сделано:
  - централизована телеметрия `HookRelayTelemetry` (`Meter` и `ActivitySource` `"HookRelay"`): реализованы все 9 метрик из `ARCHITECTURE.md` §11 плюс глобальный observable gauge `hookrelay.endpoints.by_status` (`status` = `active`/`circuit_open`/`disabled`), обновляемый `QueueMetricsWorker` раз в 10 с (`Worker:QueueMetricsIntervalSeconds`), без меток высокой кардинальности; добавлены спаны `ingest` (`EventService`), `claim` (`DeliveryClaimer`) и `deliver` (`WebhookSender` с `ActivityLink` на сохранённый `events.traceparent` и сохранением сквозного `TraceId`);
  - в `HookRelay.Core` добавлен `SensitiveDataRedactor`, а в `Api` и `Worker` — `HookRelayLogEnricher` для Serilog (явные `TraceId`/`SpanId` и маскирование полных ключей `hr_live_*` при сохранении 16-символьного `key_prefix`, секретов `whsec_*`, подписей `v1=*`, заголовков `Bearer`, паролей БД и чувствительных свойств);
  - реализованы `DatabaseConnectivityProbe`, `DatabaseHealthCheck` (`Api` `/health/ready` → `SELECT 1;`), `WorkerSchemaHealthCheck` (`Worker` `/health/ready` → `SELECT 1 FROM deliveries LIMIT 0;`) и опциональный `WorkerHealthServer` (тонкий Kestrel на `Worker:HealthUrl`, вызывающий `HealthCheckService` основного DI-контейнера; по умолчанию выключен);
  - добавлен `DataProtectionOptions` (`DataProtection:KeysPath`) для общего хранения ключей Data Protection между `Api` и `Worker` через том `dpkeys`;
  - добавлены `.dockerignore`, multi-stage Dockerfile'ы (`deploy/docker/api.Dockerfile`, `worker.Dockerfile`, `sample-receiver.Dockerfile` на `aspnet:10.0`, пользователь `$APP_UID`, без `HEALTHCHECK`), provisioning и дашборд Grafana (`deploy/grafana/dashboards/hookrelay-overview.json`, 12 панелей), профиль `full` в `docker-compose.yml`, скрипт `deploy/demo.ps1` и раздел «5-minute demo» в `README.md`;
  - добавлены 31 unit-тест (`OptionsValidationTests`, `SensitiveDataRedactionTests`) и 13 интеграционных тестов (`ObservabilityTests`, `HealthEndpointTests`, `DatabaseHealthEndpointTests`, `OptionsStartupTests`, `WorkerStartupTests`); проверен живой стек `docker compose --profile full up -d --build`, `.\deploy\demo.ps1 -EventCount 10`, режим хаоса (`circuit_open`), наличие дашборда и живых метрик в Grafana/Prometheus и отсутствие секретов в логах контейнеров.
- Решения: согласованы с владельцем и отражены в `docs/ARCHITECTURE.md` §11 (см. «Решения и отклонения от документов»).
- Пакеты: новых пакетов не добавлялось; из `HookRelay.Worker.csproj` удалены 3 избыточных `<PackageReference>` (`Microsoft.AspNetCore.DataProtection`, `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Options.DataAnnotations`) после добавления `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (`NU1510`); проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: независимое ревью этапа 5 и ручная проверка владельцем (читаемость дашборда в Grafana за 10 секунд, Dockerfile'ы, отсутствие секретов в образах и логах), локальный коммит и переход к этапу 6 («Производительность и документация»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (475/475 зелёные), `dotnet list package --vulnerable --include-transitive`, `docker compose --profile full up -d --build` + `.\deploy\demo.ps1`.

### 2026-12-08 — Ревью и доработка этапа 4
- Сделано: устранены все 4 Major и 5 Minor замечаний по итогам независимого ревью этапа 4:
  - `DeliveryClaimer.ClaimSql` и `docs/ARCHITECTURE.md` (Major 1): сортировка активных endpoint'ов по времени старейшей готовой доставки вынесена в неблокирующий CTE `due_endpoints` (`CROSS JOIN LATERAL ... LIMIT 1`), а `CTE due` берёт `FOR UPDATE OF d1 SKIP LOCKED` под внешним `LIMIT @batch` без внешней сортировки — исключены избыточные блокировки и голодание воркеров при множестве активных endpoint'ов;
  - `DeliveryOptions` / `DeliveryReplayService` / `EndpointEndpoints` / `docs/API.md` (Major 2, Minor 4): добавлена настройка `Delivery:MaxBulkReplayCount` (по умолчанию `1000`, валидация `[1..100000]`, при превышении `422`), тело `POST /v1/endpoints/{id}/replay-failed` ограничено 4 КБ через общий `BoundedReadStream` (`413 Payload Too Large`) с проверкой непустого chunked-тела без `Content-Type` (`415 Unsupported Media Type`), метаданные OpenAPI обновлены на `.Accepts<ReplayFailedRequest>(isOptional: true, "application/json")`, а `ReplayDeliveryAsync`/`ReplayFailedForEndpointAsync` блокируют `endpoints -> deliveries` через `FOR SHARE` и обрабатывают `23503` (без `500` при гонке с retention);
  - `RetentionCleanupService` и миграция `AddRetentionIndexes` (Major 3): добавлены частичный индекс `ix_deliveries_retention (created_at, id) WHERE status IN ('succeeded','failed')` и `ix_events_created_at (created_at, id)`; в SQL добавлены `ORDER BY created_at, id` и `FOR UPDATE OF ... SKIP LOCKED`, а конкурентный запуск нескольких `RetentionWorker` сериализован PostgreSQL advisory-блокировкой `pg_try_advisory_lock`/`pg_advisory_unlock` (исключён deadlock `40P01` по самоссылочному FK `deliveries.replay_of`);
  - `DeliveryClaimer` / `DeliveryDispatcher` (Minor 1): в `ClaimSql` и `ProbeClaimSql` добавлен фильтр `attempt_count < @max_attempts` + `FailExpiredMaxAttemptDeliveriesAsync` (`failed` / `lease_expired_max_attempts`); в `ReleaseTimedOutShutdownAttemptAsync` отменённая по drain-таймауту попытка при `attempt_count >= MaxAttempts` переводится в `failed` (`shutdown_timeout`) с записью `delivery_attempts`, а при наличии попыток — в `pending` с расчётом backoff, при сохранении `ReleaseUnstartedLeaseAsync` с откатом `attempt_count`;
  - `WorkerHost` / `DatabaseSchemaWaiter` / `RetentionWorker` (Minor 2, Minor 3): вычисление `HostOptions.ShutdownTimeout` переведено на ленивую конфигурацию поверх `IConfigureOptions<WorkerOptions>`/`IPostConfigureOptions<WorkerOptions>` (работает после `AddInMemoryCollection` и `Configure<WorkerOptions>` без преждевременной валидации в `Build()`); общая логика ожидания схемы БД вынесена в `DatabaseSchemaWaiter` с логированием на уровне `Warning` (убран пустой `catch` в `RetentionWorker`);
  - добавлены 4 unit-теста (`DeliveryOptions.MaxBulkReplayCount`) и 18 интеграционных тестов: сквозной `CircuitBreaker_LiveDeliveryDispatcher_*` на живом `DeliveryDispatcher`, проверка счётчика `hookrelay.endpoints.circuit_opened` через `MeterListener` (включая `LeaseLost = 0`), два воркера на 40 endpoint'ах / 400 доставках, проверка ветки `revertAttemptCount: true`, финального drain-таймаута и ядовитых доставок, 2 параллельных `RetentionCleanupService` + проверка разблокировки advisory lock, гонка replay vs retention, chunked `415`/`413`/`422`, логи `Worker` при ротации секрета, тесты `HostOptions.ShutdownTimeout`, `CircuitOptions` в `OptionsStartupTests` и маршруты этапа 4 в `/openapi/v1.json`.
- Планы `EXPLAIN` (PostgreSQL 17, тестовая БД):
  - `ClaimSql`: `Update on deliveries d` → `CTE due` (`Limit` → `Nested Loop`: `Sort (d0.next_attempt_at)` поверх `endpoints e` LEFT JOIN `w` и `Limit 1 Index Scan ix_deliveries_endpoint_due d0` + `Subquery Scan on picked` (`Limit` → `LockRows` → `Index Scan using ix_deliveries_endpoint_due d1`));
  - `DeleteDeliveriesBatchSql`: `Delete on deliveries d` → `CTE target` (`Limit` → `LockRows` → `Index Scan using ix_deliveries_retention`);
  - `DeleteEventsBatchSql`: `Delete on events e` → `CTE target` (`Limit` → `LockRows` → `Sort` → `Hash Right Anti Join` по `ix_deliveries_event_id` и `Bitmap Index Scan on ix_events_created_at`).
- Пакеты: новых пакетов не добавлялось; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Приёмка этапа 4: критерии `docs/STAGES.md` проверены (все автотесты и `ADR-0004` выполнены, `git diff 2b0cfd52..70d45e4 -- tests/` без пропусков и ослаблений, утечек секретов нет, ручной сценарий с `SampleReceiver` в режиме хаоса оставлен на ручную проверку владельцем).
- Следующий шаг: при желании зафиксировать обновление `docs/PROGRESS.md` локальным коммитом и перейти к этапу 5 («Наблюдаемость и эксплуатация»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (431/431 зелёные), `dotnet list package --vulnerable --include-transitive`.

### 2026-12-07 — Этап 4 — Надёжность и защита
- Сделано:
  - согласован и принят [ADR-0004](adr/0004-circuit-breaker.md), синхронизированы разделы 3, 6 и 8 [ARCHITECTURE.md](ARCHITECTURE.md), добавлена миграция `AddCircuitBreakerIndexes` (`ix_deliveries_endpoint_due`, `ix_endpoints_circuit_open`);
  - в `HookRelay.Core` добавлены `CircuitOptions` (`10 / 300 / 3600 / 5`), `RetentionOptions` (`30 / 1000 / 60`), поля `WorkerOptions` (`ProbePollIntervalMilliseconds = 5000`, `ShutdownDrainTimeoutSeconds = 30`), `CircuitBreakerPolicy` и `RetryAfterPolicy`;
  - в `HookRelay.Infrastructure` реализованы `SsrfConnectGuard` (`SocketsHttpHandler.ConnectCallback` + `SsrfBlockedException` и исход `Blocked`), обновлён `WebhookSender` (`Retry-After` для `429`/`503`), переписан `DeliveryClaimer` (`LATERAL` admission control + `ProbeClaimSql` с fencing-токеном `probe_locked_until = d.locked_until` + `ReleaseLeaseAsync`), обновлены `DeliveryResultWriter` (`CircuitBreakerPolicy`, `RetryAfterPolicy`, счётчик `hookrelay.endpoints.circuit_opened`) и `EndpointService` (полный сброс при `PATCH enabled=true/false`, `RotateSecretAsync`, `SendTestEventAsync`), добавлены `DeliveryReplayService` и `RetentionCleanupService`;
  - в `HookRelay.Worker` реализованы динамический `EndpointConcurrencyLimiter`, шаг half-open probe и graceful shutdown (`FR-D11`) в `DeliveryDispatcher`, а также `RetentionWorker`;
  - в `HookRelay.Api` добавлены `POST /v1/deliveries/{id}/replay`, `POST /v1/endpoints/{id}/replay-failed`, `POST /v1/endpoints/{id}/rotate-secret`, `POST /v1/endpoints/{id}/test`, обновлены `docs/API.md` и `requests.http`;
  - добавлены 34 unit-теста (`CircuitBreakerPolicyTests`, `RetryAfterPolicyTests`, `EndpointConcurrencyLimiterTests`, `WebhookSenderTests`, `OptionsValidationTests`) и 24 интеграционных теста (`SsrfProtectionTests`, `CircuitBreakerTests`, `ReliabilityTests`, `DeliveryEndpointsTests`, `EndpointEndpointsTests`, `TenantIsolationTests`, `RetentionCleanupTests`, `SchemaMigrationTests`, `WorkerStartupTests`), включая тест аварийного обрыва воркера и восстановления через истечение lease.
- Планы `EXPLAIN` (PostgreSQL 17, тестовая БД):
  - `ClaimSql`: `Update on deliveries d` → `CTE due` (`Limit` → `Sort` → `Nested Loop`: `Nested Loop Left Join` (`Seq Scan on endpoints e` + `Function Scan on w`) + `Subquery Scan on picked` (`Limit` → `LockRows` (`FOR UPDATE OF d1 SKIP LOCKED`) → `Index Scan using ix_deliveries_endpoint_due`)) → `Nested Loop` (`CTE Scan on due` + `Index Scan using pk_deliveries`);
  - `ProbeClaimSql`: `Update on deliveries d` → `CTE due_endpoints` (`Limit` → `LockRows` → `Nested Loop Semi Join`: `Index Scan using ix_endpoints_circuit_open` + `Bitmap Index Scan on ix_deliveries_endpoint_due`) → `CTE picked_probes` (`Limit` → `LockRows` → `Index Scan using ix_deliveries_endpoint_due`) → `CTE locked_endpoints` (`Update on endpoints`) → `Index Scan using pk_deliveries`.
- Решения: [ADR-0004](adr/0004-circuit-breaker.md); включены все `(S)`-задачи этапа 4 (`FR-E2`, `FR-D8`, `FR-E3`, `FR-B4`, `FR-B5`, `FR-F4`); при replay/ping удалённый endpoint (`deleted_at IS NOT NULL`) возвращает `404 Not Found`, отключённый (`disabled`) — `403 Forbidden` (отражено в `docs/API.md`).
- Пакеты: новых пакетов не добавлялось; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: независимое ревью этапа 4 и ручная проверка владельцем (`ADR-0004`, half-open probe, тест аварийного восстановления, ручной сценарий с `SampleReceiver`), локальный коммит и переход к этапу 5 («Наблюдаемость и эксплуатация»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (3 прогона подряд, 409/409 зелёные), `dotnet list package --vulnerable --include-transitive`.

### 2026-12-07 — Ревью и доработка этапа 3
- Сделано: устранены все 4 Major и 5 Minor замечаний по итогам независимого ревью этапа 3:
  - `WebhookSender.SendAsync` и `DeliveryDispatcher.ProcessSingleDeliveryAsync` (Major 1, Minor 2, Minor 5): добавлена обработка `IOException`/`HttpIOException` при чтении потока ответа (`Network`) и таймаута в виде `IOException` (`Timeout`); любое непредвиденное исключение при отправке теперь формирует `DeliveryAttemptResult(InternalError)` и гарантированно записывается через `DeliveryResultWriter` (без бесконечного цикла поверх `MaxAttempts`), используется 5-секундный grace-период записи при остановке и неблокирующий `writer.TryWrite`; добавлен `ActivitySource("HookRelay")` (`deliver` с `parentContext`) для сквозного сохранения `TraceId`;
  - `DeliveryResultWriter.WriteResultAsync` (Major 2, Major 3): добавлена монотонная fencing-проверка `d.AttemptCount == delivery.AttemptCount` (запоздавшая задача того же воркера не затирает перехваченный lease следующей попытки); порядок блокировок выровнен на `endpoints` (`DeletedAt == null`) → `deliveries` → `delivery_attempts` как в `EndpointService.DeleteEndpointAsync` (исключён deadlock `40P01`);
  - `SampleReceiverOptions` / `SampleReceiverApp` / `requests.http` (Major 4): `signatureVerified` инициализируется в `false`; добавлен флаг `AllowUnsigned` (по умолчанию `false`), валидация `SigningSecret` через `WebhookSigner.IsValidSecret` на старте и явное предупреждение в лог при `AllowUnsigned = true` (`verified=False`);
  - `DeliveryOptions` (Minor 4): диапазон `ResponseSnippetBytes` сужен до `[Range(64, 1024)]` по схеме БД, добавлена проверка `BackoffCapSeconds >= BackoffBaseSeconds`;
  - добавлены 16 unit-тестов (`WebhookSigner.IsValidSecret`, `DeliveryOptions` границы, обрыв `IOException`/`HttpIOException` и таймаут потока в `WebhookSenderTests`) и 10 интеграционных тестов (`FR-E7` + `FR-D7`, fencing на одном воркере, гонка `WriteResultAsync` vs `DELETE /v1/endpoints/{id}`, `302` без редиректа на реальном `SocketsHttpHandler`, строгий `TraceId` и отсутствие утечек секретов/подписей/payload в логах воркера, запуск двух полноценных хостов `WorkerHost` с проверкой 0 ошибок и участия обоих воркеров на 1000 deliveries, валидация `SampleReceiver` и сквозной тест `Api → Worker → SampleReceiver`).
- Пакеты: новых пакетов не добавлялось; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: зафиксировать изменения локальным коммитом и перейти к этапу 4 («Надёжность и защита» — сначала `docs/adr/0004-circuit-breaker.md`).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (3 прогона подряд, 351/351 зелёные), `dotnet list package --vulnerable --include-transitive`.

### 2026-12-07 — Этап 3 — Диспетчер (MVP)
- Сделано:
  - в `HookRelay.Verification` реализованы `HookRelayHeaders`, `WebhookSigner` и `WebhookVerifier` (HMAC-SHA256, `FixedTimeEquals`, допуск ±5 мин через `TimeProvider`, несколько подписей/секретов, устойчивость к некорректному вводу);
  - в `HookRelay.Core` добавлены `IRandomSource`, `SystemRandomSource` и `BackoffCalculator` (`delay(n) = min(cap, base · factor^(n-1))` с jitter и защитой от переполнения); в `DeliveryOptions` `BackoffBaseSeconds`/`BackoffCapSeconds` переведены в `double`, в `WorkerOptions` добавлены `ClaimPollIntervalMilliseconds` (500) и `DatabaseReadyRetrySeconds` (2);
  - в `HookRelay.Infrastructure` реализованы `DeliveryClaimer` (сырой параметризованный SQL с `FOR UPDATE OF d SKIP LOCKED` и `now()` из БД через `NpgsqlCommand`), `WebhookSender` (именованный `HttpClient` на `SocketsHttpHandler` без редиректов, таймаут, лимит чтения 64 KB и фрагмент ответа ≤ 1024 байт), `DeliveryResultWriter` (условное обновление по `locked_by`, переходы `succeeded`/`pending`/`failed`, запись `delivery_attempts`, обновление `consecutive_failures`) и `DeliveryQueryService`;
  - в `HookRelay.Worker` реализован конвейер `DeliveryDispatcher` (`Claimer` → bounded `Channel` `ClaimBatchSize * 2` с backpressure → `SenderConcurrency` sender-задач → `ResultWriter`) и `DeliveryDispatcherWorker` с ожиданием готовности схемы БД; в `Api` и `Worker` настроено общее имя Data Protection `SetApplicationName("HookRelay")`;
  - в `HookRelay.Api` добавлены `GET /v1/deliveries` и `GET /v1/deliveries/{id}`, пример ответа добавлен в `docs/API.md`, обновлены запросы в `requests.http`;
  - в `tools/HookRelay.SampleReceiver` реализованы проверка подписи через `HookRelay.Verification` и настраиваемый режим «хаоса» (`FailureRate`, `TimeoutRate`, `TimeoutDelayMilliseconds`, `FixedDelayMilliseconds`);
  - добавлены 58 unit-тестов (`WebhookSignerTests`, `WebhookVerifierTests`, `BackoffCalculatorTests`, `WebhookSenderTests`, `OptionsValidationTests`) и 23 интеграционных теста (`DeliveryDispatcherTests`, `DeliveryEndpointsTests`, `SampleReceiverTests`, `WorkerStartupTests`, `TenantIsolationTests`), включая тест на 2 воркера и 1000 deliveries (0 дублей) и потерю lease.
- План `EXPLAIN` для claim-запроса (PostgreSQL 17, тестовая БД): `Update on deliveries d` → `CTE due` (`Limit` → `LockRows` (`FOR UPDATE OF d SKIP LOCKED`) → `Sort (d_1.next_attempt_at)` → `Nested Loop`: `Seq Scan on endpoints e` с фильтром `deleted_at IS NULL AND status = 'active'` + `Index Scan using ix_deliveries_endpoint on deliveries d_1`) → `Nested Loop` (`CTE Scan on due` + `Index Scan using pk_deliveries on deliveries d`).
- Решения: по согласованию с владельцем `Api` и `Worker` используют общее `SetApplicationName("HookRelay")`, `BackoffBaseSeconds`/`BackoffCapSeconds` переведены в `double`, в `WorkerOptions` добавлены `ClaimPollIntervalMilliseconds` и `DatabaseReadyRetrySeconds` при сохранении `HeartbeatWorker` на этапе 3, `GET /v1/deliveries` возвращает краткие элементы без `attempts`.
- Пакеты: `Microsoft.Extensions.Http` `10.0.15` (MIT), `Microsoft.AspNetCore.DataProtection` `10.0.15` (MIT); проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: независимое ревью этапа 3, ручная проверка владельцем (`DeliveryClaimer`, `DeliveryResultWriter`, тест двух воркеров, сквозной сценарий с `SampleReceiver`), локальный коммит и переход к этапу 4.
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release --no-build` (3 прогона подряд, 325/325 зелёные), `dotnet list package --vulnerable --include-transitive`.

### 2026-12-06 — Ревью и доработка этапа 2
- Сделано: устранены все 3 Major, 5 Minor и 3 Nit замечания по итогам ревью этапа 2:
  - `EventService.ListEventsAsync`: границы `from`/`to` нормализуются в UTC через `.ToUniversalTime()` перед SQL-запросом (устранено падение `500` на ненулевом смещении часового пояса в Npgsql);
  - `EventService.IngestEventAsync`: перед созданием deliveries берутся разделяемые блокировки `FOR SHARE` на строках `endpoints` (устранена гонка с `DELETE`/`PATCH` endpoint'а), добавлен быстрый read до транзакции для штатных повторов `Idempotency-Key`, уточнён `ConstraintName == "ux_events_tenant_idempotency_key"`, подсчёт исходных доставок объединён в один запрос с фильтром `ReplayOf == null`, `Guid.CreateVersion7(now)` привязан к `TimeProvider`, а `traceparent` валидируется через `ActivityContext.TryParse`;
  - `EventValidator`: добавлен рекурсивный обход `JsonElement` (до глубины 64) с проверкой `\u0000` и непарных UTF-16 суррогатов (`422` вместо `500` от PostgreSQL `jsonb`); убран лишний `.TrimEnd()`;
  - `EventEndpoints` / `ProblemResults` / `docs/API.md`: добавлен потоковый ограничитель `BoundedReadStream` для защиты от неограниченных chunked-запросов без `Content-Length`, `ProblemResults.UnsupportedMediaType`, валидация query-параметра `eventType` (`400`), метаданные OpenAPI для заголовка `Idempotency-Key`, а также примеры ответов `GET /v1/events` и `GET /v1/events/{id}` в `docs/API.md`;
  - добавлены 7 unit-тестов и 8 интеграционных тестов (фильтры `from`/`to` в UTC и `+03:00`, барьерный тест гонки `POST /v1/events` vs `DELETE /v1/endpoints/{id}`, `\u0000`/суррогаты, chunked `413`, `401` и невалидные параметры/заголовки, строгая проверка `TraceId`, неизменность `deliveries` после replay, изоляция fan-out, проверка `Idempotency-Key` в `/openapi/v1.json`).
- Решения: по согласованию с владельцем допущен параметризованный `FromSqlInterpolated("SELECT * FROM endpoints ... FOR SHARE")` в `EventService.IngestEventAsync` для сериализации fan-out с `DELETE`/`PATCH` endpoint'а.
- Следующий шаг: зафиксировать изменения локальным коммитом и перейти к этапу 3 («Диспетчер (MVP)»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release` (244/244 зелёные), `dotnet list package --vulnerable --include-transitive`.

### 2026-12-06 — Этап 2 — Приём событий
- Сделано:
  - в `HookRelay.Core` добавлен `EventValidator` (проверка `eventType`, JSON-объекта `payload`, лимита `DeliveryOptions.MaxPayloadBytes` и `Idempotency-Key` ≤ 255);
  - в `HookRelay.Infrastructure` реализован `EventService`: приём события и пакетное создание deliveries для `Active` и `CircuitOpen` endpoint'ов в одной транзакции, обработка гонки `Idempotency-Key` через `SQLSTATE 23505` (`200 OK` + `Idempotent-Replayed: true`), сохранение `traceparent`, `ListEventsAsync` (фильтры `eventType`/`from`/`to`, cursor-пагинация) и `GetEventAsync` (сводка deliveries по статусам);
  - в `HookRelay.Api` добавлены контракты и маршруты `/v1/events` (`POST`, `GET`, `GET /{id}`), ограничение размера запроса и возврат `413 Payload Too Large` (RFC 9457) при превышении; дополнен `requests.http`;
  - добавлены 21 unit-тест (`EventValidatorTests`) и 9 интеграционных тестов (`EventEndpointsTests`, `TenantIsolationTests`): гонка 50 параллельных запросов с одним `Idempotency-Key`, fan-out на разные подписки и статусы, откат транзакции при сбое между вставками `events` и `deliveries`, лимит `413`, `traceparent`, пагинация и изоляция tenant'ов.
- Решения: по согласованию с владельцем `GET /v1/events` возвращает краткие элементы без `payload` (`EventSummaryResponse` с `deliveriesCount`), `GET /v1/events/{id}` возвращает полный `payload` и агрегированную сводку `deliveries: { total, pending, inFlight, succeeded, failed }`, превышение размера во всех случаях возвращает `413 Payload Too Large`, а `(S)`-задачи `FR-A5` и `FR-C6` перенесены в этап 7.
- Пакеты: новых пакетов не добавлялось; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Проблемы и техдолг: проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: после ревью и проверки владельцем зафиксировать изменения локальным коммитом и перейти к этапу 3 («Диспетчер (MVP)»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release` (229/229 зелёные), `dotnet list package --vulnerable --include-transitive`, сценарий из `requests.http` при запущенном `docker compose up -d`.

### 2026-12-06 — Ревью и доработка этапа 1
- Сделано: устранены 2 Major и 2 Minor замечания по итогам ревью этапа 1:
  - `ApiKeyService.RevokeApiKeyAsync`: добавлена транзакция с пессимистической блокировкой строки tenant'а (`SELECT 1 FROM tenants WHERE id = {tenantId} FOR UPDATE` через `ExecuteSqlInterpolatedAsync`) и безусловной проверкой сохранения хотя бы одного активного ключа (`409 Conflict`) — исключена TOCTOU-гонка отзыва последнего ключа;
  - `EndpointService.UpdateEndpointAsync` / `DeleteEndpointAsync`: асинхронный DNS-резолв вынесен за пределы транзакции, обновление и мягкое удаление переведены на условный `ExecuteUpdateAsync` по `DeletedAt == null` внутри короткой транзакции — исключено появление «полуудалённого» endpoint'а при гонке `PATCH` и `DELETE`;
  - `Program.cs`: расширен маппинг `BadHttpRequestException` в RFC 9457 Problem Details (добавлены `415 Unsupported Media Type`, `405 Method Not Allowed` и `ReasonPhrases.GetReasonPhrase`);
  - добавлены 24 интеграционных теста в `ApiKeyEndpointsTests` и `EndpointEndpointsTests`: конкурентный отзыв двух последних ключей (разными и одним ключом), барьерный тест гонки `PATCH` vs `DELETE` во время DNS-резолва, валидация `url`/`eventTypes` и невалидный JSON на `PATCH`/`POST`, `415 Unsupported Media Type`, cursor-пагинация и невалидные `limit`/`cursor` на `/v1/endpoints` и `/v1/api-keys`.
- Решения: вместо `IsolationLevel.Serializable` выбран согласованный с владельцем `SELECT ... FOR UPDATE` на `tenants`, т.к. тестирование на PostgreSQL 17 показало, что параллельный `READ COMMITTED` `UPDATE last_used_at` в `AuthenticateAsync` разрывает цикл зависимостей SSI; отступление от ограничения сырого SQL зафиксировано в таблице решений.
- Проблемы и техдолг: в рабочем дереве находятся незакоммиченные правки ревью этапа 0 и реализация/доработка этапа 1; проверка `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила (0/8 проектов).
- Следующий шаг: зафиксировать изменения локальным коммитом и перейти к этапу 2 («Приём событий»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release` (199/199 зелёные), `dotnet list package --vulnerable --include-transitive`, сценарий из `requests.http` при запущенном `docker compose up -d`.

### 2026-12-06 — Этап 1 — Домен, tenant'ы, endpoint'ы
- Сделано:
  - в `HookRelay.Core` добавлены сущности и enum'ы всех 6 таблиц (`Guid.CreateVersion7()`), Options (`Database`, `Admin`, `Delivery`) с `ValidateOnStart`, `EventTypeMatcher`, `IHostResolver`, `IpAddressSafetyValidator` и `EndpointUrlValidator`;
  - в `HookRelay.Infrastructure` реализованы `HookRelayDbContext`, конфигурации `IEntityTypeConfiguration<T>` в `snake_case` со всеми индексами из `ARCHITECTURE.md`, миграция `Initial`, генерация/SHA-256 хэширование ключей `hr_live_…`, шифрование секретов `whsec_…` через Data Protection, `DnsHostResolver`, cursor-пагинация и прикладные сервисы (`TenantService`, `ApiKeyService`, `EndpointService`);
  - в `HookRelay.Api` подключены RFC 9457 Problem Details для всех ошибок (`400`/`401`/`404`/`409`/`422`/`500`), автомиграция при `Database:AutoMigrate = true`, проверка `X-Admin-Key` в постоянном времени (`POST /admin/tenants`), `ApiKeyAuthenticationHandler` с обновлением `last_used_at` не чаще раза в минуту, маршруты `/v1/api-keys` и `/v1/endpoints`;
  - добавлен `requests.http` для ручной проверки в Visual Studio и написаны unit- и интеграционные тесты (схема и индексы в PostgreSQL 17, отсутствие открытых секретов в БД и логах, отзыв ключей, валидация URL/SSRF, мягкое удаление endpoint'а с переводом незавершённых deliveries в `failed`/`endpoint_deleted`, изоляция tenant'ов).
- Решения: по согласованию с владельцем добавлено мягкое удаление `endpoints.deleted_at`, длина `api_keys.key_prefix` установлена в 16 символов (`hr_live_` + 8 случайных символов), `GET /v1/api-keys` возвращает только активные ключи (отражено в `docs/ARCHITECTURE.md` и `docs/API.md`); добавлен локальный манифест `dotnet-tools.json` (`dotnet-ef 10.0.15`).
- Проблемы и техдолг: в рабочем дереве находятся незакоммиченные правки ревью этапа 0 и реализация этапа 1; уязвимых пакетов не обнаружено (`dotnet list package --vulnerable --include-transitive`).
- Следующий шаг: после ручной проверки владельцем (таблицы `api_keys` и `endpoints`, индексы, `git diff`, прогон `requests.http`) зафиксировать изменения локальным коммитом и перейти к этапу 2 («Приём событий»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release` (175/175 зелёные), `dotnet list package --vulnerable --include-transitive`, сценарий из `requests.http` при запущенном `docker compose up -d`.

### 2026-12-05 — Ревью и доработка этапа 0
- Сделано: проведено независимое ревью этапа 0 и устранены 3 Major-замечания: (1) убрана глобальная мутация `Environment.SetEnvironmentVariable("OTEL_SDK_DISABLED", "true")` из `ApiFactory` — добавлен флаг `OpenTelemetryOptions.EnableOtlpExporter`, отключающий только сетевой OTLP-экспорт в тестах при сохранении активного OpenTelemetry SDK; (2) `OpenTelemetry:ServiceName` в `Api` и `Worker` переведён на чтение из провалидированного `IOptions<OpenTelemetryOptions>` через DI (без обхода `ValidateOnStart`); (3) построение хоста воркера вынесено в `WorkerHost.CreateBuilder`, добавлены интеграционные тесты старта, OpenTelemetry-провайдеров и `ValidateOnStart` для `Api` (`OptionsStartupTests`) и `Worker` (`WorkerStartupTests`).
- Решения: без новых пакетов и ADR; `HookRelay.Worker` предоставляет `WorkerHost.CreateBuilder` без публичного `Program`, исключая конфликт типов `Program` в `HookRelay.IntegrationTests`.
- Следующий шаг: закоммитить правки по итогам ревью этапа 0 и начать этап 1 («Домен, tenant'ы, endpoint'ы»).
- Как проверить: `dotnet build -c Release` (0 предупреждений), `dotnet test -c Release` (33/33 зелёные).

### 2026-12-05 — Этап 0 — Каркас решения
- Сделано: созданы 8 проектов (`src`, `tools`, `tests`) в `HookRelay.slnx` строго по границам зависимостей; настроены `Directory.Packages.props`, Options с `ValidateOnStart` (включая `HttpUrlAttribute` для `OtlpEndpoint`), Serilog (compact JSON) и OpenTelemetry OTLP в `Api` и `Worker`; реализованы `/health/live`, `/health/ready`, `/openapi/v1.json` (все среды, по `docs/API.md`) + Scalar (только Development), `HeartbeatWorker` (`PeriodicTimer` + `TimeProvider`), заглушка `SampleReceiver`; написаны unit-тесты (`OptionsValidationTests`, детерминированный `HeartbeatWorkerTests` на `FakeTimeProvider`) и интеграционные тесты (`ApiFactory` с `OTEL_SDK_DISABLED=true`, `HealthEndpointTests`, `OpenApiEndpointTests`, `OptionsStartupTests`, Testcontainers `postgres:17` `SELECT 1`); обновлены `README.md` и `.github/workflows/ci.yml`. Проверены `docker compose up -d`, `GET /health/ready` (`200`), поступление трейсов в Grafana Tempo и метрик (`http_server_request_duration_seconds_count`) в Prometheus (`http://localhost:3000`), а также зелёный прогон GitHub Actions `CI #3` (коммит `643f94c`, 1m 12s).
- Решения: [ADR-0003](adr/0003-solution-structure.md); в `.editorconfig` для `tests/**/*.cs` отключено `CA1707` (подчёркивания в именах тестов `Method_Scenario_ExpectedResult` по `AGENTS.md`); в `.github/workflows/ci.yml` в триггер `push` добавлена ветка `master`; `app.MapOpenApi()` вынесен за пределы `IsDevelopment()` по `docs/API.md`.
- Проблемы и техдолг: после релиза .NET 11 `Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0` несовместим с `net10.0` (закреплён на `10.0.4`), а `Serilog.AspNetCore` / `Serilog.Extensions.Hosting` / `Serilog.Settings.Configuration` 11.x и `OpenTelemetry.*` `1.21.0` транзитивно тянули `Microsoft.Extensions.*` и `System.Diagnostics.DiagnosticSource` `11.0.0` — они переведены на `10.0.0`/`10.0.1` и `1.20.1`. Проверка `dotnet list package --include-transitive` подтверждает отсутствие пакетов `11.x`; `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила.
- Следующий шаг: начать этап 1 («Домен, tenant'ы, endpoint'ы»).
- Как проверить: `docker compose up -d`, `dotnet build -c Release`, `dotnet test -c Release`, `dotnet run --project src/HookRelay.Api` (`GET /health/ready` → `200`, Grafana `http://localhost:3000`).

## Добавленные пакеты

| Пакет | Версия | Лицензия | Зачем |
|---|---|---|---|
| `coverlet.collector` | 6.0.4 | MIT | Сбор покрытия тестами (шаблон xUnit) |
| `EFCore.NamingConventions` | 10.0.1 | Apache-2.0 | Соглашение `snake_case` для EF Core / PostgreSQL |
| `Microsoft.AspNetCore.DataProtection` | 10.0.15 | MIT | Шифрование и расшифровка секретов endpoint'ов в `Infrastructure`, `Api` и `Worker` (общее приложение `"HookRelay"`) |
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.15 | MIT | `WebApplicationFactory` для интеграционных тестов API |
| `Microsoft.AspNetCore.OpenApi` | 10.0.15 | MIT | Генерация OpenAPI-документации |
| `Microsoft.EntityFrameworkCore.Design` | 10.0.15 | MIT | Генерация миграций EF Core (`dotnet ef`, `PrivateAssets=all`) |
| `Microsoft.Extensions.Http` | 10.0.15 | MIT | `IHttpClientFactory` / `SocketsHttpHandler` для `WebhookSender` в `Infrastructure` |
| `Microsoft.Extensions.TimeProvider.Testing` | 10.11.1 | MIT | `FakeTimeProvider` для детерминированных тестов |
| `Microsoft.NET.Test.Sdk` | 17.14.1 | MIT | Инфраструктура запуска тестов .NET |
| `Npgsql.EntityFrameworkCore.PostgreSQL` | 10.0.4 | PostgreSQL | Провайдер EF Core для PostgreSQL |
| `OpenTelemetry.Exporter.OpenTelemetryProtocol` | 1.20.1 | Apache-2.0 | Экспорт трейсов и метрик по OTLP |
| `OpenTelemetry.Extensions.Hosting` | 1.20.1 | Apache-2.0 | Интеграция OpenTelemetry с `IHost` |
| `OpenTelemetry.Instrumentation.AspNetCore` | 1.20.1 | Apache-2.0 | Автоинструментирование входящих HTTP-запросов API |
| `OpenTelemetry.Instrumentation.Http` | 1.20.1 | Apache-2.0 | Автоинструментирование исходящих HTTP-запросов |
| `Scalar.AspNetCore` | 3.4.3 | MIT | UI-документация OpenAPI (`/scalar`) в Development |
| `Serilog.AspNetCore` | 10.0.0 | Apache-2.0 | Структурное логирование в `HookRelay.Api` |
| `Serilog.Extensions.Hosting` | 10.0.0 | Apache-2.0 | Структурное логирование в `HookRelay.Worker` |
| `Serilog.Formatting.Compact` | 3.1.0 | Apache-2.0 | Форматтер compact JSON для консоли |
| `Serilog.Settings.Configuration` | 10.0.1 | Apache-2.0 | Чтение конфигурации Serilog из `appsettings` |
| `Serilog.Sinks.Console` | 6.1.2 | Apache-2.0 | Вывод логов Serilog в консоль |
| `Shouldly` | 4.3.0 | BSD-3-Clause | Читаемые утверждения в unit- и интеграционных тестах |
| `Testcontainers.PostgreSql` | 4.17.0 | MIT | Реальный PostgreSQL 17 в Docker для интеграционных тестов |
| `xunit` | 2.9.3 | Apache-2.0 | Фреймворк тестирования |
| `xunit.runner.visualstudio` | 3.1.4 | Apache-2.0 | Тест-раннер xUnit для `dotnet test` и Visual Studio |

## Решения и отклонения от документов

- В `.editorconfig` для `[tests/**/*.cs]` отключено правило `CA1707` (`dotnet_diagnostic.CA1707.severity = none`), так как стандарт `AGENTS.md` требует имена тестов вида `Method_Scenario_ExpectedResult` с подчёркиваниями.
- В `.github/workflows/ci.yml` в триггер `push.branches` добавлена ветка `master` (рядом с `main`), так как основная ветка репозитория — `master`.
- Для сохранения ссылочной целостности `deliveries.endpoint_id -> endpoints.id` при `DELETE /v1/endpoints/{id}` согласовано мягкое удаление `endpoints.deleted_at` с переводом незавершённых доставок в `failed` (`last_error = 'endpoint_deleted'`), отражено в `docs/ARCHITECTURE.md`.
- Длина `api_keys.key_prefix` согласована в 16 символов (`hr_live_` + первые 8 символов случайной части), а `GET /v1/api-keys` возвращает только активные ключи (`revoked_at IS NULL`), отражено в `docs/ARCHITECTURE.md` и `docs/API.md`.
- В `ApiKeyService.RevokeApiKeyAsync` по согласованию с владельцем допущен параметризованный `ExecuteSqlInterpolatedAsync("SELECT 1 FROM tenants WHERE id = {tenantId} FOR UPDATE")` (сверх `claim`/`cleanup` в `AGENTS.md`) для сериализации отзыва ключей поверх конкурентных `READ COMMITTED`-обновлений `last_used_at` при аутентификации.
- В `EventService.IngestEventAsync` по согласованию с владельцем допущен параметризованный `FromSqlInterpolated("SELECT * FROM endpoints ... FOR SHARE")` (сверх `claim`/`cleanup` в `AGENTS.md`) для сериализации fan-out с конкурентным `DELETE`/`PATCH` endpoint'а без блокировки параллельных `POST /v1/events`.
- Для этапа 3 по согласованию с владельцем: `DeliveryOptions.BackoffBaseSeconds` и `BackoffCapSeconds` переведены в `double` (с сохранением значений по умолчанию `5.0` и `3600.0`), в `WorkerOptions` добавлены `ClaimPollIntervalMilliseconds` (500) и `DatabaseReadyRetrySeconds` (2), Data Protection в `Api` и `Worker` настроен с общим `SetApplicationName("HookRelay")`, `GET /v1/deliveries` возвращает краткие элементы без `attempts` (отражено в `docs/API.md`).
- Для этапа 4 ([ADR-0004](adr/0004-circuit-breaker.md)) по согласованию с владельцем: добавлены `Circuit:MaxTripsBeforeDisable` (5), `Worker:ProbePollIntervalMilliseconds` (5000), `Worker:ShutdownDrainTimeoutSeconds` (30) и `Delivery:MaxBulkReplayCount` (1000); время расписания (`next_attempt_at`, `circuit_open_until`) сравнивается с `@now` из `TimeProvider`, а короткие lease (`locked_until`, `probe_locked_until`) — строго с `now()` БД (синхронизировано в `docs/ARCHITECTURE.md`); при `replay`/`replay-failed`/`test` удалённый endpoint возвращает `404 Not Found`, неудалённый `disabled` endpoint — `403 Forbidden`, а превышение `MaxBulkReplayCount` — `422 Unprocessable Entity` (отражено в `docs/API.md`); допущены параметризованные `FromSqlInterpolated(... FOR SHARE/FOR UPDATE)` в `DeliveryResultWriter`, `DeliveryReplayService` и `EndpointService.SendTestEventAsync`, а также сессионная advisory-блокировка `pg_try_advisory_lock`/`pg_advisory_unlock` в `RetentionCleanupService` для исключения `40P01` при конкурентной очистке таблиц с самоссылочным `deliveries.replay_of`.
- Для этапа 5 по согласованию с владельцем:
  - ключи Data Protection между `Api` и `Worker` в Docker сохраняются на общем томе `dpkeys` через настройку `DataProtection:KeysPath` (без новых пакетов и миграций);
  - добавлен глобальный observable gauge `hookrelay.endpoints.by_status` (`status` = `active`/`circuit_open`/`disabled`) в том же 10-секундном опросе БД, в `docs/ARCHITECTURE.md` §11 отмечено, что агрегатные метрики не раскрывают данные отдельных tenant'ов;
  - `HookRelay.Worker` сохраняет `Microsoft.NET.Sdk.Worker` с `<FrameworkReference Include="Microsoft.AspNetCore.App" />` и опциональным `WorkerHealthServer` (`Worker:HealthUrl`, выключен по умолчанию, `http://+:8081` в Docker), делегирующим `/health/live` и `/health/ready` в `HealthCheckService` основного DI-контейнера; решение зафиксировано в [ADR-0005](adr/0005-worker-health-endpoint.md); в Dockerfile'ах нет `HEALTHCHECK` (в compose используется `postgres: condition: service_healthy`);
  - в `HealthEndpointTests` проверка `/health/ready` разделена на `GetHealthReady_WhenDatabaseAvailable_ReturnsOk` (`DatabaseApiFactory`) и `GetHealthReady_WhenDatabaseUnavailable_ReturnsServiceUnavailable` (`ApiFactory` с коротким таймаутом).
  - в `HookRelay.Infrastructure` добавлены `Serilog.Formatting.Compact` и `Microsoft.AspNetCore.DataProtection` (без новых пакетов в решении), чтобы унифицировать `HookRelayLogEnricher`, `RedactingCompactJsonFormatter` и `AddHookRelayDataProtection()`.

## Вопросы к владельцу

- —

## Техдолг и известные проблемы

- —
