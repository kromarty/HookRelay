using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class WorkerOptions : IValidatableObject
{
    public const string SectionName = "Worker";

    [Range(1, 3600)]
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    [Range(10, 60_000)]
    public int ClaimPollIntervalMilliseconds { get; set; } = 500;

    [Range(1, 300)]
    public int DatabaseReadyRetrySeconds { get; set; } = 2;

    [Range(50, 60_000)]
    public int ProbePollIntervalMilliseconds { get; set; } = 5000;

    [Range(1, 300)]
    public int ShutdownDrainTimeoutSeconds { get; set; } = 30;

    [Range(1, 3600)]
    public int QueueMetricsIntervalSeconds { get; set; } = 10;

    public string? HealthUrl { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrEmpty(HealthUrl))
        {
            yield break;
        }

        if (string.IsNullOrWhiteSpace(HealthUrl))
        {
            yield return new ValidationResult(
                "HealthUrl must be an absolute http or https URL when configured.",
                [nameof(HealthUrl)]);
            yield break;
        }

        var normalized = NormalizeWildcardHost(HealthUrl.Trim());
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            yield return new ValidationResult(
                "HealthUrl must be an absolute http or https base URL (for example http://+:8081).",
                [nameof(HealthUrl)]);
        }
    }

    private static string NormalizeWildcardHost(string url)
    {
        if (url.Contains("://+", StringComparison.Ordinal))
        {
            return url.Replace("://+", "://localhost", StringComparison.Ordinal);
        }

        if (url.Contains("://*", StringComparison.Ordinal))
        {
            return url.Replace("://*", "://localhost", StringComparison.Ordinal);
        }

        return url;
    }
}

