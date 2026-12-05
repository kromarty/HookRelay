# PROGRESS

Единственная «память» между сеансами с агентами. Агент читает файл в начале и обновляет в конце каждого сеанса. Держите файл коротким: старое сворачивайте в одну строку.

## Текущее состояние

- Текущий этап: **0. Каркас — выполнен (ожидает проверки владельцем)**
- Последнее обновление: 2026-12-05
- Сборка и тесты: `dotnet build -c Release` — 0 предупреждений, 0 ошибок; `dotnet test -c Release` — 13 unit + 9 integration пройдены (22/22)

## Статус этапов

| Этап | Статус | Дата завершения | Примечание |
|---|---|---|---|
| 0. Каркас | выполнен (на проверке) | | Ожидает приёмки владельцем; CI в GitHub требует проверки после push |
| 1. Домен, tenant'ы, endpoint'ы | не начат | | |
| 2. Приём событий | не начат | | |
| 3. Диспетчер (MVP) | не начат | | |
| 4. Надёжность и защита | не начат | | |
| 5. Наблюдаемость и эксплуатация | не начат | | |
| 6. Производительность и документация | не начат | | |
| 7. Расширения | не начат | | |

## Журнал сеансов (новые записи сверху)

### 2026-12-05 — Этап 0 — Каркас решения
- Сделано: созданы 8 проектов (`src`, `tools`, `tests`) в `HookRelay.slnx` строго по границам зависимостей; настроены `Directory.Packages.props`, Options с `ValidateOnStart` (включая `HttpUrlAttribute` для `OtlpEndpoint`), Serilog (compact JSON) и OpenTelemetry OTLP в `Api` и `Worker`; реализованы `/health/live`, `/health/ready`, `/openapi/v1.json` (все среды, по `docs/API.md`) + Scalar (только Development), `HeartbeatWorker` (`PeriodicTimer` + `TimeProvider`), заглушка `SampleReceiver`; написаны unit-тесты (`OptionsValidationTests`, детерминированный `HeartbeatWorkerTests` на `FakeTimeProvider`) и интеграционные тесты (`ApiFactory` с `OTEL_SDK_DISABLED=true`, `HealthEndpointTests`, `OpenApiEndpointTests`, `OptionsStartupTests`, Testcontainers `postgres:17` `SELECT 1`); обновлены `README.md` и `.github/workflows/ci.yml`. Проверены `docker compose up -d`, `GET /health/ready` (`200`), поступление трейсов в Grafana Tempo и метрик (`http_server_request_duration_seconds_count`) в Prometheus (`http://localhost:3000`).
- Решения: [ADR-0003](adr/0003-solution-structure.md); в `.editorconfig` для `tests/**/*.cs` отключено `CA1707` (подчёркивания в именах тестов `Method_Scenario_ExpectedResult` по `AGENTS.md`); в `.github/workflows/ci.yml` в триггер `push` добавлена ветка `master`; `app.MapOpenApi()` вынесен за пределы `IsDevelopment()` по `docs/API.md`.
- Проблемы и техдолг: после релиза .NET 11 `Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0` несовместим с `net10.0` (закреплён на `10.0.4`), а `Serilog.AspNetCore` / `Serilog.Extensions.Hosting` / `Serilog.Settings.Configuration` 11.x и `OpenTelemetry.*` `1.21.0` транзитивно тянули `Microsoft.Extensions.*` и `System.Diagnostics.DiagnosticSource` `11.0.0` — они переведены на `10.0.0`/`10.0.1` и `1.20.1`. Проверка `dotnet list package --include-transitive` подтверждает отсутствие пакетов `11.x`; `dotnet list package --vulnerable --include-transitive` уязвимостей не выявила.
- Следующий шаг: приёмка этапа 0 владельцем и проверка CI на GitHub после push; затем старт этапа 1 («Домен, tenant'ы, endpoint'ы»).
- Как проверить: `docker compose up -d`, `dotnet build -c Release`, `dotnet test -c Release`, `dotnet run --project src/HookRelay.Api` (`GET /health/ready` → `200`, Grafana `http://localhost:3000`).

## Добавленные пакеты

| Пакет | Версия | Лицензия | Зачем |
|---|---|---|---|
| `coverlet.collector` | 6.0.4 | MIT | Сбор покрытия тестами (шаблон xUnit) |
| `EFCore.NamingConventions` | 10.0.1 | Apache-2.0 | Соглашение `snake_case` для EF Core / PostgreSQL |
| `Microsoft.AspNetCore.Mvc.Testing` | 10.0.15 | MIT | `WebApplicationFactory` для интеграционных тестов API |
| `Microsoft.AspNetCore.OpenApi` | 10.0.15 | MIT | Генерация OpenAPI-документации |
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

## Вопросы к владельцу

- Проверить и принять этап 0 (включая проверку CI на GitHub после push).

## Техдолг и известные проблемы

- —
