using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace HookRelay.IntegrationTests;

/// <summary>
/// Lightweight test host for Api endpoints that do not require a live database container.
/// Network OTLP export and automatic EF migrations are turned off via configuration while keeping
/// the OpenTelemetry SDK pipeline and Options validation active.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string DefaultAdminKey = "test-admin-key-for-integration-tests";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseSetting("OpenTelemetry:EnableOtlpExporter", "false");
        builder.UseSetting("Database:ConnectionString", "Host=localhost;Port=5432;Database=hookrelay_stub;Username=hookrelay;Password=hookrelay");
        builder.UseSetting("Database:AutoMigrate", "false");
        builder.UseSetting("Admin:ApiKey", DefaultAdminKey);
    }
}
