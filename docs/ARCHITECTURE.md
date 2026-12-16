# Архитектура HookRelay

Документ описывает *как* устроена система. Требования — в [TZ.md](TZ.md), контракты HTTP — в [API.md](API.md), обоснования решений — в [adr/](adr/).

## 1. Общая схема

```mermaid
flowchart LR
    P[Producer] -->|POST /v1/events| API[HookRelay.Api]
    T[Tenant admin] -->|/v1/endpoints, /v1/deliveries| API
    API -->|1 транзакция: event + deliveries| DB[(PostgreSQL)]
    W1[Worker 1] -->|claim: SKIP LOCKED| DB
    W2[Worker 2] -->|claim: SKIP LOCKED| DB
    W1 -->|подписанный POST| R[Endpoints получателей]
    W2 -->|подписанный POST| R
    API -. OTLP .-> O[Grafana LGTM]
    W1 -. OTLP .-> O
    W2 -. OTLP .-> O
```

Ключевая идея: **PostgreSQL одновременно хранилище и очередь** (см. [ADR-0001](adr/0001-postgres-as-queue.md)). Отдельного брокера нет, поэтому приём события и постановка доставок атомарны (outbox без «двойной записи»).

## 2. Структура решения

```
HookRelay.slnx
src/
  HookRelay.Verification/    подпись и проверка вебхуков (без зависимостей, кандидат в NuGet)
  HookRelay.Core/            доменные сущности и чистая логика (backoff, сопоставление типов событий,
                             правила валидации URL), абстракции, Options
  HookRelay.Infrastructure/  EF Core (DbContext, конфигурации, миграции), claim-запрос, сервисы приложения,
                             Data Protection, HTTP-отправитель, SSRF-защита
  HookRelay.Api/             Minimal API: admin, /v1/*, health, OpenAPI
  HookRelay.Worker/          Worker Service: диспетчер доставок, очистка (retention), probe для circuit breaker
tools/
  HookRelay.SampleReceiver/  демонстрационный получатель с проверкой подписи и режимом «хаоса»
tests/
  HookRelay.UnitTests/
  HookRelay.IntegrationTests/  Testcontainers (PostgreSQL) + WebApplicationFactory
loadtests/                   сценарии k6
deploy/                      Grafana provisioning, Dockerfile'ы (этап 5)
```

**Правила зависимостей** (нарушать нельзя):

- `Verification` ← `Core` ← `Infrastructure` ← `Api`, `Worker`.
- `Core` не ссылается на EF Core, ASP.NET Core и HTTP-стек.
- `Api` и `Worker` не ссылаются друг на друга. Общая логика живёт в `Infrastructure`.
- `SampleReceiver` ссылается только на `Verification`.
- Слоёв «ради слоёв» нет: никаких репозиториев поверх `DbContext` без причины (см. [ADR-0003](adr/0003-solution-structure.md)).

## 3. Модель данных

Имена таблиц и колонок — `snake_case`. Идентификаторы — UUIDv7 (упорядочены по времени, поэтому сортировка по `id` = сортировка по времени создания). Время — `timestamptz`, всегда UTC.

**tenants**: `id`, `name`, `created_at`.

**api_keys**: `id`, `tenant_id`, `name`, `key_prefix` (первые 16 символов для отображения, например `hr_live_AbCdEfGh`), `key_hash` (SHA-256, уникальный индекс), `created_at`, `last_used_at`, `revoked_at`.

**endpoints**: `id`, `tenant_id`, `url`, `description`, `event_types text[]`, `secret_protected` (зашифровано Data Protection), `previous_secret_protected`, `previous_secret_expires_at`, `status` (`active` | `circuit_open` | `disabled`), `max_concurrency`, `consecutive_failures`, `circuit_open_until`, `circuit_trips`, `probe_locked_until`, `disabled_reason`, `created_at`, `updated_at`, `deleted_at` (nullable, мягкое удаление для сохранения ссылочной целостности `deliveries`).

