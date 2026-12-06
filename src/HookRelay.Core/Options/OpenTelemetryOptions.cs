using System.ComponentModel.DataAnnotations;

namespace HookRelay.Core.Options;

public sealed class OpenTelemetryOptions
{
    public const string SectionName = "OpenTelemetry";

    [Required]
    public string ServiceName { get; set; } = "HookRelay";

    [Required]
    [HttpUrl]
    public string OtlpEndpoint { get; set; } = "http://localhost:4317";

    public bool EnableOtlpExporter { get; set; } = true;
}

