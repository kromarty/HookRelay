# PROGRESS

Единственная «память» между сеансами с агентами. Агент читает файл в начале и обновляет в конце каждого сеанса. Держите файл коротким: старое сворачивайте в одну строку.

## Текущее состояние

- Текущий этап: **6. Производительность и документация — завершён**; следующий: **7. Расширения (опционально)**
- Последнее обновление: 2026-12-16
- Сборка и тесты: `dotnet build -c Release` — 0 предупреждений, 0 ошибок; `dotnet test -c Release` — 309 unit + 205 integration пройдены (514/514, 0 пропущено); `dotnet list package --vulnerable --include-transitive` — 0/8 проектов с уязвимостями

## Статус этапов

| Этап | Статус | Дата завершения | Примечание |
|---|---|---|---|
| 0. Каркас | завершён | 2026-12-05 | Каркас, хосты, ревью + фиксы, тесты (33/33), Grafana OTLP, CI #3 (`643f94c`) зелёный |
| 1. Домен, tenant'ы, endpoint'ы | завершён | 2026-12-06 | Схема БД + миграция `Initial`, `X-Admin-Key`, API-ключи, CRUD endpoint'ов + Data Protection, SSRF, ревью + фиксы, тесты (199/199) |
| 2. Приём событий | завершён | 2026-12-06 | `POST /v1/events` (идемпотентность `23505`, fan-out + `FOR SHARE`, `413`), `GET /v1/events` и `GET /v1/events/{id}`, `traceparent`, ревью + фиксы, тесты (244/244) |
| 3. Диспетчер (MVP) | завершён | 2026-12-07 | MVP диспетчера, `Verification`, `BackoffCalculator`, claim + `EXPLAIN`, `WebhookSender`, `DeliveryResultWriter`, `GET /v1/deliveries*`, `SampleReceiver`, ревью + фиксы, тесты (351/351) |
| 4. Надёжность и защита | завершён | 2026-12-08 | `ADR-0004`, circuit breaker + half-open probe, `410`/`Retry-After`/авто-`disabled`, SSRF `ConnectCallback`, `maxConcurrency` + graceful shutdown, восстановление, replay + ротация + ping, retention, ревью + фиксы, тесты (431/431), коммит `70d45e4` |
| 5. Наблюдаемость и эксплуатация | завершён | 2026-12-14 | Метрики/трейсы OTel (`ADR-0005`), Serilog + редакция (вкл. `@x` и незакрытые кавычки), `/health/ready`, Dockerfiles + `profile: full`, Grafana (provisioning + `max`), `demo.ps1`/`smoke.ps1`, 3 раунда ревью + фиксы, тесты (504/504) |
| 6. Производительность и документация | завершён | 2026-12-16 | 4 раунда `Review.md` закрыты: `FOR KEY SHARE`/`FOR NO KEY UPDATE`/`FOR UPDATE`, k6 (`ingest`/`e2e`/`drain`), 3× замеры (до `500/501` req/del с в `e2e`; дренаж 2w `1.84×` при `200 мс` дефолт / `1.09×` при `0 мс`), `1k` endpoint `EXPLAIN` (`OR` vs `UNION ALL`), скриншот Grafana, `PERFORMANCE.md`, `ARCHITECTURE.md`, ADR `0001`/`0003`/`0004`, `README.md`, CI TRX + summary, тесты (514/514) |
| 7. Расширения | не начат | | |

## Журнал сеансов (новые записи сверху)

### 2026-12-16 — Приёмка и завершение этапа 6
- Сделано:
  - проверены все критерии приёмки этапа 6 из [STAGES.md](STAGES.md) и проекта из [TZ.md](TZ.md) §10 (подробно приведены в отчёте приёмки);
  - пройдены все 4 раунда независимого ревью [Review.md](../Review.md) (финальный вердикт: **готово**, все `Major`/`Minor`/`Nit` устранены, формулировки в [README.md](../README.md) и [PERFORMANCE.md](PERFORMANCE.md) скорректированы под разброс повторных прогонов);
  - проверены `dotnet build -c Release` (0 предупреждений, 0 ошибок), `dotnet test -c Release` (309 unit + 205 integration = 514/514, 0 пропущено) и `dotnet list package --vulnerable --include-transitive` (0/8 проектов с уязвимостями);
  - проверен `git diff -- tests/`: 0 пропущенных/удалённых/ослабленных тестов (+10 новых тестов относительно 504 на этапе 5); проверено отсутствие реальных секретов в изменённых и новых файлах.