**events**: `id`, `tenant_id`, `event_type`, `payload jsonb`, `idempotency_key` (nullable), `traceparent` (nullable), `created_at`.
Уникальный частичный индекс: `(tenant_id, idempotency_key) WHERE idempotency_key IS NOT NULL`.

**deliveries**: `id`, `tenant_id`, `event_id`, `endpoint_id`, `status` (`pending` | `in_flight` | `succeeded` | `failed`), `attempt_count`, `next_attempt_at`, `locked_by`, `locked_until`, `last_status_code`, `last_error`, `replay_of` (nullable), `created_at`, `completed_at`.
Индексы:
- `ix_deliveries_due (next_attempt_at) WHERE status IN ('pending','in_flight')` — для claim;
- `ix_deliveries_endpoint_due (endpoint_id, next_attempt_at) WHERE status IN ('pending','in_flight')` — для `LATERAL`-выборки по endpoint и проверки очереди при half-open probe;
- `ix_deliveries_inflight_lease (locked_until) WHERE status = 'in_flight'` — для поиска просроченных lease;
- `ix_deliveries_tenant_created (tenant_id, id DESC)` и `ix_deliveries_endpoint (endpoint_id, id DESC)` — для журнала;
- `ix_deliveries_retention (created_at, id) WHERE status IN ('succeeded','failed')` и `events.ix_events_created_at (created_at, id)` — для пакетной очистки retention без полного сканирования таблиц.

Для `endpoints` дополнительно поддерживается частичный индекс `ix_endpoints_circuit_open (circuit_open_until) WHERE status = 'circuit_open' AND deleted_at IS NULL` для быстрого поиска кандидатов на half-open пробу. Планы запросов проверяются через `EXPLAIN (ANALYZE, BUFFERS)` на этапе 6.

**delivery_attempts**: `id`, `delivery_id`, `attempt_no`, `started_at`, `duration_ms`, `status_code` (nullable), `error` (nullable), `response_snippet` (nullable, ≤ 1 KB).

## 4. Жизненный цикл delivery

```mermaid
stateDiagram-v2
    [*] --> Pending: fan-out при приёме события
    Pending --> InFlight: claim (lease)
    InFlight --> Succeeded: ответ 2xx
    InFlight --> Pending: ошибка, попытки остались (next_attempt_at = backoff)
    InFlight --> Failed: ошибка, попытки исчерпаны
    InFlight --> InFlight: lease истёк, delivery забрал другой воркер
    Succeeded --> [*]
    Failed --> [*]
```

`attempt_count` увеличивается **в момент claim**. Следствие: падение воркера после claim тоже «тратит» попытку; это осознанный компромисс — он защищает от бесконечного цикла на «ядовитой» доставке (poison).

## 5. Приём события (Api)

1. Аутентификация по API-ключу → `tenant_id`.
2. Валидация (`eventType`, размер и форма `payload`).
3. Транзакция: `INSERT events`; выбрать подходящие endpoint'ы (`tenant_id`, статус ≠ `disabled`, блокировка `FOR KEY SHARE`, совпадение типа события — `EventTypeMatcher` в `Core`); `INSERT deliveries` пачкой с `next_attempt_at = now()`. `FOR KEY SHARE` сериализуется с `PATCH`/`DELETE` (`FOR UPDATE`), не блокируя `DeliveryResultWriter` (`FOR NO KEY UPDATE`).
4. Если сработал уникальный индекс идемпотентности (`SQLSTATE 23505`) — прочитать существующее событие и вернуть `200 OK` + `Idempotent-Replayed: true`. Никаких `500`.
5. Ответ `202 Accepted`: `{ "eventId": "...", "deliveries": N }`.

## 6. Диспетчер доставок (Worker)

Конвейер внутри одного процесса:

```
Claimer loop ──► Channel<ClaimedDelivery> (bounded) ──► N sender-задач ──► ResultWriter
```

