using Microsoft.AspNetCore.Mvc.Testing;

namespace HookRelay.IntegrationTests;

/// <summary>
/// Test host for the Api. Telemetry export is switched off through the standard OTEL_SDK_DISABLED
/// variable so that tests never send traces to a developer's local Grafana.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    static ApiFactory()
    {
        Environment.SetEnvironmentVariable("OTEL_SDK_DISABLED", "true");
    }
}

