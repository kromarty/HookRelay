# ADR-0004: Circuit breaker, half-open probe и локальный лимит параллелизма на endpoint

- Статус: принято
- Дата: 2026-12-07

## Контекст

При деградации или падении сервера получателя продолжение штатной отправки всех накопившихся вебхуков создаёт лишнюю нагрузку и на «больного» получателя, и на пул соединений воркеров. Система должна автоматически приостанавливать доставку на проблемный endpoint, периодически проверять его восстановление ровно одним пробным запросом, не теряя накопившиеся события, а при затяжном отказе или ответе `410 Gone` — отключать endpoint (TZ: FR-E1, FR-E2, FR-E3). Кроме того, необходимо ограничить параллелизм исходящих запросов к одному endpoint'у (`maxConcurrency`, TZ: FR-E4) при работе нескольких процессов `HookRelay.Worker` без введения внешнего координатора (Redis), не допуская блокировки остальных endpoint'ов и протухания lease в памяти.

## Решение

### 1. Хранение состояния в PostgreSQL и индексы

Состояние circuit breaker является общим для всех экземпляров воркера и хранится в таблице `endpoints`:
- `status`: `active` | `circuit_open` | `disabled`;
- `consecutive_failures`: счётчик подряд идущих неуспешных попыток;
- `circuit_open_until`: момент окончания текущего окна cooldown (`timestamptz`);
- `circuit_trips`: число последовательных открытий circuit без успешной доставки;
- `probe_locked_until`: lease на выполнение одиночной half-open пробы (`timestamptz`);
- `disabled_reason`: причина отключения (`manual`, `deleted`, `gone`, `circuit_broken`).

Приём событий (`POST /v1/events`) продолжает создавать `deliveries` для endpoint'ов в статусах `active` и `circuit_open` (FR-C2), а основной claim-запрос выбирает только `e.status = 'active'`, поэтому во время открытого circuit доставки не теряются и ждут в очереди.

Чтобы периодический поиск открытых circuit'ов и проверка наличия готовых доставок не сканировали исторические `succeeded`/`failed` записи, на этапе 4 добавляется миграция с двумя частичными индексами:
- `ix_deliveries_endpoint_due` на `deliveries (endpoint_id, next_attempt_at) WHERE status IN ('pending', 'in_flight')`;
- `ix_endpoints_circuit_open` на `endpoints (circuit_open_until) WHERE status = 'circuit_open' AND deleted_at IS NULL`.

### 2. Конфигурация

Помимо параметров секции `Circuit` из `TZ.md` §9 (`FailureThreshold = 10`, `CooldownSeconds = 300`, `MaxCooldownSeconds = 3600`), для соблюдения правила «без магических чисел» вводятся:
- `Circuit:MaxTripsBeforeDisable = 5` (FR-E3, целочисленный диапазон `>= 1`) — расширение секции `Circuit`;
- `Worker:ProbePollIntervalMilliseconds = 5000` — период выполнения шага half-open probe в цикле Claimer;
- `Worker:ShutdownDrainTimeoutSeconds = 30` (FR-D11) — окно ожидания завершения in-flight доставок при graceful shutdown.

### 3. Машина состояний, удвоение cooldown и переходы

Формула длительности cooldown для $k$-го последовательного срабатывания ($k = \text{circuit\_trips} \ge 1$):

$$\text{cooldown}(k) = \min\bigl(\text{MaxCooldownSeconds},\; \text{CooldownSeconds} \cdot 2^{k - 1}\bigr)$$

При настройках по умолчанию (`CooldownSeconds = 300`, `MaxCooldownSeconds = 3600`, `MaxTripsBeforeDisable = 5`) отключение происходит после того, как без успеха завершились **все 5 открытий и 5 соответствующих проб** (условие `nextTrips > MaxTripsBeforeDisable` после инкремента `circuit_trips`):
1. 10-я ошибка при `active` → `circuit_trips = 1`, `circuit_open` на `300 с` (5 мин);
2. провал пробы №1 → `circuit_trips = 2`, `circuit_open` на `600 с` (10 мин);
3. провал пробы №2 → `circuit_trips = 3`, `circuit_open` на `1200 с` (20 мин);
4. провал пробы №3 → `circuit_trips = 4`, `circuit_open` на `2400 с` (40 мин);
5. провал пробы №4 → `circuit_trips = 5`, `circuit_open` на `3600 с` (потолок 1 ч);
6. провал пробы №5 (`nextTrips = 6 > 5`) → `disabled` (`disabled_reason = 'circuit_broken'`, `circuit_open_until = NULL`, `probe_locked_until = NULL`).