- **Claimer** периодически (и сразу после завершения доставки, если какой-либо endpoint в процессе достиг потолка `maxConcurrency`, не делая лишних опросов при пустой ненасыщенной очереди) забирает пачку deliveries SQL-запросом ниже и с периодичностью `Worker:ProbePollIntervalMilliseconds` запускает шаг half-open probe под зарезервированные слоты канала. Брать новую пачку можно только когда в канале есть место (backpressure); слот канала освобождается после завершения обработки доставки.
- **Канал** ограничен: `capacity = max(ClaimBatchSize * 2, SenderConcurrency)`.
- **Sender** (`SenderConcurrency` задач): динамическое ограничение параллелизма на endpoint (`EndpointConcurrencyLimiter` в пределах процесса воркера, согласованное с admission control в `ClaimSql`), подпись, `HttpClient` с SSRF `ConnectCallback`, таймаут, чтение ограниченного фрагмента ответа.
- **ResultWriter** записывает успех на здоровом endpoint'е одним запросом без блокировки `endpoints` ([ADR-0006](adr/0006-lock-free-success-write.md)). Все остальные результаты — в одной транзакции (блокировка `endpoints` `FOR NO KEY UPDATE` → `deliveries` → `delivery_attempts`): обновляет здоровье endpoint'а по правилам [ADR-0004](adr/0004-circuit-breaker.md), условно обновляет delivery по `locked_by` и `attempt_count` (fencing) и добавляет запись в `delivery_attempts`. Если затронуто 0 строк, значит lease потерян и delivery забрал другой воркер: транзакция откатывается, результат отбрасывается, увеличивается метрика `hookrelay.lease.lost`.
- **Lease не продлевается**: `LeaseSeconds` (60) заметно больше таймаута попытки (10) плюс запись результата. Простота важнее; ограничение описано в ADR-0001.

### Claim-запрос

```sql
WITH worker_load AS (
    SELECT endpoint_id, in_worker
    FROM unnest(@in_flight_endpoint_ids, @in_flight_counts) AS w(endpoint_id, in_worker)
),
due_endpoints AS (
    SELECT e.id,
           e.max_concurrency - COALESCE(w.in_worker, 0) AS allowance,
           oldest.min_next_attempt_at
    FROM endpoints e
    LEFT JOIN worker_load w ON w.endpoint_id = e.id
    CROSS JOIN LATERAL (
        SELECT d0.next_attempt_at AS min_next_attempt_at
        FROM deliveries d0
        WHERE d0.endpoint_id = e.id
          AND (
                (d0.status = 'pending'   AND d0.next_attempt_at <= @now)
             OR (d0.status = 'in_flight' AND d0.locked_until    <  now() AND d0.attempt_count < @max_attempts)
              )
        ORDER BY d0.next_attempt_at
        LIMIT 1
    ) oldest
    WHERE e.status = 'active'
      AND e.deleted_at IS NULL
      AND e.max_concurrency > COALESCE(w.in_worker, 0)
    ORDER BY oldest.min_next_attempt_at
),
due AS (
    SELECT picked.id, picked.previous_status
    FROM due_endpoints de
    CROSS JOIN LATERAL (
        SELECT d1.id, d1.status AS previous_status
        FROM deliveries d1
        WHERE d1.endpoint_id = de.id
          AND (
                (d1.status = 'pending'   AND d1.next_attempt_at <= @now)
             OR (d1.status = 'in_flight' AND d1.locked_until    <  now() AND d1.attempt_count < @max_attempts)
              )
        ORDER BY d1.next_attempt_at
        LIMIT LEAST(de.allowance, @batch)
        FOR UPDATE OF d1 SKIP LOCKED
    ) picked
    LIMIT @batch
)
UPDATE deliveries d
SET status        = 'in_flight',
    locked_by     = @worker_id,
    locked_until  = now() + make_interval(secs => @lease_seconds),
    attempt_count = d.attempt_count + 1
FROM due
WHERE d.id = due.id
RETURNING d.id, d.tenant_id, d.event_id, d.endpoint_id, d.attempt_count, d.locked_until, d.next_attempt_at, due.previous_status;
```

