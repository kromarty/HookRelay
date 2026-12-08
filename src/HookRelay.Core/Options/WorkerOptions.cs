using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class WorkerOptions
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
}

