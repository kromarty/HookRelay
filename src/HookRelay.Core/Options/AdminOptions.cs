using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class AdminOptions
{
    public const string SectionName = "Admin";

    [Required]
    public string ApiKey { get; set; } = string.Empty;
}