При `MaxTripsBeforeDisable = 1` circuit открывается 1 раз (`300 с`) и переходит в `disabled` после провала пробы №1. Сдвиг `2^(k - 1)` защищён от целочисленного переполнения.

> Уточнение: успех на `active` endpoint'е с исходным состоянием circuit breaker записывается без блокировки `endpoints`, см. [ADR-0006](0006-lock-free-success-write.md). Описанное ниже относится к остальным результатам.

Правила переходов при записи результата попытки в `DeliveryResultWriter` (в одной транзакции, с блокировкой строки `endpoints` `FOR NO KEY UPDATE` до `deliveries` для исключения `40P01`; приём/ping/replay берут `FOR KEY SHARE`, `ProbeClaimSql` — `FOR NO KEY UPDATE`, а `PATCH`/`DELETE` — явный `FOR UPDATE`, поэтому ни запись результатов, ни захват пробы не блокируются параллельным приёмом событий):
- **Определение активной half-open пробы (fencing-токен пробы):** в `ProbeClaimSql` поля `endpoints.probe_locked_until` и `deliveries.locked_until` получают одно и то же транзакционное значение `now() + make_interval(secs => @lease_seconds)`, которое возвращается в `ClaimedDelivery.ProbeLockedUntil` (`NULL` для обычных доставок). Попытка считается активной half-open пробой **только если одновременно** `delivery.ProbeLockedUntil != null`, в заблокированной строке БД `status = 'circuit_open'` и `endpoints.probe_locked_until == delivery.ProbeLockedUntil`. Это защищает и от устаревшей пробы после ручного `PATCH { "enabled": true }`, и от просроченной пробы, которую другой воркер уже заменил новой пробой на другой доставке.
- **Ответ `2xx`:**
  - при `status = 'active'` сбрасываются `consecutive_failures = 0`, `circuit_trips = 0`, `circuit_open_until = NULL`, `probe_locked_until = NULL`;
  - при `status = 'circuit_open'` перевод обратно в `active` (со сбросом `consecutive_failures = 0`, `circuit_trips = 0`, `circuit_open_until = NULL`, `probe_locked_until = NULL`) выполняется **только если попытка является активной half-open пробой**; запоздавший до-аварийный `2xx` (`ProbeLockedUntil == null` или несовпадающий токен) состояние `circuit_open`, `circuit_open_until`, `circuit_trips` и `probe_locked_until` **не меняет**, чтобы не обходить cooldown и half-open пробу (FR-E1);
  - при `status = 'disabled'` статус `disabled` и `disabled_reason` **не изменяются**.
