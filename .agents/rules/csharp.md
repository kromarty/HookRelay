---
trigger: glob
description: C# conventions for HookRelay source files
globs: "**/*.cs"
---

# C# conventions for HookRelay

- File-scoped namespaces, `using` directives outside the namespace, `System.*` first.
- Private fields: `_camelCase`. Public members and types: `PascalCase`. Interfaces: `IName`. Async methods end with `Async`.
- Classes are `sealed` by default. Prefer `record` for immutable DTOs and value-like types. Use `required` and `init` for mandatory properties.
- Public async methods accept a `CancellationToken` as the last parameter and pass it through.
- Prefer `ArgumentNullException.ThrowIfNull` and `ArgumentOutOfRangeException.ThrowIfNegative` style guards at public boundaries.
- Use `TimeProvider` for time. Do not call `DateTime.UtcNow`, `DateTimeOffset.UtcNow` or `Random.Shared` in business logic.
- Logging uses message templates: `_logger.LogWarning("Delivery {DeliveryId} failed with {StatusCode}", id, code)`. Prefer `[LoggerMessage]` source generation on hot paths.
- Do not catch `Exception` without logging it and applying a clear policy (handle or rethrow).
- Do not use `.Result`, `.Wait()`, `GetAwaiter().GetResult()` or `async void`.
- Minimal API endpoints are grouped by resource in extension methods (`MapEndpoints`, `MapEvents`, ...); handlers stay thin and delegate to services.
- Return `Results.Problem`/`TypedResults` with Problem Details for errors; never leak exception messages to clients.
- Do not invent APIs from memory. If you are not sure a method, overload or package API exists in .NET 10 / EF Core 10, write it, build, and let the compiler confirm.
