using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HookRelay.Verification;

public static class WebhookVerifier
{
    public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

    public static bool Verify(
        string? secret,
        string? deliveryId,
        string? timestamp,
        string? body,
        string? signatureHeader,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null)
    {
        if (body is null)
        {
            return false;
        }

        return Verify(
            secret,
            deliveryId,
            timestamp,
            Encoding.UTF8.GetBytes(body),
            signatureHeader,
            tolerance,
            timeProvider);
    }

    public static bool Verify(
        string? secret,
        string? deliveryId,
        string? timestamp,
        ReadOnlySpan<byte> body,
        string? signatureHeader,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return false;
        }

        return Verify([secret], deliveryId, timestamp, body, signatureHeader, tolerance, timeProvider);
    }

    public static bool Verify(
        IEnumerable<string>? secrets,
        string? deliveryId,
        string? timestamp,
        string? body,
        string? signatureHeader,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null)
    {
        if (body is null)
        {
            return false;
        }

        return Verify(
            secrets,
            deliveryId,
            timestamp,
            Encoding.UTF8.GetBytes(body),
            signatureHeader,
            tolerance,
            timeProvider);
    }

    public static bool Verify(
        IEnumerable<string>? secrets,
        string? deliveryId,
        string? timestamp,
        ReadOnlySpan<byte> body,
        string? signatureHeader,
        TimeSpan? tolerance = null,
        TimeProvider? timeProvider = null)
    {
        if (secrets is null ||
            string.IsNullOrWhiteSpace(deliveryId) ||
            string.IsNullOrWhiteSpace(timestamp) ||
            string.IsNullOrWhiteSpace(signatureHeader))
        {
            return false;
        }

        if (!long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts))
        {
            return false;
        }

        var effectiveTolerance = tolerance ?? DefaultTolerance;
        if (effectiveTolerance < TimeSpan.Zero)
        {
            return false;
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        if (!IsWithinTolerance(now, ts, effectiveTolerance))
        {
            return false;
        }

        var candidates = ParseCandidateSignatures(signatureHeader);
        if (candidates.Count == 0)
        {
            return false;
        }

        var signedPayload = WebhookSigner.BuildSignedPayload(deliveryId, timestamp, body);

        foreach (var secret in secrets)
        {
            if (!WebhookSigner.TryDecodeSecretKey(secret, out var key))
            {
                continue;
            }

            var expected = HMACSHA256.HashData(key, signedPayload);
            foreach (var candidate in candidates)
            {
                if (candidate.Length == expected.Length &&
                    CryptographicOperations.FixedTimeEquals(expected, candidate))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsWithinTolerance(long nowSeconds, long timestampSeconds, TimeSpan tolerance)
    {
        var toleranceSeconds = (long)Math.Floor(tolerance.TotalSeconds);
        var diff = nowSeconds >= timestampSeconds
            ? (ulong)(nowSeconds - timestampSeconds)
            : (ulong)(timestampSeconds - nowSeconds);

        return diff <= (ulong)toleranceSeconds;
    }

    private static List<byte[]> ParseCandidateSignatures(string signatureHeader)
    {
        var candidates = new List<byte[]>();
        var parts = signatureHeader.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        foreach (var part in parts)
        {
            if (!part.StartsWith(HookRelayHeaders.SignatureVersionPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var hexPart = part.AsSpan(HookRelayHeaders.SignatureVersionPrefix.Length);
            if (hexPart.Length != 64)
            {
                continue;
            }

            try
            {
                candidates.Add(Convert.FromHexString(hexPart));
            }
            catch (FormatException)
            {
                // Ignore malformed hex entries so a valid signature alongside garbage still verifies.
            }
        }

        return candidates;
    }
}