Что здесь важно и что проверяет ревьюер:

- скобки вокруг `OR` — без них фильтр по `d1.endpoint_id` и статусам применяется неверно;
- разделение сортировки кандидатов и блокировки строк: CTE `due_endpoints` сортирует подходящие endpoint'ы по времени их старейшей готовой доставки без блокировок (и без `LIMIT`), а CTE `due` берёт `FOR UPDATE OF d1 SKIP LOCKED` под верхним `LIMIT @batch` без внешней сортировки — PostgreSQL останавливает `LockRows` ровно на `@batch` строках, исключая избыточные блокировки и голодание параллельных воркеров при множестве активных endpoint'ов;
- `attempt_count < @max_attempts` в ветке просроченных `in_flight` гарантирует, что «ядовитые» доставки не перезахватываются сверх `MaxAttempts`, а переводятся в `failed` (`lease_expired_max_attempts`);
- время для коротких lease (`locked_until`) берётся строго из БД (`now()`), а время расписания (`next_attempt_at`) — через `@now` из `TimeProvider` (сохраняется защита от рассинхрона часов по ADR-0001 и детерминированное тестирование с `FakeTimeProvider` по [ADR-0004](adr/0004-circuit-breaker.md));
- endpoint'ы в `circuit_open` и `disabled` в выборку не попадают (их deliveries ждут);
- нужен тест: два воркера и 1000 deliveries, у каждой ровно одна попытка при всегда успешном получателе.

## 7. Обработка результата попытки

| Результат | Действие |
|---|---|
| `2xx` | `succeeded`, `completed_at = now()`, у endpoint `consecutive_failures = 0` |
| `410 Gone` (S) | как ошибка + endpoint → `disabled` (`disabled_reason = 'gone'`) |
| `429`/`503` + `Retry-After` (S) | ошибка; `next_attempt_at = max(backoff, Retry-After)`, но не больше cap |
| Любая другая ошибка, таймаут, сеть, TLS, блокировка SSRF | ошибка; `consecutive_failures++` |
| Ошибка и `attempt_count >= MaxAttempts` | `failed`, `completed_at = now()` |
| Ошибка и попытки остались | `pending`, `next_attempt_at = now() + backoff(attempt_count)` |

**Backoff:** `delay(n) = min(cap, base · factor^(n-1))`, затем умножается на случайный коэффициент из `[1 − jitter, 1 + jitter]`. Генератор случайных чисел и время — инъектируемые зависимости (`TimeProvider`, `Random`), чтобы логика покрывалась детерминированными unit-тестами.

## 8. Circuit breaker

Состояние хранится в БД (`endpoints`), поэтому общее для всех воркеров.

- `consecutive_failures >= FailureThreshold` при `status = 'active'` → `status = 'circuit_open'`, `circuit_trips = 1`, `circuit_open_until = @now + cooldown(1)`. Cooldown удваивается с каждым срабатыванием (`300 → 600 → 1200 → 2400 → 3600 с`) до `MaxCooldownSeconds`. Когда без успеха завершаются все `MaxTripsBeforeDisable` (5) открытий и проб (`nextTrips > MaxTripsBeforeDisable`), endpoint переходит в `disabled` (`disabled_reason = 'circuit_broken'`). Ожидающие доставки при `disabled` остаются в `pending`.
- Deliveries endpoint'а в `circuit_open` и `disabled` в обычный claim не попадают.
- **Half-open:** шаг probe в цикле Claimer ищет endpoint'ы в `circuit_open` с `circuit_open_until <= @now` (`TimeProvider`) и свободным `probe_locked_until` (`now()` БД). Воркер атомарно захватывает probe (`endpoints` `FOR NO KEY UPDATE OF e SKIP LOCKED` → `JOIN LATERAL ... LIMIT 1 FOR UPDATE OF d SKIP LOCKED` → `probe_locked_until = d.locked_until = now() + lease`), получая ровно **одну** delivery и общий транзакционный fencing-токен `probe_locked_until`. Использование `FOR NO KEY UPDATE` на `endpoints` сохраняет неконфликтность с `FOR KEY SHARE` при параллельном приёме событий и при этом сериализуется с другими воркерами, `DeliveryResultWriter` и `PATCH`/`DELETE`.
- **Защита от гонок переходов:** только активная half-open проба (совпадение `probe_locked_until` в `endpoints` и `ClaimedDelivery`) переводит `circuit_open → active` по `2xx` или удваивает cooldown при ошибке; запоздавшие до-аварийные `2xx` или ошибки in-flight запросов не отменяют cooldown и не накручивают `circuit_trips`. Подробное проектирование зафиксировано в [ADR-0004](adr/0004-circuit-breaker.md).

