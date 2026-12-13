using System.Net;
using System.Net.Sockets;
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

    private readonly int _unreachablePort = AllocateUnusedLoopbackPort();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseSetting("OpenTelemetry:EnableOtlpExporter", "false");
        builder.UseSetting(
            "Database:ConnectionString",
            $"Host=127.0.0.1;Port={_unreachablePort};Database=hookrelay_stub;Username=hookrelay;Password=hookrelay;Timeout=1;Command Timeout=1");
        builder.UseSetting("Database:AutoMigrate", "false");
        builder.UseSetting("Admin:ApiKey", DefaultAdminKey);
    }

    private static int AllocateUnusedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
