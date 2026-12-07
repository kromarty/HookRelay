using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HookRelay.Verification;

public static class WebhookSigner
{
    public static string Sign(
        string secret,
        string deliveryId,
        long timestamp,
        string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Sign(secret, deliveryId, timestamp, Encoding.UTF8.GetBytes(body));
    }

    public static string Sign(
        string secret,
        string deliveryId,
        long timestamp,
        ReadOnlySpan<byte> body)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);

        var key = DecodeSecretKey(secret);
        return ComputeSignatureToken(key, deliveryId, timestamp, body);
    }

    public static string Sign(
        IEnumerable<string> secrets,
        string deliveryId,
        long timestamp,
        string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        return Sign(secrets, deliveryId, timestamp, Encoding.UTF8.GetBytes(body));
    }

    public static string Sign(
        IEnumerable<string> secrets,
        string deliveryId,
        long timestamp,
        ReadOnlySpan<byte> body)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);

        List<string>? tokens = null;

        foreach (var secret in secrets)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(secret);
            var key = DecodeSecretKey(secret);
            tokens ??= [];
            tokens.Add(ComputeSignatureToken(key, deliveryId, timestamp, body));
        }

        if (tokens is null || tokens.Count == 0)
        {
            throw new ArgumentException("At least one signing secret is required.", nameof(secrets));
        }

        return string.Join(' ', tokens);
    }

    public static bool IsValidSecret(string? secret) => TryDecodeSecretKey(secret, out _);

    internal static bool TryDecodeSecretKey(string? secret, out byte[] key)
    {
        key = [];
        if (string.IsNullOrWhiteSpace(secret) ||
            !secret.StartsWith(HookRelayHeaders.SecretPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var base64Part = secret.AsSpan(HookRelayHeaders.SecretPrefix.Length);
        if (base64Part.IsEmpty)
        {
            return false;
        }

        try
        {
            key = Convert.FromBase64String(base64Part.ToString());
            return key.Length > 0;
        }
        catch (FormatException)
        {
            key = [];
            return false;
        }
    }

    internal static byte[] BuildSignedPayload(
        string deliveryId,
        string timestampText,
        ReadOnlySpan<byte> body)
    {
        var prefix = string.Concat(deliveryId, ".", timestampText, ".");
        var prefixByteCount = Encoding.UTF8.GetByteCount(prefix);
        var payload = new byte[prefixByteCount + body.Length];

        Encoding.UTF8.GetBytes(prefix, payload);
        body.CopyTo(payload.AsSpan(prefixByteCount));

        return payload;
    }

    private static byte[] DecodeSecretKey(string secret)
    {
        if (!TryDecodeSecretKey(secret, out var key))
        {
            throw new ArgumentException(
                $"Signing secret must start with '{HookRelayHeaders.SecretPrefix}' followed by valid non-empty Base64 bytes.",
                nameof(secret));
        }

        return key;
    }

    private static string ComputeSignatureToken(
        byte[] key,
        string deliveryId,
        long timestamp,
        ReadOnlySpan<byte> body)
    {
        var timestampText = timestamp.ToString(CultureInfo.InvariantCulture);
        var payload = BuildSignedPayload(deliveryId, timestampText, body);
        var hash = HMACSHA256.HashData(key, payload);
        return string.Concat(HookRelayHeaders.SignatureVersionPrefix, Convert.ToHexStringLower(hash));
    }
}