- Решения: [ADR-0001](adr/0001-postgres-as-queue.md), [ADR-0003](adr/0003-solution-structure.md), [ADR-0004](adr/0004-circuit-breaker.md) и согласованные решения этапа 6 (пропуск `README.ru.md` и публичного демо, встроенный TRX + `$GITHUB_STEP_SUMMARY` в CI, `Check vulnerable packages` с `::warning::`, матрица блокировок `FOR KEY SHARE`/`FOR NO KEY UPDATE`/`FOR UPDATE`, отражённая в разделе «Решения и отклонения от документов»).
- Пакеты: новых пакетов на этапе 6 не добавлялось (все используемые пакеты с лицензиями зафиксированы в таблице ниже).
- Проблемы и техдолг: риск `BitmapOr` в `ClaimSql` на 1 000+ активных endpoint'ов при отстающем `autovacuum` и потолок одного горячего endpoint'а зафиксированы в [ARCHITECTURE.md](ARCHITECTURE.md) §13 и «Техдолг и известные проблемы»; неотслеживаемый `Review.md` остаётся в рабочей директории (не коммитить).
- Следующий шаг: ручная проверка владельцем (чистый 5-минутный запуск по README, удаление/исключение `Review.md`, локальный коммит, `push` и проверка зелёного CI в GitHub Actions); далее опциональный этап 7.
- Как проверить: `dotnet build -c Release`, `dotnet test -c Release`, `dotnet list package --vulnerable --include-transitive`, `docker compose --profile full up -d --build` + `.\deploy\smoke.ps1` + `.\loadtests\run.ps1 -Scenario all`.

### 2026-12-16 — Исправление замечаний четвёртого ревью этапа 6 (`Review.md`, раунд 4)
- Сделано (закрыты m1, m2, Nit 1–2):
  - **m1 (`150 мс`, `64` отправки/воркер):** в [PERFORMANCE.md](PERFORMANCE.md), [README.md](../README.md) и [ADR-0001](adr/0001-postgres-as-queue.md) зафиксирован высокий разброс на Docker/WSL2 (`312–413` в базовой серии и `239–662 del/s` при ревью — рост `1.14×` обозначен как нестабильный, а его причина — как предположение).
  - **m2 (сплит в Prometheus):** в [PERFORMANCE.md](PERFORMANCE.md) исправлена привязка пар сплита (`200 мс`: `1989/2011`, `1972/2028`, `1998/2002`; `150 мс`: `1980/2020`, `1983/2017`, `2049/1951`) и формулировка «во всех 9 прогонах с двумя воркерами» (вместо 18).
  - **Nit 1–2 ([run.ps1](../loadtests/run.ps1)):** в `-Scenario drain` добавлен `--build` перед накоплением очереди и проверка `Succeeded == $DrainEvents && Failed == 0 && Remaining == 0` с возвратом ненулевого кода при неудачных доставках.
- Как проверить: AST-проверка `loadtests/run.ps1`, `dotnet build -c Release`, `dotnet test -c Release --no-build`.

