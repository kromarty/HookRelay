using HookRelay.Core.Options;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HookRelay.Infrastructure.Security;

public static partial class DataProtectionExtensions
{
    public static IServiceCollection AddHookRelayDataProtection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddDataProtection()
            .SetApplicationName("HookRelay");

        services.AddSingleton<IConfigureOptions<KeyManagementOptions>, DataProtectionKeyManagementSetup>();
        services.AddHostedService<DataProtectionKeysPathWarningHostedService>();
        return services;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "DataProtection:KeysPath is not configured in {EnvironmentName}; keys will be stored in the local profile and may not persist across container restarts")]
    private static partial void LogMissingKeysPath(ILogger logger, string environmentName);

    private sealed class DataProtectionKeyManagementSetup : IConfigureOptions<KeyManagementOptions>
    {
        private readonly IOptions<DataProtectionKeysOptions> _options;
        private readonly ILoggerFactory _loggerFactory;

        public DataProtectionKeyManagementSetup(
            IOptions<DataProtectionKeysOptions> options,
            ILoggerFactory loggerFactory)
        {
            _options = options;
            _loggerFactory = loggerFactory;
        }

        public void Configure(KeyManagementOptions options)
        {
            var keysPath = _options.Value.KeysPath;
            if (string.IsNullOrWhiteSpace(keysPath))
            {
                return;
            }

            var directory = new DirectoryInfo(keysPath.Trim());
            directory.Create();
            options.XmlRepository = new FileSystemXmlRepository(directory, _loggerFactory);
        }
    }

    private sealed class DataProtectionKeysPathWarningHostedService : IHostedService
    {
        private readonly IOptions<DataProtectionKeysOptions> _options;
        private readonly IHostEnvironment _environment;
        private readonly ILogger<DataProtectionKeysPathWarningHostedService> _logger;

        public DataProtectionKeysPathWarningHostedService(
            IOptions<DataProtectionKeysOptions> options,
            IHostEnvironment environment,
            ILogger<DataProtectionKeysPathWarningHostedService> logger)
        {
            _options = options;
            _environment = environment;
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(_options.Value.KeysPath) && !_environment.IsDevelopment())
            {
                LogMissingKeysPath(_logger, _environment.EnvironmentName);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
