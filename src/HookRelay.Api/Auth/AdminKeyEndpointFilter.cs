using System.Security.Cryptography;
using System.Text;
using HookRelay.Api.Endpoints;
using HookRelay.Core.Options;
using Microsoft.Extensions.Options;

namespace HookRelay.Api.Auth;

public sealed class AdminKeyEndpointFilter : IEndpointFilter
{
    public const string HeaderName = "X-Admin-Key";

    private readonly IOptions<AdminOptions> _adminOptions;

    public AdminKeyEndpointFilter(IOptions<AdminOptions> adminOptions)
    {
        ArgumentNullException.ThrowIfNull(adminOptions);
        _adminOptions = adminOptions;
    }

    public async ValueTask<object?> InvokeAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var configuredKey = _adminOptions.Value.ApiKey;
        var hasHeader = context.HttpContext.Request.Headers.TryGetValue(HeaderName, out var values) && values.Count == 1;
        var candidateKey = hasHeader ? (values[0] ?? string.Empty) : string.Empty;

        if (!VerifyConstantTime(configuredKey, candidateKey) || !hasHeader)
        {
            return ProblemResults.Unauthorized("A valid X-Admin-Key header is required.");
        }

        return await next(context);
    }

    private static bool VerifyConstantTime(string expected, string candidate)
    {
        Span<byte> expectedHash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> candidateHash = stackalloc byte[SHA256.HashSizeInBytes];

        SHA256.HashData(Encoding.UTF8.GetBytes(expected), expectedHash);
        SHA256.HashData(Encoding.UTF8.GetBytes(candidate), candidateHash);

        return CryptographicOperations.FixedTimeEquals(expectedHash, candidateHash)
            && expected.Length == candidate.Length;
    }
}

