# 1. Создать tenant и получить apiKey
$t = Invoke-RestMethod -Method Post http://localhost:5281/admin/tenants `
  -Headers @{ "X-Admin-Key" = "dev-admin-key-change-me" } `
  -ContentType "application/json" `
  -Body '{"name":"Acme Inc."}'
$h = @{ "Authorization" = "Bearer $($t.apiKey.secret)" }

# 2. Создать endpoint (подписка на order.*)
$ep = Invoke-RestMethod -Method Post http://localhost:5281/v1/endpoints `
  -Headers $h -ContentType "application/json" `
  -Body '{"url":"https://example.com/hooks/orders","description":"Order service","eventTypes":["order.created","order.*"],"maxConcurrency":8}'

# 3. Отправить событие с Idempotency-Key (202 Accepted)
$ev1 = Invoke-WebRequest -Method Post http://localhost:5281/v1/events `
  -Headers ($h + @{ "Idempotency-Key" = "order-1234-created" }) `
  -ContentType "application/json" `
  -Body '{"eventType":"order.created","payload":{"orderId":1234,"total":99.90}}'
$ev1.StatusCode; $ev1.Content

# 4. Повтор с тем же Idempotency-Key (200 OK + Idempotent-Replayed: true)
$ev2 = Invoke-WebRequest -Method Post http://localhost:5281/v1/events `
  -Headers ($h + @{ "Idempotency-Key" = "order-1234-created" }) `
  -ContentType "application/json" `
  -Body '{"eventType":"order.created","payload":{"orderId":1234,"total":99.90}}'
$ev2.StatusCode; $ev2.Headers["Idempotent-Replayed"]; $ev2.Content

# 5. Список и детали события
$evId = ($ev1.Content | ConvertFrom-Json).eventId
Invoke-RestMethod -Method Get "http://localhost:5281/v1/events?limit=50&eventType=order.created" -Headers $h | ConvertTo-Json -Depth 5
Invoke-RestMethod -Method Get "http://localhost:5281/v1/events/$evId" -Headers $h | ConvertTo-Json -Depth 5