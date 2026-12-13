using HookRelay.Core.Delivery;
using HookRelay.Core.Options;
using HookRelay.Core.Security;
using HookRelay.Infrastructure.Deliveries;
using HookRelay.Infrastructure.Observability;
using HookRelay.Infrastructure.Persistence;
using HookRelay.Infrastructure.Security;
using HookRelay.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HookRelay.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddHookRelayInfrastructure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddDbContext<HookRelayDbContext>((sp, options) =>
        {
            var dbOptions = sp.GetRequiredService<IOptions<DatabaseOptions>>().Value;
            options
                .UseNpgsql(dbOptions.ConnectionString)
                .UseSnakeCaseNamingConvention();
        });

        services.AddSingleton<IHostResolver, DnsHostResolver>();
        services.AddSingleton<EndpointUrlValidator>();
        services.AddSingleton<EndpointSecretProtector>();
        services.AddSingleton<SsrfConnectGuard>();
        services.AddSingleton<IRandomSource, SystemRandomSource>();
        services.AddSingleton<BackoffCalculator>();
        services.AddSingleton<DatabaseConnectivityProbe>();
        services.AddSingleton<QueueMetricsSnapshot>();

        services.AddHttpClient(WebhookSender.HttpClientName, client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
        }).ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = sp.GetRequiredService<SsrfConnectGuard>().ConnectAsync
        });

        services.AddScoped<TenantService>();
        services.AddScoped<ApiKeyService>();
        services.AddScoped<EndpointService>();
        services.AddScoped<EventService>();
        services.AddScoped<DeliveryQueryService>();
        services.AddScoped<DeliveryReplayService>();
        services.AddScoped<DeliveryClaimer>();
        services.AddScoped<DeliveryResultWriter>();
        services.AddScoped<WebhookSender>();
        services.AddScoped<RetentionCleanupService>();

        return services;
    }
}
