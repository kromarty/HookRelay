namespace HookRelay.Api.Contracts;

public sealed record CreateApiKeyRequest(string? Name);

public sealed record CreateApiKeyResponse(
    Guid Id,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAt,
    string Secret);

public sealed record ApiKeyItemResponse(
    Guid Id,
    string Name,
    string Prefix,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastUsedAt);

