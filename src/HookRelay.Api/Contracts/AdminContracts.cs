namespace HookRelay.Api.Contracts;

public sealed record CreateTenantRequest(string? Name);

public sealed record CreatedTenantApiKeyDto(Guid Id, string Prefix, string Secret);

public sealed record CreateTenantResponse(Guid Id, string Name, CreatedTenantApiKeyDto ApiKey);

