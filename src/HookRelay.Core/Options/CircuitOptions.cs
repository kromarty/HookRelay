using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class CircuitOptions : IValidatableObject
{
    public const string SectionName = "Circuit";

    [Range(1, 1000)]
    public int FailureThreshold { get; set; } = 10;

    [Range(30, 86400)]
    public int CooldownSeconds { get; set; } = 300;

    [Range(30, 86400)]
    public int MaxCooldownSeconds { get; set; } = 3600;

    [Range(1, 100)]
    public int MaxTripsBeforeDisable { get; set; } = 5;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxCooldownSeconds < CooldownSeconds)
        {
            yield return new ValidationResult(
                "MaxCooldownSeconds must be greater than or equal to CooldownSeconds.",
                [nameof(MaxCooldownSeconds), nameof(CooldownSeconds)]);
        }
    }
}

