# PROGRESS

Единственная «память» между сеансами с агентами. Агент читает файл в начале и обновляет в конце каждого сеанса. Держите файл коротким: старое сворачивайте в одну строку.

## Текущее состояние

- Текущий этап: **1. Домен, tenant'ы, endpoint'ы — завершён** (следующий: **2. Приём событий**)
- Последнее обновление: 2026-12-06
- Сборка и тесты: `dotnet build -c Release` — 0 предупреждений, 0 ошибок; `dotnet test -c Release` — 115 unit + 84 integration пройдены (199/199)

## Статус этапов

| Этап | Статус | Дата завершения | Примечание |
|---|---|---|---|
| 0. Каркас | завершён | 2026-12-05 | Каркас, хосты, ревью + фиксы, тесты (33/33), Grafana OTLP, CI #3 (`643f94c`) зелёный |
| 1. Домен, tenant'ы, endpoint'ы | завершён | 2026-12-06 | Схема БД + миграция `Initial`, `X-Admin-Key`, API-ключи, CRUD endpoint'ов + Data Protection, SSRF, ревью + фиксы, тесты (199/199) |
| 2. Приём событий | не начат | | |
| 3. Диспетчер (MVP) | не начат | | |
| 4. Надёжность и защита | не начат | | |
| 5. Наблюдаемость и эксплуатация | не начат | | |
| 6. Производительность и документация | не начат | | |
| 7. Расширения | не начат | | |

## Журнал сеансов (новые записи сверху)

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
| `Microsoft.AspNetCore.DataProtection.Abstractions` | 10.0.15 | MIT | Шифрование секретов подписи endpoint'ов (`whsec_…`) в `Infrastructure` |
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.15 | MIT | `WebApplicationFactory` для интеграционных тестов API |
| `Microsoft.AspNetCore.OpenApi` | 10.0.15 | MIT | Генерация OpenAPI-документации |
| `Microsoft.EntityFrameworkCore.Design` | 10.0.15 | MIT | Генерация миграций EF Core (`dotnet ef`, `PrivateAssets=all`) |
| `Microsoft.Extensions.Hosting` | 10.0.15 | MIT | Хост фоновой службы `HookRelay.Worker` |
| `Microsoft.Extensions.Options.DataAnnotations` | 10.0.15 | MIT | Валидация Options через DataAnnotations в Worker |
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

## Вопросы к владельцу

- —

## Техдолг и известные проблемы

- —