- **Ответ `410 Gone` (FR-E2):** при `status ∈ {active, circuit_open}` endpoint немедленно переводится в `disabled` (`disabled_reason = 'gone'`, `circuit_open_until = NULL`, `probe_locked_until = NULL`), `consecutive_failures++`. Если endpoint уже в `disabled`, его `status` и `disabled_reason` не перезаписываются.
- **Обычная ошибка при `status = 'disabled'`:** `consecutive_failures++`, при этом `status`, `disabled_reason`, `circuit_open_until` и `probe_locked_until` остаются неизменными.
- **Ошибка при `status = 'active'`:** `consecutive_failures++`. Когда `consecutive_failures >= FailureThreshold`, выполняется `circuit_trips = 1`, `status = 'circuit_open'`, `circuit_open_until = @now + cooldown(1)`, `probe_locked_until = NULL`.
- **Ошибка при `status = 'circuit_open'` не от активной пробы (защита от «шторма» и устаревшей/просроченной пробы):** увеличивается только `consecutive_failures`, а `circuit_trips`, `circuit_open_until` и `probe_locked_until` **не изменяются**.
- **Ошибка активной half-open пробы:** `consecutive_failures++`, `nextTrips = circuit_trips + 1`. Если `nextTrips > MaxTripsBeforeDisable` — переход в `disabled` (`disabled_reason = 'circuit_broken'`, `circuit_open_until = NULL`, `probe_locked_until = NULL`). Иначе — `status = 'circuit_open'`, `circuit_trips = nextTrips`, `circuit_open_until = @now + cooldown(nextTrips)`, `probe_locked_until = NULL`.
- **Метрика `hookrelay.endpoints.circuit_opened`:** увеличивается при каждом переводе/переоткрытии в `circuit_open` (как при первичном `active → circuit_open`, так и при повторном открытии после неуспешной пробы) и **только после** успешного fencing-обновления `deliveries` (`updatedRows == 1`) и успешного `CommitAsync()`.
- **Судьба накопленных `pending` доставок при `disabled`:** в отличие от `DELETE /v1/endpoints/{id}` (где незавершённые доставки переводятся в `failed`/`endpoint_deleted`), при переходе в `disabled` (`gone`, `circuit_broken`, `manual`) ожидающие доставки **остаются в `pending`**, чтобы после устранения проблемы и включения endpoint'а они были доставлены без потерь (FR-D9).
- **Ручное управление через `PATCH /v1/endpoints/{id}` (`EndpointService`):**
  - `enabled = true` безусловно сбрасывает `status = 'active'`, `disabled_reason = NULL`, `consecutive_failures = 0`, `circuit_trips = 0`, `circuit_open_until = NULL`, `probe_locked_until = NULL` (в том числе если endpoint уже был `active`);
  - `enabled = false` выставляет `status = 'disabled'`, `disabled_reason = 'manual'` и очищает `circuit_open_until = NULL`, `probe_locked_until = NULL`.

### 4. Разделение источников времени: расписание vs короткие lease

Чтобы одновременно сохранить защиту коротких lease от рассинхрона часов воркеров (ADR-0001, ARCHITECTURE.md §§6, 8) и обеспечить детерминированные интеграционные тесты с `FakeTimeProvider` на реальном PostgreSQL (STAGES.md, этап 4), метки времени разделяются на два класса в **обоих** запросах (`ClaimSql` и `ProbeClaimSql`):
- **Время расписания (`deliveries.next_attempt_at`, `endpoints.circuit_open_until`):** записывается и сравнивается с параметром `@now` из `TimeProvider` (`TimeProvider.System` в эксплуатации, `FakeTimeProvider` в тестах). При перемотке `FakeTimeProvider` на +5..60 минут и `ProbeClaimSql`, и основной `ClaimSql` согласованно видят созревшие cooldown и `next_attempt_at`.
- **Короткие lease (`deliveries.locked_until`, `endpoints.probe_locked_until`):** выставляются и проверяются **строго через `now()` СУБД** (`now() + make_interval(secs => @lease_seconds)`, `locked_until < now()`, `probe_locked_until < now()`). Рассинхрон часов воркеров не способен привести к преждевременному перехвату lease или запуску второй параллельной пробы; аварийное восстановление после падения воркера тестируется с коротким `LeaseSeconds`.

### 5. Half-open probe, интеграция с Channel и Graceful Shutdown

Шаг half-open probe выполняется **в том же цикле `RunClaimerLoopAsync`** (сохраняя `SingleWriter = true` на канале) с периодичностью `Worker:ProbePollIntervalMilliseconds`, под заранее зарезервированные слоты `availableSlots` (`@max_probes = reservedSlots`), одним атомарным SQL-запросом с порядком блокировок `endpoints` → `deliveries`:

1. CTE `due_endpoints`: выбирает до `@max_probes` строк `endpoints` (`status = 'circuit_open'`, `deleted_at IS NULL`, `circuit_open_until <= @now`, `probe_locked_until IS NULL OR probe_locked_until < now()`, `EXISTS` готовой delivery) с `ORDER BY e.circuit_open_until LIMIT @max_probes FOR NO KEY UPDATE OF e SKIP LOCKED` (не блокируется `FOR KEY SHARE` от приёма событий, но защищено от гонок с другими воркерами, `DeliveryResultWriter` и `PATCH`/`DELETE`).
2. CTE `picked_probes`: через `JOIN LATERAL` берёт для каждого endpoint'а из `due_endpoints` ровно одну доставку (`ORDER BY d1.next_attempt_at LIMIT 1 FOR UPDATE OF d1 SKIP LOCKED`) с условием `((d1.status = 'pending' AND d1.next_attempt_at <= @now) OR (d1.status = 'in_flight' AND d1.locked_until < now()))`.
3. CTE `locked_endpoints`: обновляет `endpoints.probe_locked_until = now() + make_interval(secs => @lease_seconds)` **только** для endpoint'ов из `picked_probes` (`FROM picked_probes`), исключая холостую блокировку, если доставка была забрана/удалена в гонке.
4. Итоговый `UPDATE deliveries` переводит выбранные доставки в `in_flight` (`locked_by = @worker_id`, `locked_until = now() + make_interval(secs => @lease_seconds)`, `attempt_count = attempt_count + 1`) и возвращает `d.locked_until` (совпадающий с `endpoints.probe_locked_until` в той же транзакции). В `ClaimedDelivery` добавляются поля `MaxConcurrency` и `ProbeLockedUntil` (`DateTimeOffset?`, не-null служит признаком и fencing-токеном пробы).

Краевые случаи:
- **Пустая очередь после cooldown:** условие `EXISTS` не выполняется, endpoint остаётся в `circuit_open` без записей в БД; при поступлении нового события первой уйдёт ровно одна пробная доставка.
- **Падение воркера во время пробы:** по истечении `LeaseSeconds` по часам БД `now()` освобождаются и `probe_locked_until`, и `deliveries.locked_until`, после чего другой воркер повторяет одиночную пробу.
- **Graceful shutdown (FR-D11):** если захваченная проба (`ProbeLockedUntil != null`) не успела уйти в HTTP (выгружена из канала) или была отменена по истечении окна drain, освобождение её lease условно сбрасывает `endpoints.probe_locked_until = NULL` (`WHERE id = @endpoint_id AND status = 'circuit_open' AND probe_locked_until = @probe_locked_until`), чтобы другой воркер мог выполнить пробу без ожидания `LeaseSeconds`, не затрагивая чужую пробу.

### 6. Локальный лимит параллелизма (FR-E4) и защита от HoL-блокировки