### 2026-12-16 — Исправление замечаний третьего ревью этапа 6 (`Review.md`, раунд 3)
- Сделано (закрыты M1, m1, m2, Nit 1–2):
  - **M1 (полнота серий дренажа и сужение вывода):** в [PERFORMANCE.md](PERFORMANCE.md), [README.md](../README.md) и [ADR-0001](adr/0001-postgres-as-queue.md) добавлена 3-я серия дренажа (`150 мс` HTTP RTT, тюнинг `SenderConcurrency=64`, `maxConcurrency=16`, `4 000` доставок: `207.65 / 319.22 / 308.43` → **`308.43 del/s`** на 1 воркере и `351.17 / 413.03 / 312.22` → **`351.17 del/s`** на 2 воркерах, рост **`1.14×`**, сплит `~2000/2000`, `0` дублей), а вывод о почти линейном росте сужен до настроек ТЗ по умолчанию при `200 мс` (`1.84×`, 32 → 64 отправки).
  - **m1 (воспроизводимость дренажа):** добавлен сценарий [loadtests/drain.js](../loadtests/drain.js) и режим `-Scenario drain` в [loadtests/run.ps1](../loadtests/run.ps1) (остановка воркеров, накопление очереди, запуск 1/2 воркеров, SQL-сводка); в [PERFORMANCE.md](PERFORMANCE.md) §3 и [README.md](../README.md) приведены команды воспроизведения с `SAMPLE_RECEIVER_FIXED_DELAY_MS` и запросом сплита в Prometheus (`hookrelay_deliveries_attempts_total`, т.к. `deliveries.locked_by` очищается после завершения).
  - **m2 (точность описания потолка одного endpoint'а):** в [PERFORMANCE.md](PERFORMANCE.md), [ARCHITECTURE.md](ARCHITECTURE.md) §13 и [README.md](../README.md) разделены диапазоны **`29–286 del/s`** (во время приёма `500/s`, `first_attempt p99 = 17.4–91.5 с`) и **`123–316 del/s`** (средняя за весь прогон с дренажом), а просадка до `29–42 del/s` обозначена как предположение (лог WAL checkpoint именно этого прогона не приложен).
  - **Nit 1–2:** удалён временный файл `tests/HookRelay.IntegrationTests/EventEndpointsTests.cs~RF7f24512.TMP`; старые записи журнала сеансов свёрнуты в краткие однострочные сводки.
- Пакеты: новых пакетов не добавлялось; `dotnet list package --vulnerable --include-transitive` уязвимостей не выявил (0/8 проектов).
- Следующий шаг: приёмка этапа 6 (`/stage-finish`) и локальный коммит владельцем.
- Как проверить: `dotnet build -c Release`, `dotnet test -c Release --no-build`, `dotnet list package --vulnerable --include-transitive`.

### 2026-12-15 — Исправление замечаний повторного ревью этапа 6 (`Review.md`, раунд 2)
- Сделано (закрыты M1–M3, m1–m3, Nit 1–3): `ProbeClaimSql` переведён на `FOR NO KEY UPDATE OF e SKIP LOCKED` + тест `ProbeClaim_ConcurrentWithIngestEvent_ClaimsProbeWithoutSkipping` (`ARCHITECTURE.md` §8, `ADR-0004`); по данным `hookrelay-bench_pgdata` показаны все 6 прогонов `ingest` с `first_attempt p50/p99` и потолком одного endpoint'а (`PERFORMANCE.md` §6); на `-p hookrelay-drain` проведены серии 3× дренажа 1 vs 2 воркера (`200 мс` дефолт: `151.10 → 277.34 del/s`, `1.84×`; `0 мс` тюнинг: `851.43 → 930.49 del/s`, `1.09×`); уточнён `ADR-0001` и проверен `UNION ALL` в `d0` через `EXPLAIN`; добавлены тесты обратной гонки `DELETE`/`PATCH` → приём (`EventEndpointsTests`) и 3 unit-теста `EndpointConcurrencyLimiterTests`; удалён `GetClaimedCountsSnapshot()`; добавлены команды `tuned` в `README.md`; пересчитано дедуплицированное покрытие без миграций и `obj/`: `Core` `96.11%` (`88.31%` сырое), `Infrastructure` `94.31%` (`93.48%` без миграций), `Verification` `96.49%`, `Api` `91.83%`, `Worker` `92.32%`.
- Пакеты и проверка: без новых пакетов; `514/514` тестов, 0 предупреждений, 0 уязвимостей.

### Свёрнутые ранние сеансы (2026-12-05 — 2026-12-15)
- **2026-12-15 (этап 6, старт и раунд 1 ревью):** нагрузочные тесты `loadtests/` (`ingest.js`, `e2e.js`, `run.ps1`, `docker-compose.scale.yml`, `tuned.yml`), снятие `FOR SHARE ↔ FOR UPDATE` (`FOR KEY SHARE`/`FOR NO KEY UPDATE`/`FOR UPDATE`), точечное пробуждение `DeliveryDispatcher`, лимиты пулов Npgsql, `1k` endpoint `EXPLAIN`, скриншот Grafana (`[5m]`), `PERFORMANCE.md`, `README.md`, CI TRX + summary.
- **2026-12-15 (фиксы после этапа 5):** устранён флейк в `ReliabilityTests.GracefulShutdown_DrainsInFlightAndReleasesUnstartedAndTimedOutLeases` (`probeRequestStarted`, 504/504).
- **2026-12-13..14 (этап 5 и 3 раунда ревью):** OTel-метрики/трейсы (`HookRelayTelemetry`), Serilog + редакция (`RedactingCompactJsonFormatter`), `/health/ready` и `WorkerHealthServer` (`ADR-0005`), Data Protection том `dpkeys`, Dockerfile'ы + `profile: full`, Grafana dashboard/provisioning, `demo.ps1`, `smoke.ps1` (504/504).
- **2026-12-07..08 (этап 4 и ревью):** circuit breaker + half-open probe (`ADR-0004`), SSRF `ConnectCallback`, `maxConcurrency` (`EndpointConcurrencyLimiter`), graceful shutdown, `Retry-After`/`410`, replay + ротация секретов + ping, retention с advisory lock (431/431).
- **2026-12-07 (этап 3 и ревью):** `HookRelay.Verification`, `BackoffCalculator`, `DeliveryClaimer` (`LATERAL` + `SKIP LOCKED`), `WebhookSender`, `DeliveryResultWriter`, диспетчер и `SampleReceiver` (351/351).
- **2026-12-06 (этап 2 и ревью):** приём и запросы `/v1/events`, fan-out с идемпотентностью `23505`, `BoundedReadStream`, валидация JSON (244/244).
- **2026-12-06 (этап 1 и ревью):** схема БД и миграция `Initial`, tenant'ы, `X-Admin-Key`, API-ключи SHA-256, CRUD `/v1/endpoints`, Data Protection и DNS-валидация (199/199).
- **2026-12-05 (этап 0 и ревью):** каркас 8 проектов (`ADR-0003`), Options `ValidateOnStart`, Serilog, OTel, `/health/*`, OpenAPI/Scalar, CI (33/33).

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
  - `HookRelay.Worker` сохраняет `Microsoft.NET.Sdk.Worker` с `<FrameworkReference Include="Microsoft.AspNetCore.App" />` и опциональным `WorkerHealthServer` (`Worker:HealthUrl`, выключен по умолчанию, `http://+:8081` в Docker), делегиющим `/health/live` и `/health/ready` в `HealthCheckService` основного DI-контейнера; решение зафиксировано в [ADR-0005](adr/0005-worker-health-endpoint.md); в Dockerfile'ах нет `HEALTHCHECK` (в compose используется `postgres: condition: service_healthy`);
  - в `HealthEndpointTests` проверка `/health/ready` разделена на `GetHealthReady_WhenDatabaseAvailable_ReturnsOk` (`DatabaseApiFactory`) и `GetHealthReady_WhenDatabaseUnavailable_ReturnsServiceUnavailable` (`ApiFactory` с коротким таймаутом).
  - в `HookRelay.Infrastructure` добавлены `Serilog.Formatting.Compact` и `Microsoft.AspNetCore.DataProtection` (без новых пакетов в решении), чтобы унифицировать `HookRelayLogEnricher`, `RedactingCompactJsonFormatter` и `AddHookRelayDataProtection()`.

- В рамках доработки этапа 6 (`Review.md`, замечания M1 раунда 1 и M1 раунда 2) согласовано обновление матрицы блокировок строк `endpoints` (сверх `claim`/`cleanup` в `AGENTS.md`): `EventService.IngestEventAsync`, `EndpointService.SendTestEventAsync` и `DeliveryReplayService` используют `FOR KEY SHARE`, `DeliveryResultWriter.WriteResultAsync` и `DeliveryClaimer.ProbeClaimSql` — `FOR NO KEY UPDATE` (несовместим с другими писателями/воркерами и `FOR UPDATE`, но не блокируется `FOR KEY SHARE`), а `EndpointService.UpdateEndpointAsync` и `DeleteEndpointAsync` берут явный `FOR UPDATE` в начале транзакции (отражено в `docs/ARCHITECTURE.md` и `docs/adr/0004-circuit-breaker.md`).
- Для этапа 6 по согласованию с владельцем: `README.ru.md` и деплой публичного демо пропущены; публикация отчёта о тестах в CI реализована встроенным способом (TRX + `$GITHUB_STEP_SUMMARY`, `permissions: contents: read`); `Check vulnerable packages` оставлен с `::warning::`; значения по умолчанию `TZ.md` §9 не менялись.

## Вопросы к владельцу

- —

## Техдолг и известные проблемы

- **`ClaimSql` при `1 000+` активных endpoint'ов (`m1`):** при отставании `autovacuum` от интенсивного обновления `deliveries` (накопление stale/dead ссылок в `ix_deliveries_inflight_lease`) PostgreSQL может переключать подзапрос `d0` с `Index Scan using ix_deliveries_endpoint_due` (`1.85 мс` при пустой очереди, `4.86 мс` после vacuum при 1 000 готовых доставок) на `BitmapOr` (`~1.35 с` в [PERFORMANCE.md §5.1](PERFORMANCE.md)). Смягчается агрессивным `autovacuum` на `deliveries` и/или переводом `d0` на `UNION ALL` (два раздельных `Index Scan`, проверено в `EXPLAIN`: `11.03 мс` и `8308` buffers после vacuum против `4.86 мс` и `5002` buffers у `OR`, без риска `BitmapOr`).
- В рабочем дереве остаётся неотслеживаемый `Review.md` (не включать в коммит без команды владельца).
