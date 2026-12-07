using System.ComponentModel.DataAnnotations;
using HookRelay.Verification;

namespace HookRelay.SampleReceiver;

public sealed class SampleReceiverOptions : IValidatableObject
{
    public const string SectionName = "SampleReceiver";

    public string? SigningSecret { get; set; }

    public bool AllowUnsigned { get; set; }

    [Range(1, 3600)]
    public int TimestampToleranceSeconds { get; set; } = 300;

    [Range(0.0, 1.0)]
    public double FailureRate { get; set; }

    [Range(0.0, 1.0)]
    public double TimeoutRate { get; set; }

    [Range(0, 120_000)]
    public int TimeoutDelayMilliseconds { get; set; } = 15_000;

    [Range(0, 60_000)]
    public int FixedDelayMilliseconds { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (FailureRate + TimeoutRate > 1.0 + 1e-9)
        {
            yield return new ValidationResult(
                "FailureRate + TimeoutRate must not exceed 1.0.",
                [nameof(FailureRate), nameof(TimeoutRate)]);
        }

        if (!string.IsNullOrWhiteSpace(SigningSecret))
        {
            if (!WebhookSigner.IsValidSecret(SigningSecret))
            {
                yield return new ValidationResult(
                    "SigningSecret must start with 'whsec_' followed by valid non-empty Base64 bytes.",
                    [nameof(SigningSecret)]);
            }
        }
        else if (!AllowUnsigned)
        {
            yield return new ValidationResult(
                "SigningSecret is required unless AllowUnsigned is true.",
                [nameof(SigningSecret), nameof(AllowUnsigned)]);
        }
    }
}