Ограничение `endpoints.max_concurrency` действует в пределах одного процесса воркера (при $W$ воркерах пиковый параллелизм к одному endpoint'у не превышает $W \times \text{max\_concurrency}$). Чтобы один медленный endpoint с малым `maxConcurrency` не занимал все `SenderConcurrency` потоки (Head-of-Line blocking), не вызывал голодания других воркеров и не приводил к протуханию lease у доставок в памяти, применяются два согласованных механизма:

1. **Точный admission control на этапе claim (`CROSS JOIN LATERAL`):**
   - Воркер ведёт в памяти счётчик захваченных (в канале + выполняемых) доставок `in_worker` на каждый `endpointId`.
   - `DeliveryClaimer.ClaimBatchAsync` передаёт в `ClaimSql` счётчик `in_worker` для частично/полностью занятых в текущем процессе endpoint'ов (`@in_flight_endpoint_ids uuid[]`, `@in_flight_counts int[]` через `unnest`), вычисляя точный остаток квоты `allowance = e.max_concurrency - COALESCE(w.in_worker, 0)` и отфильтровывая насыщенные endpoint'ы условием `e.max_concurrency > COALESCE(w.in_worker, 0)`.
   - В итоговом запросе сортировка и блокировка разделены по двум CTE: CTE `due_endpoints` без блокировок строк отбирает активные endpoint'ы с `allowance > 0` и сортирует их по времени старейшей готовой доставки (`CROSS JOIN LATERAL ... LIMIT 1`), а CTE `due` для каждого выбранного endpoint'а берёт `CROSS JOIN LATERAL (SELECT d1.id, d1.status AS previous_status FROM deliveries d1 WHERE d1.endpoint_id = de.id AND ((d1.status = 'pending' AND d1.next_attempt_at <= @now) OR (d1.status = 'in_flight' AND d1.locked_until < now() AND d1.attempt_count < @max_attempts)) ORDER BY d1.next_attempt_at LIMIT LEAST(de.allowance, @batch) FOR UPDATE OF d1 SKIP LOCKED)` по частичному индексу `ix_deliveries_endpoint_due` под внешним `LIMIT @batch` перед `UPDATE deliveries`. Фильтр `d1.attempt_count < @max_attempts` не даёт повторно захватывать «ядовитые» доставки сверх лимита (они закрываются методом `FailExpiredMaxAttemptDeliveriesAsync`).
   - Благодаря `FOR UPDATE OF d SKIP LOCKED` внутри `LIMIT`: второй воркер не голодает (мгновенно пропускает занятые первым воркером строки и берёт следующие), скан индекса строго ограничен `allowance` (без полного просмотра очереди), а в процессе никогда не оказывается больше `max_concurrency` доставок одного endpoint'а.
   - Свободные слоты канала (`availableSlots`) освобождаются в `finally` **после** завершения обработки доставки (ёмкость канала — `Math.Max(ClaimBatchSize * 2, SenderConcurrency)`), что задаёт строгий верхний предел доставок в памяти процесса.
2. **Динамический ограничитель отправки (`EndpointConcurrencyLimiter`):**
   - Реализуется на базе `Lock` и FIFO-очереди `TaskCompletionSource` по `endpointId` (без `SemaphoreSlim` с фиксированным `maxCount`): поддерживает изменение `MaxConcurrency` на лету через `PATCH /v1/endpoints/{id}` без риска `SemaphoreFullException`.
   - Автоматически удаляет запись для `endpointId` из словаря, как только число активных, захваченных и ожидающих операций по endpoint'у падает до нуля (нет утечки памяти).

## Рассмотренные альтернативы

- **In-memory circuit breaker в каждом воркере (например, Polly).** Не делит состояние между воркерами, дублирует пробы и не отображается в `GET /v1/endpoints/{id}`.
- **Предварительный CTE с `ROW_NUMBER()` без блокировки перед `SKIP LOCKED`.** Вызывает голодание второго воркера (оба видят одни и те же первые `max_concurrency` строк), сканирует всю очередь и перебирает квоту на частично занятых endpoint'ах.
- **Единый `SemaphoreSlim` в `RunSenderLoopAsync` без admission control в `ClaimSql`.** Приводит к HoL-блокировке всех sender-задач медленным endpoint'ом, протуханию 60-секундных lease в буфере канала и ошибкам при динамическом изменении `MaxConcurrency`.
- **Использование `@now` из `TimeProvider` для `locked_until` и `probe_locked_until`.** Ломает защиту от рассинхрона часов воркеров (противоречит ADR-0001).
- **Использование только `now()` БД для `next_attempt_at` и `circuit_open_until`.** Делает невозможным тестирование штатных 5–60-минутных cooldown на реальном PostgreSQL через `FakeTimeProvider` без ослабления ограничений конфигурации.

## Последствия

- (+) Состояние circuit консистентно между всеми воркерами, а цепочка `300 → 600 → 1200 → 2400 → 3600 с` (5 открытий и 5 проб до `disabled`) полностью соответствует FR-E1 и FR-E3.
- (+) Короткие lease защищены часами СУБД (`now()`), а расписание и cooldown детерминированно тестируются на реальном PostgreSQL через `FakeTimeProvider`.
- (+) Исключены гонки двух воркеров за пробу (fencing по `probe_locked_until`), преждевременное закрытие `circuit_open` не-пробным `2xx`, ложные срабатывания от in-flight шторма, голодание воркеров, HoL-блокировка и утечка памяти в лимитере.
- (−) Добавляется миграция с двумя частичными индексами и усложняется `ClaimSql` (план запроса проверяется через `EXPLAIN`).
- (−) По иерархии документов (`TZ.md > ARCHITECTURE.md > ADRs` из `AGENTS.md`) разделы 6 и 8 [ARCHITECTURE.md](../ARCHITECTURE.md) обновляются синхронно с реализацией этого ADR (`@now` для `next_attempt_at` и `circuit_open_until`, `LATERAL`-admission control по `max_concurrency`, fencing-токен пробы `probe_locked_until` и частичные индексы).
- (−) Пиковый параллелизм к одному endpoint'у масштабируется с числом воркеров ($W \times \text{max\_concurrency}$); ограничение фиксируется в `ARCHITECTURE.md` и `README.md`.
