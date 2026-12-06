using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace HookRelay.Infrastructure.Security;

public sealed class EndpointSecretProtector
{
    public const string SecretPrefix = "whsec_";
    private const string ProtectorPurpose = "HookRelay.Endpoints.SigningSecret.v1";
    private const int SecretByteLength = 32;

    private readonly IDataProtector _protector;

    public EndpointSecretProtector(IDataProtectionProvider dataProtectionProvider)
    {
        ArgumentNullException.ThrowIfNull(dataProtectionProvider);
        _protector = dataProtectionProvider.CreateProtector(ProtectorPurpose);
    }

    public static string GeneratePlaintextSecret()
    {
        Span<byte> bytes = stackalloc byte[SecretByteLength];
        RandomNumberGenerator.Fill(bytes);
        return string.Concat(SecretPrefix, Convert.ToBase64String(bytes));
    }

    public string Protect(string plaintextSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(plaintextSecret);
        return _protector.Protect(plaintextSecret);
    }

    public string Unprotect(string protectedSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedSecret);
        return _protector.Unprotect(protectedSecret);
    }
}

