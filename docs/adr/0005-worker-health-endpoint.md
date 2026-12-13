# ADR-0005: HTTP health-эндпоинты в HookRelay.Worker

- Статус: принято
- Дата: 2026-12-13

## Контекст

Критерии этапа 5 требуют проверки готовности (`/health/ready`) не только для `HookRelay.Api`, но и для `HookRelay.Worker` (проверка доступности схемы БД). При этом `HookRelay.Worker` изначально создан на `Microsoft.NET.Sdk.Worker` как фоновая служба (`IHost`) без HTTP-сервера, его `WorkerHost.CreateBuilder` используется напрямую интеграционными тестами, а в тестах запускаются несколько экземпляров воркера одновременно.

## Решение

Проект `HookRelay.Worker` сохраняет `Sdk="Microsoft.NET.Sdk.Worker"` и сигнатуру `WorkerHost.CreateBuilder`, но подключает `<FrameworkReference Include="Microsoft.AspNetCore.App" />` (и соответствующий runtime-образ `mcr.microsoft.com/dotnet/aspnet:10.0`). Регистрация `AddHealthChecks()` и `WorkerSchemaHealthCheck` выполняется в **основном** DI-контейнере воркера. Внутренний Kestrel (`WebApplication.CreateSlimBuilder`) запускается фоновой службой `WorkerHealthServer` только тогда, когда задан `Worker:HealthUrl` (в локальной разработке и тестах пусто — порт не занимается; в Docker — `http://+:8081`), и делегирует `/health/live` и `/health/ready` в `HealthCheckService` основного контейнера. В `src/HookRelay.Worker/Program.cs` точка входа явно помещена в `namespace HookRelay.Worker; internal static class Program` (по аналогии с `SampleReceiver`), чтобы подключение `Microsoft.AspNetCore.App` не создавало конфликт глобального типа `Program` с `HookRelay.Api` в `HookRelay.IntegrationTests`.

## Рассмотренные альтернативы

- **Перевести `HookRelay.Worker` на `Microsoft.NET.Sdk.Web`.** Отвергнуто: меняет тип хоста и `WorkerHost.CreateBuilder`, ломает единый интерфейс `HostApplicationBuilder` в существующих тестах запуска и открывает порт по умолчанию.
- **Вынести health-проверку в отдельный CLI-режим или внешний скрипт/файл-маркер.** Отвергнуто: оркестраторам (Docker Compose, Kubernetes) нужен стандартный HTTP-эндпоинт `/health/ready` и `/health/live`, а установка `curl` в `aspnet:10.0` ради `HEALTHCHECK` не нужна при `depends_on` на `postgres: service_healthy`.

## Последствия

- Нет дополнительных NuGet-пакетов; основной DI-контейнер остаётся единым источником `DatabaseOptions`, `DbContext` и `HealthCheckService`.
- Образ `HookRelay.Worker` использует `mcr.microsoft.com/dotnet/aspnet:10.0` вместо `dotnet/runtime:10.0` (разница в размере образа минимальна и равна общему базовому слою `Api` и `SampleReceiver`).
- При `Worker:HealthUrl` = пусто в тестах нет конфликта портов; при остановке воркера `WorkerHealthServer` регистрируется первым, поэтому останавливается последним уже после завершения дренажа `DeliveryDispatcherWorker`.

