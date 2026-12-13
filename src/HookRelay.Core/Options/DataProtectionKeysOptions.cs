using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class DataProtectionKeysOptions : IValidatableObject
{
    public const string SectionName = "DataProtection";

    public string? KeysPath { get; set; }

    public bool RequireKeysPath { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrEmpty(KeysPath))
        {
            if (RequireKeysPath)
            {
                yield return new ValidationResult(
                    "KeysPath is required when DataProtection:RequireKeysPath is enabled.",
                    [nameof(KeysPath)]);
            }

            yield break;
        }

        if (string.IsNullOrWhiteSpace(KeysPath)
            || KeysPath.Contains('\0', StringComparison.Ordinal)
            || KeysPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            yield return new ValidationResult(
                "KeysPath must be a valid directory path when configured.",
                [nameof(KeysPath)]);
        }
    }
}
