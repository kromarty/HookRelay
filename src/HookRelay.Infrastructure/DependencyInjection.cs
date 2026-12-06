using HookRelay.Core.Options;
using HookRelay.Core.Security;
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

        services.AddScoped<TenantService>();
        services.AddScoped<ApiKeyService>();
        services.AddScoped<EndpointService>();
        services.AddScoped<EventService>();

        return services;
    }
}
