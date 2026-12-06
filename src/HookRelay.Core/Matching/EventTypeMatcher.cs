using System.Text.RegularExpressions;

namespace HookRelay.Core.Matching;

public static partial class EventTypeMatcher
{
    public const int MaxEventTypeLength = 100;

    public static bool IsValidEventType(string? eventType)
    {
        return !string.IsNullOrEmpty(eventType) && EventTypeRegex().IsMatch(eventType);
    }

    public static bool IsValidSubscriptionPattern(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > MaxEventTypeLength)
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefix = pattern[..^2];
            return prefix.Length > 0
                && !prefix.EndsWith('.')
                && EventTypeRegex().IsMatch(prefix);
        }

        return EventTypeRegex().IsMatch(pattern);
    }

    public static bool IsMatch(string pattern, string eventType)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(eventType);

        if (pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            var prefixWithDot = pattern.AsSpan(0, pattern.Length - 1);
            return eventType.Length > prefixWithDot.Length
                && eventType.AsSpan().StartsWith(prefixWithDot, StringComparison.Ordinal);
        }

        return string.Equals(pattern, eventType, StringComparison.Ordinal);
    }

    public static bool MatchesAny(IEnumerable<string> patterns, string eventType)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        ArgumentNullException.ThrowIfNull(eventType);

        foreach (var pattern in patterns)
        {
            if (IsMatch(pattern, eventType))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^[a-z0-9_.-]{1,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex EventTypeRegex();
}

