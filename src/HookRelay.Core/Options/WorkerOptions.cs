using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    [Range(1, 3600)]
    public int HeartbeatIntervalSeconds { get; set; } = 10;
}

