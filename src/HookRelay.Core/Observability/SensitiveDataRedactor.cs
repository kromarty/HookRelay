using System.Text.RegularExpressions;

namespace HookRelay.Core.Observability;

public static partial class SensitiveDataRedactor
{
    public const string RedactedValue = "[REDACTED]";

    private static readonly string[] _safePropertyNames =
    [
        "KeyPrefix",
        "ApiKeyId",
        "SignatureVerified",
        "PreviousSecretExpiresAt",
        "SecretRotated"
    ];

    private static readonly string[] _sensitivePropertyFragments =
    [
        "secret",
        "password",
        "apikey",
        "api_key",
        "adminkey",
        "admin_key",
        "authorization",
        "connectionstring",
        "connection_string",
        "signature",
        "privatekey",
        "private_key",
        "token"
    ];

    public static bool IsSensitivePropertyName(string propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        foreach (var safe in _safePropertyNames)
        {
            if (string.Equals(propertyName, safe, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var fragment in _sensitivePropertyFragments)
        {
            if (propertyName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var redacted = FullApiKeyRegex().Replace(value, RedactedValue);
        redacted = WebhookSecretRegex().Replace(redacted, RedactedValue);
        redacted = WebhookSignatureRegex().Replace(redacted, "v1=[REDACTED]");
        redacted = BearerTokenRegex().Replace(redacted, "Bearer [REDACTED]");
        redacted = ConnectionPasswordRegex().Replace(redacted, "$1=[REDACTED]");

        return redacted;
    }

    // Preserve 16-character hr_live_<8 chars> display prefixes while masking full keys.
    [GeneratedRegex(@"\bhr_live_[A-Za-z0-9_-]{9,}(?![A-Za-z0-9_-])", RegexOptions.CultureInvariant)]
    private static partial Regex FullApiKeyRegex();

    [GeneratedRegex(@"\bwhsec_[A-Za-z0-9+/=_-]{6,}(?![A-Za-z0-9+/=_-])", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookSecretRegex();

    [GeneratedRegex(@"\bv1=[0-9a-fA-F]{64}\b", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookSignatureRegex();

    [GeneratedRegex(@"\bBearer\s+[^\s,;""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"\b(Password|Pwd)\s*=\s*(?:""(?:[^""\\]|\\.|"""")*(?:""|$)|'(?:[^']|'')*(?:'|$)|[^;\s""']+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionPasswordRegex();
}