## 9. Подпись

Формат и заголовки — в [API.md](API.md). Логика — в `HookRelay.Verification` (`WebhookSigner`, `WebhookVerifier`): HMAC-SHA256, сравнение через `CryptographicOperations.FixedTimeEquals`, проверка допуска по времени, поддержка нескольких подписей при ротации секрета. Тестовые векторы фиксируются в unit-тестах.

## 10. Защита от SSRF

Два уровня:
1. **При создании и изменении endpoint'а:** синтаксическая валидация URL и резолв DNS через абстракцию `IHostResolver` (подменяется в тестах).
2. **При соединении:** `SocketsHttpHandler.ConnectCallback` резолвит имя, проверяет **каждый** IP по списку запрещённых диапазонов и подключается именно к проверенному IP. Это закрывает DNS rebinding, когда имя резолвится по-разному в момент проверки и в момент соединения.

Запрещённые диапазоны: `127.0.0.0/8`, `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`, `169.254.0.0/16`, `100.64.0.0/10`, `0.0.0.0/8`, `224.0.0.0/4`, `240.0.0.0/4`, IPv6: `::1`, `fc00::/7`, `fe80::/10`, `ff00::/8`, а также IPv4-mapped IPv6 (`::ffff:a.b.c.d`) — проверяется как соответствующий IPv4. Редиректы отключены (`AllowAutoRedirect = false`). Флаг `Delivery:AllowPrivateNetworks` выключает проверку только для разработки и тестов.

## 11. Наблюдаемость

