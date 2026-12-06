using System.Security.Claims;

namespace HookRelay.Api.Auth;

internal static class HookRelayClaimTypes
{
    public const string TenantId = "hookrelay:tenant_id";
    public const string ApiKeyId = "hookrelay:api_key_id";
    public const string KeyPrefix = "hookrelay:key_prefix";
}

internal static class TenantContextExtensions
{
    public static Guid GetTenantId(this ClaimsPrincipal principal)
    {
        var value = principal.FindFirstValue(HookRelayClaimTypes.TenantId);
        return Guid.TryParse(value, out var id)
            ? id
            : throw new InvalidOperationException("Authenticated principal is missing tenant_id claim.");
    }
}

