using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class RetentionOptions
{
    public const string SectionName = "Retention";

    [Range(1, 3650)]
    public int Days { get; set; } = 30;

    [Range(1, 100_000)]
    public int BatchSize { get; set; } = 1000;

    [Range(1, 10_080)]
    public int IntervalMinutes { get; set; } = 60;
}

