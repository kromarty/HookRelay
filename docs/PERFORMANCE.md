# Производительность HookRelay

Отчёт по нагрузочному тестированию (`grafana/k6:2.4.0`), анализу планов запросов PostgreSQL (`EXPLAIN (ANALYZE, BUFFERS)`) и настройке системы на этапе 6 (см. [TZ.md §6](TZ.md#6-нефункциональные-требования), [STAGES.md](STAGES.md)).

---

## 1. Стенд и условия измерений

| Параметр | Значение |
|---|---|
| ОС | Windows 10 Домашняя (`10.0.19045`) |
| CPU | AMD Ryzen 7 5800H (8 физических / 16 логических ядер) |
| RAM | 31.9 GB |
| Контейнеризация | Docker `29.4.1` (Docker Desktop, WSL2 backend) |
| .NET SDK / Runtime | `.NET 10.0.404` (`mcr.microsoft.com/dotnet/aspnet:10.0` в контейнерах) |
| СУБД | PostgreSQL `17.12` (Debian 17.12-1.pgdg13+1, 64-bit) |
| Нагрузочный генератор | `grafana/k6:2.4.0` в сети Docker (`hookrelay-bench_default`) |
| Топология стека | `api` + `worker` (1 или 2 реплики) + `sample-receiver` + `postgres` + `grafana/otel-lgtm` (на одном хосте) |
| Методика замеров «После» | По **3 последовательных прогона** каждой конфигурации на изолированном проекте `-p hookrelay-bench` (чистая БД без устаревшего хвоста); приводится **медиана и разброс (min–max)** по данным PostgreSQL (`events.created_at`, `deliveries.completed_at`, `delivery_attempts.started_at`) и k6 |

---

## 2. Ориентиры из ТЗ (§6) и сводка результатов

В [TZ.md §6](TZ.md#6-нефункциональные-требования) заданы ориентиры для быстрого локального получателя (`SampleReceiver`) и всех компонентов в Docker на ноутбуке разработчика:

| Ориентир ТЗ §6 | До (исходный код) | После (дефолт ТЗ §9 + фиксы, медиана 3×) | После (тюнинг, 1 воркер, медиана 3×) | После (тюнинг, 2 воркера, медиана 3×) | Статус |
|---|---|---|---|---|---|
| Приём `>= 500` событий/с при `p99 < 100 мс` | `485.42 req/s` (k6), `p99 = 314.42 мс`, `0.26%` ошибок (`53300`) | **`500.01 req/s`**, HTTP **`p99 = 53.08 мс`** (`21.43–56.70`), **`0.00%` ошибок** (3/3 прогона прошли) | **`500.07 req/s`**, HTTP **`p99 = 36.34 мс`** (`17.55–351.06`), **`0.00%` ошибок** (2/3 прогона прошли) | — | **Достигнут** даже на настройках по умолчанию; редкие спайки `p99` связаны с WAL checkpoint / `fsync` на WSL2 `ext4.vhdx` |
| Доставка `>= 300` доставок/с на **1 воркере** при `p99` «событие → 1-я попытка» `< 2 с` | `120.61 del/s`, `p50 = 24.03 с`, `p99 = 47.46 с`, `37` ретраев | **`323.40 del/s`** (`322.40–327.20`), `p50 = 280.56 мс`, **`p99 = 611.28 мс`** (`581.95–1760.25`), **`0` дублей** (3/3 прошли) | На `320 RPS`: **`321.77 del/s`**, `p99 = 140.07 мс` (3/3 прошли). На `500 RPS`: **`501.10 del/s`**, **`p99 = 119.78 мс`** (2/3 прошли) | На `320 RPS`: **`322.53 del/s`**, `p99 = 278.63 мс` (3/3). На `500 RPS`: **`501.58 del/s`**, **`p99 = 131.18 мс`** (2/3) | **Достигнут** с запасом (до `501 del/s` на 1 воркере при `p99 = 120 мс`) |
| Масштабирование (`2+` воркера увеличивают пропускную способность, `0` дублей) | Деградация до `17.02 del/s` и `81.58%` ошибок (`53300`), `668` повторов | При HTTP RTT `200 мс` (дефолт ТЗ §9, `maxConcurrency=8`, дренаж): 1 воркер **`151.10 del/s`** → 2 воркера **`277.34 del/s`** (**`1.84×`**, пик `282.35`, **`0` дублей**) | Потоковый `e2e`: `321.77–501.10 del/s`. Дренаж на `150 мс` (`maxConcurrency=16`): **`308.43 del/s`** (`207.65–319.22`). Дренаж на `0 мс` (`15 000` доставок): **`851.43 del/s`** | Потоковый `e2e`: `p50` вдвое ниже (`37.11 vs 74.20 мс`). Дренаж `150 мс`: **`351.17 del/s`** (`312.22–413.03`, **`1.14×`**, нестабильно из-за высокого разброса). Дренаж `0 мс`: **`930.49 del/s`** (**`1.09×`**, пик `941.11`) | 2 воркера быстрее 1 по медиане при `0` дублях и сплите ~50/50 (устойчиво на дефолтных настройках ТЗ при `200 мс`: `1.84×`); на `150 мс` с `64` отправками и на `0 мс` отдельные прогоны на Docker/WSL2 подвержены сильному разбросу, а на `0 мс` 1 tuned-воркер близок к дисковому WAL/`fsync` потолку PostgreSQL |

---

## 3. Сценарии и команды воспроизведения

Сценарии находятся в [`loadtests/`](../loadtests/):
- [`loadtests/ingest.js`](../loadtests/ingest.js) — постоянная подача `POST /v1/events` (`500 RPS`, `30s`) на 1 endpoint, проверка статуса `202`, пороги `http_req_failed < 1%`, `http_req_duration p99 < 100 мс`, `iterations >= 95%` целевого RPS, `dropped_iterations < 5%`.
- [`loadtests/e2e.js`](../loadtests/e2e.js) — сквозной сценарий: нагрузка `ingest_load` на `8` шард-endpoint'ов (`e2e.shard.0..7`, `maxConcurrency = 8`) и отдельный `latency_probe` (`2 RPS`) для замера `hookrelay_first_attempt_latency_ms`; дополнительно `run.ps1` проверяет пороги на `iterations`, `dropped_iterations` и фактическую скорость доставки `sustained_deliveries_per_sec` по всей выборке в PostgreSQL (с таблицей 5-секундных интервалов по `events.created_at` и `deliveries.completed_at`).
- [`loadtests/drain.js`](../loadtests/drain.js) — накопление заданного числа `pending`-доставок (`TOTAL_EVENTS`, по умолчанию `4000`, `drain.shard.0..7`) при остановленных воркерах для последующего замера чистого дренажа.
- [`loadtests/run.ps1`](../loadtests/run.ps1) — запуск сценариев `ingest`, `e2e`, `drain` или `all` (локальным `k6` или через `grafana/k6:2.4.0` в Docker), ожидание дренажа очереди и вывод SQL-сводки (включая при таймауте дренажа).

### Базовый профиль (настройки по умолчанию из `TZ.md` §9)

```powershell
# 1. Поднять полный стек (1 воркер, изолированный проект hookrelay-bench)
docker compose -p hookrelay-bench -f docker-compose.yml --profile full up -d --build --scale worker=1

# 2. Запустить приём событий (500 RPS, 30 с)
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario ingest -IngestRps 500 -Duration 30s

# 3. Запустить сквозную нагрузку (320 RPS, 30 с, 1 воркер)
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 320 -Duration 30s
```

### Тюнингованный профиль и масштабирование до 2 воркеров

```powershell
# 1 воркер (tuned: max_connections=200, Pool=80/40, ClaimBatchSize=100, SenderConcurrency=64, Poll=100ms, Log=Warning)
docker compose -p hookrelay-bench -f docker-compose.yml -f loadtests\docker-compose.tuned.yml --profile full up -d --scale worker=1
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario ingest -IngestRps 500 -Duration 30s
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 320 -Duration 30s
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 500 -MinDeliveryRps 0 -Duration 30s

# 2 воркера (добавляется docker-compose.scale.yml, снимающий привязку хост-порта 8081)
docker compose -p hookrelay-bench -f docker-compose.yml -f loadtests\docker-compose.scale.yml -f loadtests\docker-compose.tuned.yml --profile full up -d --scale worker=2
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 320 -Duration 30s
.\loadtests\run.ps1 -ComposeProject hookrelay-bench -Scenario e2e -E2eRps 500 -MinDeliveryRps 0 -Duration 30s
```

### Воспроизведение дренажа очереди (1 vs 2 воркера)

Задержка ответа `SampleReceiver` задаётся переменной окружения `SAMPLE_RECEIVER_FIXED_DELAY_MS` (`SampleReceiver__FixedDelayMilliseconds` в [docker-compose.yml](../docker-compose.yml)):

```powershell
# 1. Серия с реалистичным HTTP RTT 200 мс на настройках ТЗ §9 (maxConcurrency = 8, 4 000 доставок)
$env:SAMPLE_RECEIVER_FIXED_DELAY_MS = "200"
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -DrainEvents 4000 -EndpointMaxConcurrency 8 -DrainWorkers 1
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -DrainEvents 4000 -EndpointMaxConcurrency 8 -DrainWorkers 2

# 2. Серия с HTTP RTT 150 мс на tuned-профиле (SenderConcurrency = 64, maxConcurrency = 16, 4 000 доставок)
$env:SAMPLE_RECEIVER_FIXED_DELAY_MS = "150"
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -UseTuned -DrainEvents 4000 -EndpointMaxConcurrency 16 -DrainWorkers 1
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -UseTuned -DrainEvents 4000 -EndpointMaxConcurrency 16 -DrainWorkers 2

# 3. Серия с локальным 0 мс получателем на tuned-профиле (15 000 доставок)
$env:SAMPLE_RECEIVER_FIXED_DELAY_MS = "0"
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -UseTuned -DrainEvents 15000 -EndpointMaxConcurrency 8 -DrainWorkers 1
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -UseTuned -DrainEvents 15000 -EndpointMaxConcurrency 8 -DrainWorkers 2

# Сбросить задержку и проверить распределение попыток между репликами воркера в Prometheus
# (deliveries.locked_by в PostgreSQL очищается после завершения доставки)
Remove-Item Env:SAMPLE_RECEIVER_FIXED_DELAY_MS -ErrorAction SilentlyContinue
docker compose -p hookrelay-drain exec -T lgtm curl -s "http://localhost:9090/api/v1/query?query=hookrelay_deliveries_attempts_total"
```

---

## 4. Результаты «До» (исходная реализация до оптимизаций)

Исходные настройки: `ClaimBatchSize = 50`, `SenderConcurrency = 32`, `ClaimPollIntervalMilliseconds = 500`, без ограничения `Maximum Pool Size` в строке подключения (дефолт Npgsql `100` на процесс) при `max_connections = 100` в PostgreSQL, а также взаимно конфликтующие блокировки `FOR SHARE` (`EventService`) и `FOR UPDATE` (`DeliveryResultWriter`) на строках `endpoints`.

| Сценарий | Конфигурация | Приём (k6 / SQL) | Ошибки HTTP | Доставка (`del/s`) | `first_attempt` (p50 / p95 / p99) | Повторные попытки (`attempt > 1`) | Примечание |
|---|---|---|---|---|---|---|---|
| `ingest` (`500 RPS`, 30s) | 1 воркер | `485.42 req/s` (`14 886` req) | `0.26%` (`39`, `53300`) | ~`16/s` | — | — | **Прерванный прогон:** скрипт упал по таймауту дренажа (`120 с`); из `14 845` доставок до остановки было доставлено `3 068`, оставшиеся `11 777` переведены вручную в `failed` (`loadtest_aborted`), а endpoint временно переведён в `disabled`, чтобы не мешать следующему замеру |
| `e2e` (`320 RPS`, 30s) | 1 воркер | `215.18 req/s` k6 (`321/s` в БД в пике) | `0.00%` | `120.61/s` | `24.03 с` / `45.52 с` / `47.46 с` | `37` | `37` записей в `DeliveryResultWriter` упали с `53300` и были перезахвачены после истечения 60с lease |
| `e2e` (`320 RPS`, 30s) | 2 воркера | `158.81 req/s` k6 (`51/s` в БД) | **`81.58%`** (`6 781`) | `17.02/s` | `3.62 с` / `48.49 с` / `49.55 с` | `668` | API + 2 воркера мгновенно исчерпали `max_connections = 100` (`53300: sorry, too many clients already`) |

В промежуточном замере после исправления пулов и `DeliveryDispatcher`, но **до** исправления блокировок (M1), проявилась жёсткая деградация доставки во время приёма: при `ingest 500/s` (1 endpoint) скорость доставки в первые 30 секунд составляла всего `15–27 del/s`, и лишь после завершения приёма поднималась до `384–405 del/s` (общая средняя по прогону — `242 del/s` за `~62 с`, из которых `~33 с` занял дренаж после окончания приёма). На `e2e 320 RPS` 1 воркер стартовал с `315 / 293 / 280 del/s`, но затем проседал до `67–139 del/s`.

---

## 5. Анализ узких мест и планы `EXPLAIN (ANALYZE, BUFFERS)`

### 5.1. Планы запросов PostgreSQL 17.12

#### Штатный объём (`26 057` events, `26 057` deliveries, `14 320` delivery_attempts, `26` endpoints)

После выполнения `ANALYZE` сняты планы `EXPLAIN (ANALYZE, BUFFERS)` (запросы модификации выполнялись внутри `BEGIN; ... ROLLBACK;`):

| Запрос | Используемые индексы / узлы плана | Буферы | Время выполнения | Вывод |
|---|---|---|---|---|
| `DeliveryClaimer.ClaimSql` | `Index Scan using ix_deliveries_endpoint_due` (`d0` и `d1`), `LockRows (SKIP LOCKED)`, `pk_deliveries` | `shared hit=238 dirtied=7` | **`0.757 мс`** | Оптимальный план без внешней блокирующей сортировки |
| `DeliveryClaimer.ProbeClaimSql` | `Index Scan using ix_deliveries_endpoint_due` (`d_chk` и `d1`), `pk_deliveries` | `shared hit=44` | **`0.479 мс`** | На множестве `circuit_open` задействует `ix_endpoints_circuit_open` |
| `DeliveryClaimer.FailExpiredMaxAttemptSql` | `Index Scan using ix_deliveries_inflight_lease` | `shared hit=1` | **`0.032 мс`** | Мгновенный частичный индекс |
| `ApiKeyService.AuthenticateAsync` | Поиск по `key_hash` (`api_keys`) | `shared hit=2` | **`0.019 мс`** | Быстрый поиск по уникальному хэшу |
| `EventService.IngestEventAsync` (`FOR KEY SHARE`) | `LockRows` → `Sort` → фильтр по `tenant_id`, `deleted_at IS NULL` | `shared hit=13` | **`0.049 мс`** | Не блокирует `DeliveryResultWriter` (`FOR NO KEY UPDATE`) |
| `DeliveryQueryService.ListDeliveriesAsync` | `Index Scan using ix_deliveries_tenant_created` (`LIMIT 51`) | `shared hit=54` | **`0.093 мс`** | Обратный индексный проход без сортировки |
| `RetentionCleanupService.DeleteDeliveriesBatchSql` (`LIMIT 1000`) | `Index Scan using ix_deliveries_retention`, `Hash Join` | `shared hit=4728 dirtied=13` | **`15.133 мс`** | Частичный индекс изолирует активную очередь |
| `RetentionCleanupService.DeleteEventsBatchSql` (`LIMIT 1000`) | `Hash Anti Join` (`Seq Scan events` + `Seq Scan deliveries`) при cutoff, покрывающем 100% таблицы | `shared hit=1274` | `17.929 мс` | При штатном `now() - 30d` старых строк нет |

#### Масштаб `1 000` активных endpoint'ов (`ClaimSql` `EXPLAIN (ANALYZE, BUFFERS)`)

Проверено внутри `BEGIN; ...; ROLLBACK;` на БД с историей ~200 тыс. завершённых доставок и вставкой `1 000` синтетических активных endpoint'ов (`1 127` активных всего):

| Сценарий `1 000+` активных endpoint'ов | План для `deliveries d0` | Буферы | Время выполнения | Вывод |
|---|---|---|---|---|
| **Пустая очередь** (0 готовых доставок) | `Index Scan using ix_deliveries_endpoint_due` (`loops=1127`) | `shared hit=2445` | **`1.846 мс`** | Холостой опрос на 1 000+ endpoint'ов дёшев и не сканирует кучу |
| **1 000 готовых `pending` доставок** (после интенсивных прогонов до vacuum) | `BitmapOr` (`ix_deliveries_endpoint_due` + `ix_deliveries_inflight_lease` по `19 531` непочищенным dead/stale ссылкам × `1 127` → `Heap Blocks: exact=1353356`) | `shared hit=1440892` | **`1354.567 мс`** | Накопление неочищенных записей в `ix_deliveries_inflight_lease` между циклами `autovacuum` может переключать планировщик на `BitmapOr` |
| **1 000 готовых `pending` доставок** (после `autovacuum`, `138 000` доставок в БД): `OR` vs `UNION ALL` в `d0` | Оригинал (`OR`): `Index Scan using ix_deliveries_endpoint_due`<br>Вариант с `UNION ALL` в `d0`: `Merge Append` из двух `Index Scan using ix_deliveries_endpoint_due` | `shared hit=5002` (`OR`) vs `shared hit=8308` (`UNION ALL`) | **`4.864 мс`** (`OR`) vs **`11.034 мс`** (`UNION ALL`) | При живом `autovacuum` текущий `OR` остаётся быстрее в 2× (один проход по индексу вместо двух), а `UNION ALL` структурно исключает риск `BitmapOr` при раздутом `ix_deliveries_inflight_lease` |

### 5.2. Найденные узкие места

1. **Конфликт блокировок строк `endpoints` между приёмом и записью результатов (главная причина просадки под нагрузкой).**
   `EventService.IngestEventAsync` брал `FOR SHARE` на все активные endpoint'ы tenant'а, а `DeliveryResultWriter.WriteResultAsync` — `FOR UPDATE` на тот же endpoint. В PostgreSQL `FOR SHARE` и `FOR UPDATE` **несовместимы**: пока поток приёма 500/с держал `FOR SHARE`, воркеры простаивали в ожидании блокировки (`15–27 del/s`), а приём уходил в очередь пула (`p99 = 314–526 мс`).
2. **Исчерпание подключений PostgreSQL (`53300: sorry, too many clients already`).**
   Дефолтный `Max Pool Size = 100` у Npgsql на каждый процесс превышал `max_connections = 100` PostgreSQL при одновременной работе `Api` и 1–2 `Worker`.
3. **Искусственный простой `DeliveryDispatcher` на неполных пачках (`500 мс`).**
   Безусловный `Task.Delay(pollInterval)` при `totalClaimed < requestedCount` ограничивал throughput 1 endpoint'а с `maxConcurrency = 8` величиной `8 / 0.5 с = 16 del/s`.
4. **Количество обращений к БД и `fsync` на диске WSL2.**
   Claim и гидратация (`Events` + `Endpoints` + Data Protection `Unprotect`) выполняются **один раз на пачку** (`DeliveryClaimer`), а запись результата (`DeliveryResultWriter`) — **отдельной транзакцией на каждую доставку** (`BEGIN` + `SELECT ... FOR NO KEY UPDATE` + `UPDATE deliveries` + `INSERT delivery_attempts` + `COMMIT`). Через виртуальный диск `ext4.vhdx` поверх NTFS периодический сброс WAL/checkpoint (`sync = 6.367 s, longest = 5.502 s` в логах PostgreSQL) вызывает редкие спайки `p99` (`351 мс` на 1 из 3 прогонов `ingest`, `13.3 с` на 1 из 3 прогонов `e2e 500 RPS`).

---

## 6. Выполненные оптимизации и результаты «После»

### Применённые изменения

1. **Совместимая матрица блокировок в PostgreSQL (устранение конфликта приём ↔ доставка и приём ↔ probe):**
   - [`EventService.IngestEventAsync`](../src/HookRelay.Infrastructure/Services/EventService.cs), [`EndpointService.SendTestEventAsync`](../src/HookRelay.Infrastructure/Services/EndpointService.cs) и [`DeliveryReplayService`](../src/HookRelay.Infrastructure/Services/DeliveryReplayService.cs) берут `FOR KEY SHARE` на `endpoints`.
   - [`DeliveryResultWriter.WriteResultAsync`](../src/HookRelay.Infrastructure/Deliveries/DeliveryResultWriter.cs) и [`DeliveryClaimer.ProbeClaimSql`](../src/HookRelay.Infrastructure/Deliveries/DeliveryClaimer.cs) берут `FOR NO KEY UPDATE` на `endpoints` (не конфликтует с `FOR KEY SHARE` при параллельном приёме, но строго сериализуется с другими писателями/воркерами и с `PATCH`/`DELETE`). Ранее использовавшийся в `ProbeClaimSql` `FOR UPDATE OF e SKIP LOCKED` конфликтовал с `FOR KEY SHARE` приёма и молча пропускал endpoint под нагрузкой.
   - В [`EndpointService.UpdateEndpointAsync` и `DeleteEndpointAsync`](../src/HookRelay.Infrastructure/Services/EndpointService.cs) добавлена явная блокировка `FOR UPDATE` в начале транзакции (обычный `UPDATE` не блокируется `FOR KEY SHARE`, поэтому явный `FOR UPDATE` сохраняет защиту от гонок fan-out и `PATCH`/`DELETE` в обоих порядках).
   - Покрыто интеграционными тестами `IngestEvent_ConcurrentWithPatchDisableEndpoint_SerializesOnEndpointLock`, `DeliveryResultWriter_ConcurrentWithIngestEvent_DoesNotBlockOnEndpointLock`, `ProbeClaim_ConcurrentWithIngestEvent_ClaimsProbeWithoutSkipping`, `DeleteEndpoint_ConcurrentWithIngestEvent_IngestWaitsAndCreatesZeroDeliveries` и `PatchDisableEndpoint_ConcurrentWithIngestEvent_IngestWaitsAndCreatesZeroDeliveries` в [`EventEndpointsTests.cs`](../tests/HookRelay.IntegrationTests/EventEndpointsTests.cs).
2. **Точечное пробуждение `DeliveryDispatcher` при насыщении `maxConcurrency` ([`DeliveryDispatcher.cs`](../src/HookRelay.Worker/DeliveryDispatcher.cs), [`EndpointConcurrencyLimiter.cs`](../src/HookRelay.Worker/EndpointConcurrencyLimiter.cs)):**
   - Сигнал `workCompletedSignal` пробуждает claimer только тогда, когда хотя бы один endpoint достигал своего потолка `maxConcurrency` (если пачка неполная, а насыщенных endpoint'ов нет — холостых запросов к БД при пустой очереди нет).
   - Покрыто детерминированными тестами на `FakeTimeProvider` (`Dispatcher_SingleEndpointLimitedConcurrency_ClaimsNextBatchWithoutWaitingFullPollInterval` и `Dispatcher_NonSaturatedPartialBatch_DoesNotTriggerIdleClaimQueries` в [`DeliveryDispatcherTests.cs`](../tests/HookRelay.IntegrationTests/DeliveryDispatcherTests.cs)). Значения по умолчанию из `TZ.md` §9 не менялись.
3. **Ограничение пулов соединений Npgsql:**
   - В [`docker-compose.yml`](../docker-compose.yml) и `appsettings.Development.json` (`Api` и `Worker`) выставлены `Maximum Pool Size=40` (`Api`) и `Maximum Pool Size=25` (`Worker`), что исключает `53300`.
4. **Тюнингованный профиль ([`loadtests/docker-compose.tuned.yml`](../loadtests/docker-compose.tuned.yml)):**
   - `postgres`: `max_connections=200`; `api`: `Maximum Pool Size=80`, `Serilog=Warning`; `worker`: `Maximum Pool Size=40`, `ClaimBatchSize=100`, `SenderConcurrency=64`, `ClaimPollIntervalMilliseconds=100`, `Serilog=Warning`; `sample-receiver`: `LogLevel=Warning`.

### Итоговые результаты «После» (серии по 3 прогона)

| Конфигурация | Прогоны (`exit=0`) | Приём по `events.created_at` (медиана / разброс) | HTTP `p99` (для `ingest`) | Доставка `del/s` (медиана / разброс) | `first_attempt p50` (медиана) | `first_attempt p99` (медиана / разброс) | Дубли (`attempt > 1`) |
|---|---|---|---|---|---|---|---|
| `ingest` 500 RPS, дефолт ТЗ, 1 воркер | **3/3** | **`500.01/s`** (`499.78–500.06`) | **`53.08 мс`** (`21.43–56.70`) | **`207.80/s`** (`123.42–316.38`; за первые 30 с приёма: от `55.8` до `286.4/s`) | **`34.47 с`** (`11.85–38.51 с`) | **`42.51 с`** (`17.42–91.54 с`) | **`0`** |
| `e2e` 320 RPS, дефолт ТЗ, 1 воркер | **3/3** | **`322.06/s`** (`319.89–322.08`) | — | **`323.40/s`** (`322.40–327.20`) | **`280.56 мс`** (`209.27–449.92`) | **`611.28 мс`** (`581.95–1760.25`) | **`0`** |
| `ingest` 500 RPS, тюнинг, 1 воркер | 2/3 | **`500.07/s`** (`494.79–500.08`) | **`36.34 мс`** (`17.55–351.06`) | **`210.27/s`** (`195.71–310.08`; за первые 30 с приёма: от `29.4` до `282.0/s`) | **`36.93 с`** (`12.60–41.94 с`) | **`41.37 с`** (`18.28–46.35 с`) | **`0`** |
| `e2e` 320 RPS, тюнинг, 1 воркер | **3/3** | **`322.08/s`** (`321.96–322.09`) | — | **`321.77/s`** (`315.11–322.12`) | **`74.20 мс`** (`59.95–81.86`) | **`140.07 мс`** (`113.98–421.65`) | **`0`** |
| `e2e` 500 RPS, тюнинг, 1 воркер | 2/3 | **`502.07/s`** (`479.86–502.10`) | — | **`501.10/s`** (`479.48–501.92`) | **`46.04 мс`** (`45.76–47.55`) | **`119.78 мс`** (`119.22–156.21`) | **`0`** |
| `e2e` 320 RPS, тюнинг, 2 воркера | **3/3** | **`322.09/s`** (`321.21–322.09`) | — | **`322.53/s`** (`321.64–323.42`) | **`37.11 мс`** (`34.54–55.03`) | **`278.63 мс`** (`90.21–528.03`) | **`0`** |
| `e2e` 500 RPS, тюнинг, 2 воркера | 2/3 | **`502.02/s`** (`493.43–502.06`) | — | **`501.58/s`** (`340.33–502.39`) | **`48.90 мс`** (`39.68–105.21`) | **`131.18 мс`** (`117.32–13304.56`) | **`0`** |

### Эффект M1 (`FOR SHARE` vs `FOR UPDATE` → `FOR KEY SHARE` / `FOR NO KEY UPDATE`) и потолок одного горячего endpoint'а

Все 6 контрольных прогонов `ingest 500 RPS` (`1` endpoint, `30 с`, `1` воркер) из серии «После» (данные `events` / `deliveries` / `delivery_attempts` в PostgreSQL):

| Прогон | Доставка/с за первые 30 с приёма (по 5 с) | Средняя за прогон, `del/s` (от 1-й доставки / от старта приёма) | `first_attempt p50` | `first_attempt p99` |
|---|---|---|---|---|
| Дефолт № 1 | `141.6 · 137.0 · 173.8 · 243.0 · 219.4 · 144.6` | `123.42` (`123.29`) | `34.47 с` | `91.54 с` |
| Дефолт № 2 | `134.4 · 131.6 · 142.6 · 142.6 · 140.2 · 55.8` | `207.80` (`206.63`) | `38.51 с` | `42.51 с` |
| Дефолт № 3 | `276.6 · 286.4 · 266.4 · 278.8 · 283.8 · 281.4` | `316.38` (`315.71`) | `11.85 с` | `17.42 с` |
| Тюнинг № 1 | `29.4 · 39.6 · 39.6 · 33.8 · 36.0 · 41.6` | `195.71` (`194.11`) | `41.94 с` | `46.35 с` |
| Тюнинг № 2 | `256.0 · 282.0 · 275.2 · 270.0 · 270.0 · 271.8` | `310.08` (`309.92`) | `12.60 с` | `18.28 с` |
| Тюнинг № 3 | `136.8 · 152.4 · 135.0 · 143.0 · 89.6 · 59.8` | `210.27` (`210.00`) | `36.93 с` | `41.37 с` |

Выводы по одному горячему endpoint'у:
- Устранение конфликта `FOR SHARE ↔ FOR UPDATE` полностью разблокировало **приём**: `p99` API снизился в **6–10×** (`314–456 мс → 21–57 мс` по k6 без единой ошибки `53300`).
- Скорость доставки на одном горячем endpoint'е во время приёма `500/s` (первые 30 с) выросла с `15–27 del/s` (до M1) до **`29–286 del/s`** (медиана по 5-секундным окнам — `139–143 del/s`), а средняя скорость за весь прогон вместе с последующим дренажом составила **`123–316 del/s`** (медиана `207.8–210.3 del/s` от первой доставки и `206.6–210.0 del/s` от старта приёма).
- Тем не менее **один** горячий endpoint под потоком `500/с` по-прежнему отстаёт от приёма (`first_attempt p99 = 17.4–91.5 с`): `DeliveryResultWriter` удерживает `FOR NO KEY UPDATE` на единственной строке `endpoints`, поэтому параллельные транзакции записи результатов этого endpoint'а выполняются строго последовательно, и каждая ждёт собственного `fsync` на `ext4.vhdx` (просадка до `29–42 del/s` в Тюнинг № 1 возникла предположительно из-за совпадения с WAL checkpoint / сбросом диска WSL2; лог checkpoint конкретно для этого прогона не приложен). При распределении того же потока по `8` endpoint'ам (`e2e`) сериализации по одной строке нет — доставка уверенно держит `322–501 del/s` при `p99 = 120–611 мс`.

### Запись успеха без блокировки endpoint'а ([ADR-0006](adr/0006-lock-free-success-write.md))

Успешная попытка на здоровом endpoint'е записывается одним запросом без `FOR NO KEY UPDATE` на `endpoints`. Сравнение старого и нового образов воркера — по очереди на одном стенде `hookrelay-drain`: дренаж готовой очереди, 1 воркер, tuned-профиль, получатель `0 мс`, `synchronous_commit = on`, перед каждым прогоном `VACUUM ANALYZE deliveries` и `CHECKPOINT`. Новый воркер измерен в двух сериях по 3 прогона. Значения — медиана (разброс), `del/s`:

| Сценарий | Доставок | Старый (3 прогона) | Новый (6 прогонов) | Ускорение |
|---|---|---|---|---|
| 1 endpoint, `maxConcurrency = 8` | 5 000 | `307.5` (`306.7–310.3`) | **`432.1`** (`334.7–448.7`) | `1.4×` |
| 1 endpoint, `maxConcurrency = 32` | 5 000 | `301.1` (`287.9–301.1`) | **`1186.9`** (`1078.7–1269.2`) | `3.9×` |
| 8 endpoint'ов, `maxConcurrency = 8` | 15 000 | `1053.8` (`971.7–1070.9`) | **`1359.3`** (`1335.5–1494.3`) | `1.3×` |

- Во всех 27 прогонах все доставки успешны, повторных попыток `0`.
- В выборках `pg_stat_activity` у старого воркера преобладали ожидания `Lock:tuple` и `Lock:transactionid`. У нового их нет среди частых ожиданий; на 8 endpoint'ах главным стал `LWLock:WALWrite` (запись WAL).
- При `maxConcurrency = 8` один endpoint, вероятно, ограничен 8 слотами: слот занят до записи результата в БД. Старому воркеру увеличение `maxConcurrency` до 32 ничего не давало.
- До этого изменения `synchronous_commit = off` давал `+9%` на 8 endpoint'ах, `+10%` на 32 и `+41%` на одном (медианы 3 прогонов). Значит, на нескольких endpoint'ах ожидание `fsync` не было главным пределом, вопреки предположению в разделе о дренаже ниже.
- Постоянный поток через API с новым воркером — в следующем подразделе. `ingest` с новым воркером не измерен. Остальные таблицы отчёта получены до этого изменения.

Воспроизведение сценария с одним endpoint'ом (порты основного стека должны быть свободны):

```powershell
.\loadtests\run.ps1 -ComposeProject hookrelay-drain -Scenario drain -UseTuned -DrainEvents 5000 -EndpointCount 1 -EndpointMaxConcurrency 32 -DrainWorkers 1
```

### Постоянный поток до 1000 событий/с через API (новый воркер)

Сценарий `e2e`, `60 с` на прогон, tuned-профиль, получатель `0 мс`, `synchronous_commit = on`, стенд `hookrelay-drain` с накопленной базой (к концу первой серии `1.37 млн` доставок), k6 `PRE_ALLOCATED_VUS=200`, `MAX_VUS=600`, перед серией прогрев `30 с`. Доставка — средняя от первой попытки до последнего завершения, вместе с разбором хвоста. Значения — медиана (разброс):

| Сценарий | Прогоны (`exit=0`) | Доставка, `del/s` | `first_attempt p99` | HTTP `p99` |
|---|---|---|---|---|
| 500 RPS, 8 endpoint'ов | 3/3 | `501.9` (`501.3–502.4`) | `116 мс` (`116–1274`) | `20 мс` (`19–295`) |
| 750 RPS, 8 endpoint'ов | 3/3 | `751.1` (`749.8–751.6`) | `127 мс` (`122–149`) | `40 мс` (`34–85`) |
| **1000 RPS, 8 endpoint'ов** | **4/6** | `1001.7` (`707.0–1002.3`) | `205 мс` (`131 мс – 21.2 с`) | `128 мс` (`52–1190`) |
| 1000 RPS, 1 endpoint, `maxConcurrency = 32` | 3/6 | `906.7` (`559.4–1003.0`) | `6.8 с` (`142 мс – 45.8 с`) | `259 мс` (`48–1880`) |
| 1000 RPS, 8 endpoint'ов, 2 воркера | 2/3 | `964.8` (`801.9–1001.7`) | `1.6 с` (`0.2–9.6 с`) | `1.3 с` (`0.17–2.63`) |

- Во всех 21 прогонах ошибок HTTP `0`, все доставки успешны, повторных попыток `0`.
- **`750/с` держится стабильно, `1000/с` — предел этого стенда без запаса:** в удачных прогонах очередь не растёт, в неудачных накапливалось до `26 тыс.` доставок.
- **Просадки совпадают с медленным `fsync` WAL.** Во второй серии (6 прогонов по `1000 RPS`, `track_wal_io_timing = on`) среднее время одного `fsync` (`Δwal_sync_time / Δwal_sync` из `pg_stat_wal`) в прошедших прогонах было `1.2–1.5 мс`, в непрошедших — `2.3–3.4 мс`. Даже в удачных прогонах `fsync` суммарно занимал `46–48 с` на минуту нагрузки. Главное ожидание БД при просадке — `LWLock:WALWrite`: у записи результатов воркером и у `COMMIT`.
- Объём базы просадки не объясняет: после неудачных прогонов на той же, ещё выросшей базе были удачные. Частота CPU во второй серии не падала.
- **Не установлено:** почему сам диск (WSL2 `ext4.vhdx`) временами замедляется. В первой серии `fsync` не измерялся; там при просадке PostgreSQL занимал до `13` ядер, во второй серии это не повторилось.
- 2 воркера предел не подняли: они пишут в тот же WAL.

### Масштабирование: дренаж накопленной очереди на 1 и 2 воркерах

Поскольку в потоковом `e2e` скорость ограничивается приёмом одного экземпляра `API` (`~500/s`), масштабирование воркеров проверено отдельно на **дренаже предварительно накопленной очереди** (`--scale worker=0` на этапе приёма, `8` активных endpoint'ов, замер после M1 на изолированном проекте `-p hookrelay-drain`, 3 серии по 3 прогона — всего 18 прогонов):

| Условия дренажа | 1 воркер (3 прогона / медиана) | 2 воркера (3 прогона / медиана) | Ускорение (`2w / 1w`) | Дубли / сплит (Prometheus) |
|---|---|---|---|---|
| **HTTP-задержка получателя `200 мс`**, дефолт ТЗ §9 (`ClaimBatchSize=50`, `SenderConcurrency=32`), `4 000` доставок (`maxConcurrency=8`, пик параллельных HTTP-отправок: 32 → 64) | `151.10`, `152.17`, `150.48` → **`151.10 del/s`** (`26.3–26.6 с`) | `241.39`, `282.35`, `277.34` → **`277.34 del/s`** (пик `282.35`, `14.2–16.6 с`) | **`1.84×`** по медиане (**`1.87×`** на пике) | **`0`** дублей, сплит `~2000 / 2000` (`1989/2011`, `1972/2028`, `1998/2002`) |
| **HTTP-задержка получателя `150 мс`**, тюнинг (`ClaimBatchSize=100`, `SenderConcurrency=64`), `4 000` доставок (`maxConcurrency=16`, пик параллельных HTTP-отправок: 64 → 96–110) | `207.65`, `319.22`, `308.43` → **`308.43 del/s`** (`12.5–19.3 с`) | `351.17`, `413.03`, `312.22` → **`351.17 del/s`** (пик `413.03`, `9.7–12.8 с`) | **`1.14×`** по медиане *(результат нестабилен, см. ниже)* | **`0`** дублей, сплит `~2000 / 2000` (`1980/2020`, `1983/2017`, `2049/1951`) |
| **Локальный `SampleReceiver` (`0 мс`)**, тюнинг (`ClaimBatchSize=100`, `SenderConcurrency=64`), `15 000` доставок (`maxConcurrency=8`) | `668.82`, `851.43`, `883.99` → **`851.43 del/s`** (`17.0–22.4 с`) | `377.99` (спад в 1-м прогоне), `930.49`, `941.11` → **`930.49 del/s`** (пик `941.11`, `15.9–16.1 с`) | **`1.09×`** по медиане | **`0`** дублей, сплит `~7520 / 7480` |

- При **`200 мс`** HTTP RTT и настройках по умолчанию (`SenderConcurrency = 32`) пропускная способность одного воркера ограничена 32 одновременными HTTP-отправками (`~151 del/s`), а добавление 2-го воркера устойчиво увеличивает скорость дренажа в **`1.84×`** (до **`277.34 del/s`**).
- При **`150 мс`** HTTP RTT и увеличенной конкурентности (`SenderConcurrency = 64`, `maxConcurrency = 16`) медиана 3 коротких прогонов дала **`1.14×`** (`308.43 → 351.17 del/s`), но разброс между прогонами на 2 воркерах (`312.22–413.03`, а в повторных контрольных прогонах при ревью — `239–662 del/s` против `327–384 del/s` на 1 воркере, медиана `1.66×`) превышает сам прирост; таким образом, конкретная величина `1.14×` на данном стенде Docker/WSL2 **нестабильна** и не является жёстким пределом системы (влияние старта 2-го контейнера в ~10–13-секундном окне и конкуренции при записи результатов — предположение).
- При быстрых локальных ответах (**`0 мс`**) уже 1 воркер почти насыщает запись транзакций в один экземпляр PostgreSQL на диске WSL2 (`851.43 → 930.49 del/s`, прирост **`1.09×`**, предел `~941 del/s`).
- Во всех **9 прогонах с двумя воркерами** распределение доставок между воркерами составило `~50/50` (по счётчикам `hookrelay_deliveries_attempts_total` в Prometheus, т.к. поле `deliveries.locked_by` в PostgreSQL очищается после завершения) с **`0`** повторных попыток.

---

## 7. Графики Grafana

Снимок дашборда `HookRelay Overview` за 30 минут нагрузочных прогонов и короткого сценария хаоса (`Queue Depth = 12`, `circuit_open = 1`, `Delivery Attempts by Outcome`, `Errors by Type (5xx)`, `Events Ingested Rate`, `Delivery Lag` и `Attempt Duration`):

![HookRelay Overview — Grafana](images/grafana-overview.png)