Meter `HookRelay`, ActivitySource `HookRelay`. Метки с высокой кардинальностью (id tenant'а, URL) в метриках не используются.

| Метрика | Тип | Метки |
|---|---|---|
| `hookrelay.events.ingested` | counter | `result` = `created`/`replayed` |
| `hookrelay.deliveries.attempts` | counter | `outcome` = `success`/`http_error`/`timeout`/`network`/`blocked`/`internal_error`, `status_class` |
| `hookrelay.delivery.attempt.duration` | histogram (с) | `outcome` |
| `hookrelay.delivery.lag` | histogram (с) | — (от `next_attempt_at` до claim, только для доставок, захваченных из `pending`) |
| `hookrelay.deliveries.pending` | observable gauge | опрос БД раз в 10 с |
| `hookrelay.endpoints.by_status` | observable gauge | `status` = `active`/`circuit_open`/`disabled`, опрос БД раз в 10 с |
| `hookrelay.deliveries.failed` | counter | — (dead-letter: исчерпаны попытки; без массового закрытия при удалении endpoint) |
| `hookrelay.endpoints.circuit_opened` | counter | — |
| `hookrelay.claim.batch_size` | histogram | — |
| `hookrelay.lease.lost` | counter | — |

Агрегатные метрики (`hookrelay.deliveries.pending`, `hookrelay.endpoints.by_status`) считаются глобально по всем tenant'ам и не раскрывают данные отдельных tenant'ов. Каждый экземпляр Worker опрашивает БД с периодом `Worker:QueueMetricsIntervalSeconds` (по умолчанию 10 с) и перестаёт публиковать gauge-снимок, если его возраст превышает 3 интервала опроса; на дашборде Grafana значения между репликами агрегируются через `max` / `max by (status)`.

Трейсы: спаны `ingest` (включая отклонённую валидацию), `claim` (непустые пачки) и `deliver`. В `events.traceparent` сохраняется контекст спана `ingest` (наследующий входящий `TraceId` клиента, если заголовок `traceparent` передан и валиден), а спан `deliver` продолжает его как родителя и дополнительно добавляет `ActivityLink` на сохранённый `events.traceparent` — это сохраняет сквозной `TraceId` для получателей (FR-D12) при осознанном компромиссе, что поздние ретраи остаются в исходном trace. Логи — Serilog (compact JSON в консоль), с `TraceId`, `SpanId` и редактированием секретов (включая сообщения исключений `@x`).

Дашборд Grafana: глубина очереди, задержка доставки (p50/p95/p99), доля успешных попыток, ошибки по типам, число открытых circuit'ов, dead-letter. Хранится в `deploy/grafana/` и подключается provisioning'ом.

## 12. Конфигурация и запуск

- Options-классы с `ValidateDataAnnotations().ValidateOnStart()`; значения по умолчанию — [TZ.md, раздел 9](TZ.md).
- Миграции применяет Api при старте, если `Database:AutoMigrate = true`. Worker при старте ждёт готовности схемы (повторные попытки подключения с задержкой).
- `docker-compose.yml`: PostgreSQL и `grafana/otel-lgtm`. Профиль `full` (этап 5) добавляет Api, Worker и SampleReceiver.

## 13. Известные ограничения (осознанные)

1. Лимит параллелизма на endpoint действует в пределах процесса воркера, а не глобально.
2. Нет гарантии порядка доставки: события одного endpoint'а могут прийти не в порядке отправки.
3. Lease не продлевается: попытка не должна длиться дольше `LeaseSeconds` (гарантируется таймаутом).
4. PostgreSQL как очередь рассчитан на сотни и тысячи доставок в секунду, не на десятки тысяч. При росте — вынос очереди в Kafka или RabbitMQ и партиционирование `deliveries` (раздел «что дальше» в README).
5. Таблица `deliveries` растёт: retention чистит её батчами; партиционирование по времени — вариант развития.
6. В Docker-конфигурации для разработки и демо ключи Data Protection хранятся на общем томе `dpkeys` без дополнительного шифрования ключами KMS/сертификатом (`ProtectKeysWith*`); для продакшена требуется настроить защиту ключей в покое (например, через сертификат или KMS/Key Vault).
7. **Потолок пропускной способности одного горячего endpoint'а:** успехи на здоровом endpoint'е пишутся без блокировки его строки ([ADR-0006](adr/0006-lock-free-success-write.md)), поэтому скорость зависит прежде всего от `maxConcurrency`: слот занят до записи результата в БД. При дренаже с получателем `0 мс` один endpoint даёт ~`432 del/s` при `maxConcurrency = 8` и ~`1187 del/s` при `32` ([PERFORMANCE.md](PERFORMANCE.md), раздел 6). Ошибки по-прежнему записываются строго по одной на endpoint: они берут `FOR NO KEY UPDATE`, чтобы переходы circuit breaker оставались согласованными.
8. **Деградация `ClaimSql` при тысячах активных endpoint'ов и отстающем `autovacuum`:** при накоплении неочищенных ссылок в `ix_deliveries_inflight_lease` планировщик PostgreSQL может переключать подзапрос `d0` с `Index Scan using ix_deliveries_endpoint_due` на `BitmapOr` (вплоть до ~`1.35 с` на ~`1 100` активных endpoint'ах в [PERFORMANCE.md §5.1](PERFORMANCE.md)). Смягчается агрессивными настройками `autovacuum` для `deliveries` и/или разделением веток `pending` и просроченных `in_flight` в `d0` через `UNION ALL`.
