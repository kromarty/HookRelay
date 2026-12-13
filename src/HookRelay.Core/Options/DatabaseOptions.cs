using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    [Required]
    public string ConnectionString { get; set; } = string.Empty;

    public bool AutoMigrate { get; set; }

    [Range(1, 30)]
    public int HealthCheckTimeoutSeconds { get; set; } = 3;
}

