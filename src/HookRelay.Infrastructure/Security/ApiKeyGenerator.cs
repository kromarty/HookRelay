using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace HookRelay.Infrastructure.Security;

public readonly record struct GeneratedApiKey(string Secret, string Prefix, string Hash);

public static class ApiKeyGenerator
{
    public const string KeyHeaderPrefix = "hr_live_";
    public const int DisplayPrefixLength = 16;
    private const int RandomByteLength = 32;

    public static GeneratedApiKey Generate()
    {
        Span<byte> randomBytes = stackalloc byte[RandomByteLength];
        RandomNumberGenerator.Fill(randomBytes);

        var secret = string.Concat(KeyHeaderPrefix, Base64Url.EncodeToString(randomBytes));
        var prefix = secret[..DisplayPrefixLength];
        var hash = ComputeSha256Hex(secret);

        return new GeneratedApiKey(secret, prefix, hash);
    }

    public static string ComputeSha256Hex(string secret)
    {
        ArgumentNullException.ThrowIfNull(secret);

        Span<byte> hashBytes = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(secret), hashBytes);
        return Convert.ToHexStringLower(hashBytes);
    }

    public static bool VerifyHashFixedTime(string storedHexHash, string candidateHexHash)
    {
        ArgumentNullException.ThrowIfNull(storedHexHash);
        ArgumentNullException.ThrowIfNull(candidateHexHash);

        if (storedHexHash.Length != SHA256.HashSizeInBytes * 2 ||
            candidateHexHash.Length != SHA256.HashSizeInBytes * 2)
        {
            return false;
        }

        Span<byte> storedBytes = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> candidateBytes = stackalloc byte[SHA256.HashSizeInBytes];

        if (Convert.FromHexString(storedHexHash, storedBytes, out _, out _) != System.Buffers.OperationStatus.Done ||
            Convert.FromHexString(candidateHexHash, candidateBytes, out _, out _) != System.Buffers.OperationStatus.Done)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(storedBytes, candidateBytes);
    }
}

