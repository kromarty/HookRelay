# Контракт API HookRelay

Контракт для агентов и тестов. Итоговый источник для клиентов — OpenAPI, генерируемый приложением (`/openapi/v1.json`), он должен совпадать с этим документом.

## 1. Общие правила

- Формат — JSON, кодировка UTF-8, свойства в `camelCase`, время — ISO 8601 в UTC (`2026-11-30T12:00:00Z`).
- Идентификаторы — UUIDv7 в строковом виде (`0194f2c8-7a31-7c10-9b5e-2d3f4a5b6c7d`).
- Аутентификация tenant'а: `Authorization: Bearer hr_live_<random>`. Администратор: `X-Admin-Key: <значение Admin:ApiKey>`.
- Ошибки — RFC 9457 Problem Details (`application/problem+json`): `type`, `title`, `status`, `detail`; для ошибок валидации дополнительно `errors`.
- Чужие ресурсы возвращают `404` (а не `403`), чтобы не раскрывать существование.
- Списки: `?limit=50&cursor=<opaque>` (максимум `limit` — 200), ответ `{ "items": [...], "nextCursor": "..." | null }`. Порядок — от новых к старым (по `id`).

| Код | Когда |
|---|---|
| 400 | Невалидный JSON или параметры |
| 401 | Нет или неверный ключ |
| 403 | Операция запрещена состоянием ресурса (например, endpoint в статусе `disabled`) |
| 404 | Ресурс не найден (принадлежит другому tenant'у или endpoint удалён) |
| 409 | Конфликт состояния (например, replay незавершённой delivery) |
| 413 | Тело запроса больше допустимого |
| 422 | Ошибка валидации (поля в `errors`) |
| 429 | Превышен rate limit (`Retry-After`) |

## 2. Admin

### `POST /admin/tenants`
```json
{ "name": "Acme Inc." }
```
`201 Created`:
```json
{
  "id": "0194f2c8-…",
  "name": "Acme Inc.",
  "apiKey": { "id": "0194f2c8-…", "prefix": "hr_live_AbCdEfGh", "secret": "hr_live_AbCdEfGh…" }
}
```
`secret` показывается только в этом ответе.

## 3. API-ключи

| Метод | Путь | Описание |
|---|---|---|
| `POST` | `/v1/api-keys` | Создать ключ `{ "name": "ci" }`. Ответ содержит `secret` один раз |
| `GET` | `/v1/api-keys` | Список активных ключей без секретов |
| `DELETE` | `/v1/api-keys/{id}` | Отозвать (нельзя отозвать ключ, которым выполнен запрос, если он последний активный) |

## 4. Endpoint'ы

### `POST /v1/endpoints`
```json
{
  "url": "https://example.com/hooks/orders",
  "description": "Order service",
  "eventTypes": ["order.created", "order.*"],
  "maxConcurrency": 8
}
```
`201 Created`:
```json
{
  "id": "0194f2c8-…",
  "url": "https://example.com/hooks/orders",
  "description": "Order service",
  "eventTypes": ["order.created", "order.*"],
  "status": "active",
  "maxConcurrency": 8,
  "createdAt": "2026-11-30T12:00:00Z",
  "secret": "whsec_1o2kVx…"
}
```
Правила `eventTypes`: точное имя (`order.created`), префикс (`order.*`) или `*` (все события). Пустой список — ошибка валидации.

| Метод | Путь | Описание |
|---|---|---|
| `GET` | `/v1/endpoints` | Список |
| `GET` | `/v1/endpoints/{id}` | Детали (включая `status`, `consecutiveFailures`, `circuitOpenUntil`, `disabledReason`; без секрета) |
| `PATCH` | `/v1/endpoints/{id}` | Частичное изменение: `url`, `description`, `eventTypes`, `maxConcurrency`, `enabled` |
| `DELETE` | `/v1/endpoints/{id}` | Удалить. Незавершённые deliveries переводятся в `failed` с причиной `endpoint_deleted` |
| `POST` | `/v1/endpoints/{id}/rotate-secret` | (S) Новый секрет в ответе; старый валиден 24 ч |
| `POST` | `/v1/endpoints/{id}/test` | (S) Отправить событие `hookrelay.ping` |
| `POST` | `/v1/endpoints/{id}/replay-failed` | (S) Массовый replay `failed` (необязательное тело `{ "from": "...", "to": "..." }`, до `Delivery:MaxBulkReplayCount` — по умолчанию 1000) |

`POST /v1/endpoints/{id}/rotate-secret` → `200 OK`:
```json
{ "secret": "whsec_new...", "previousSecretExpiresAt": "2026-12-01T12:00:00Z" }
```

`POST /v1/endpoints/{id}/test` → `202 Accepted` (`403 Forbidden`, если endpoint `disabled`; `404 Not Found`, если удалён):
```json
{ "eventId": "0194f2c8-…", "deliveryId": "0194f2c8-…" }
```

`POST /v1/endpoints/{id}/replay-failed` → `202 Accepted`:
- Необязательное JSON-тело `{ "from": "...", "to": "..." }` (ограничено 4 КБ — `413 Payload Too Large`; при непустом теле обязателен `Content-Type: application/json`, иначе `415 Unsupported Media Type`).
- `403 Forbidden`, если endpoint `disabled`; `404 Not Found`, если удалён; `422 Unprocessable Entity`, если под фильтр попало больше `Delivery:MaxBulkReplayCount` (по умолчанию 1000) доставок.
```json
{ "replayed": 12 }
```

## 5. События

### `POST /v1/events`
Заголовки: `Idempotency-Key: order-1234-created` (необязательно).
```json
{
  "eventType": "order.created",
  "payload": { "orderId": 1234, "total": 99.90 }
}
```
`202 Accepted` (новое событие):
```json
{ "eventId": "0194f2c8-…", "deliveries": 2 }
```
`200 OK` + `Idempotent-Replayed: true` (повтор с тем же ключом): тот же JSON, что вернул первый запрос.

Ограничения: `eventType` — `^[a-z0-9_.-]{1,100}$`; `payload` — JSON-объект до 256 KB (без `\u0000` и непарных UTF-16 суррогатов; при превышении размера тела запроса или `payload` возвращается `413 Payload Too Large`); `Idempotency-Key` — до 255 символов.

### `GET /v1/events`
Фильтры: `eventType`, `from`, `to` (ISO 8601), `limit` (1..200, по умолчанию 50), `cursor`. Список возвращает краткие элементы без `payload`:
```json
{
  "items": [
    {
      "id": "0194f2c8-…",
      "eventType": "order.created",
      "idempotencyKey": "order-1234-created",
      "createdAt": "2026-11-30T12:00:00Z",
      "deliveriesCount": 2
    }
  ],
  "nextCursor": null
}
```

### `GET /v1/events/{id}`
Полное событие (с `payload`) и агрегированная сводка по его deliveries:
```json
{
  "id": "0194f2c8-…",
  "eventType": "order.created",
  "payload": { "orderId": 1234, "total": 99.90 },
  "idempotencyKey": "order-1234-created",
  "createdAt": "2026-11-30T12:00:00Z",
  "deliveries": {
    "total": 2,
    "pending": 1,
    "inFlight": 0,
    "succeeded": 1,
    "failed": 0
  }
}
```

| Метод | Путь | Описание |
|---|---|---|
| `GET` | `/v1/events/{id}` | Событие и сводка по его deliveries |
| `GET` | `/v1/events` | Список, фильтры `eventType`, `from`, `to` |
| `POST` | `/v1/events/batch` | (S) До 100 событий; ответ — массив результатов в том же порядке |

## 6. Deliveries и журнал

### `GET /v1/deliveries`
Фильтры: `endpointId`, `eventId`, `status` (`pending`/`in_flight`/`succeeded`/`failed`), `from`, `to` (ISO 8601), `limit` (1..200, по умолчанию 50), `cursor`. Список возвращает краткие элементы без массива `attempts`:
```json
{
  "items": [
    {
      "id": "0194f2c8-…",
      "eventId": "0194f2c8-…",
      "endpointId": "0194f2c8-…",
      "status": "succeeded",
      "attemptCount": 2,
      "nextAttemptAt": null,
      "lastStatusCode": 200,
      "lastError": null,
      "createdAt": "2026-11-30T12:00:00Z",
      "completedAt": "2026-11-30T12:00:07Z",
      "replayOf": null
    }
  ],
  "nextCursor": null
}
```

### `GET /v1/deliveries/{id}`
```json
{
  "id": "0194f2c8-…",
  "eventId": "0194f2c8-…",
  "endpointId": "0194f2c8-…",
  "status": "succeeded",
  "attemptCount": 2,
  "nextAttemptAt": null,
  "lastStatusCode": 200,
  "lastError": null,
  "createdAt": "2026-11-30T12:00:00Z",
  "completedAt": "2026-11-30T12:00:07Z",
  "replayOf": null,
  "attempts": [
    {
      "attemptNo": 1,
      "startedAt": "2026-11-30T12:00:00Z",
      "durationMs": 312,
      "statusCode": 503,
      "error": null,
      "responseSnippet": "Service Unavailable"
    },
    {
      "attemptNo": 2,
      "startedAt": "2026-11-30T12:00:06Z",
      "durationMs": 45,
      "statusCode": 200,
      "error": null,
      "responseSnippet": "ok"
    }
  ]
}
```

### `POST /v1/deliveries/{id}/replay`
`202 Accepted`: `{ "deliveryId": "<новая delivery>", "replayOf": "<исходная>" }`.
`409 Conflict`, если исходная delivery ещё не завершена.
`403 Forbidden`, если endpoint в статусе `disabled`.
`404 Not Found`, если delivery или endpoint не найдены (включая мягко удалённый endpoint).

## 7. Формат вебхука (то, что получает Receiver)

`POST {endpoint.url}`

Заголовки:

| Заголовок | Значение |
|---|---|
| `Content-Type` | `application/json` |
| `User-Agent` | `HookRelay/1.0` |
| `HookRelay-Id` | id delivery; **стабилен между ретраями** — используйте для дедупликации |
| `HookRelay-Event-Id` | id события |
| `HookRelay-Timestamp` | unix-время в секундах; обновляется на каждой попытке |
| `HookRelay-Attempt` | номер попытки (с 1) |
| `HookRelay-Signature` | `v1=<hex>`; при ротации секрета — несколько значений через пробел |
| `traceparent` | (S) W3C Trace Context |

Тело (компактный JSON):
```json
{
  "id": "0194f2c8-…",
  "type": "order.created",
  "createdAt": "2026-11-30T12:00:00Z",
  "data": { "orderId": 1234, "total": 99.90 }
}
```
Здесь `id` — id **события**.

Ответ получателя: любой `2xx` — успех. Всё остальное — повтор по расписанию. Отвечайте быстро (до 10 с) и обрабатывайте событие асинхронно.

### Подпись

1. Секрет endpoint'а имеет вид `whsec_<base64>`. Ключ HMAC — байты, полученные декодированием base64-части.
2. Подписываемая строка: `{HookRelay-Id}.{HookRelay-Timestamp}.{сырое тело запроса}` (UTF-8, тело — ровно те байты, что пришли).
3. `signature = hex(HMAC_SHA256(key, подписываемая_строка))`, в заголовке: `v1=<signature>`.
4. Получатель обязан: пересчитать подпись, сравнить в постоянном времени, проверить, что `|now − timestamp| ≤ 5 минут`.

Пример проверки (в проекте это делает `HookRelay.Verification`):

```csharp
using System.Security.Cryptography;
using System.Text;

static bool Verify(string secret, string id, string timestamp, string body, string signatureHeader)
{
    if (!long.TryParse(timestamp, out var ts) ||
        Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - ts) > 300)
        return false;

    var key = Convert.FromBase64String(secret["whsec_".Length..]);
    var expected = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{id}.{timestamp}.{body}"));

    foreach (var part in signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries))
    {
        if (!part.StartsWith("v1=", StringComparison.Ordinal)) continue;
        try
        {
            var candidate = Convert.FromHexString(part["v1=".Length..]);
            if (CryptographicOperations.FixedTimeEquals(expected, candidate)) return true;
        }
        catch (FormatException) { /* некорректный hex — пропускаем */ }
    }
    return false;
}
```

## 8. Служебные эндпоинты

| Путь | Описание |
|---|---|
| `GET /health/live` | Процесс жив, без обращения к БД |
| `GET /health/ready` | Готовность: проверка соединения с БД |
| `GET /openapi/v1.json` | Спецификация OpenAPI |
| `GET /scalar` | UI документации (только Development) |
