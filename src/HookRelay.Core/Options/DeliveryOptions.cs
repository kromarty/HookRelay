using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class DeliveryOptions : IValidatableObject
{
    public const string SectionName = "Delivery";

    [Range(1, 300)]
    public int RequestTimeoutSeconds { get; set; } = 10;

    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 8;

    [Range(0.05, 3600.0)]
    public double BackoffBaseSeconds { get; set; } = 5.0;

    [Range(1.0, 100.0)]
    public double BackoffFactor { get; set; } = 3.0;

    [Range(0.05, 86400.0)]
    public double BackoffCapSeconds { get; set; } = 3600.0;

    [Range(0.0, 1.0)]
    public double BackoffJitter { get; set; } = 0.2;

    [Range(5, 3600)]
    public int LeaseSeconds { get; set; } = 60;

    [Range(1, 1000)]
    public int ClaimBatchSize { get; set; } = 50;

    [Range(1, 1024)]
    public int SenderConcurrency { get; set; } = 32;

    [Range(64, 1024)]
    public int ResponseSnippetBytes { get; set; } = 1024;

    [Range(1024, 10_485_760)]
    public int MaxPayloadBytes { get; set; } = 262_144;

    [Range(1, 100_000)]
    public int MaxBulkReplayCount { get; set; } = 1000;

    public bool AllowHttp { get; set; }

    public bool AllowPrivateNetworks { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (LeaseSeconds <= RequestTimeoutSeconds)
        {
            yield return new ValidationResult(
                "LeaseSeconds must be strictly greater than RequestTimeoutSeconds.",
                [nameof(LeaseSeconds), nameof(RequestTimeoutSeconds)]);
        }

        if (BackoffCapSeconds < BackoffBaseSeconds)
        {
            yield return new ValidationResult(
                "BackoffCapSeconds must be greater than or equal to BackoffBaseSeconds.",
                [nameof(BackoffCapSeconds), nameof(BackoffBaseSeconds)]);
        }
    }
}

