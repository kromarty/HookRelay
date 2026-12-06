using HookRelay.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HookRelay.Infrastructure.Persistence;

internal sealed class HookRelayDbContextFactory : IDesignTimeDbContextFactory<HookRelayDbContext>
{
    public HookRelayDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<HookRelayDbContext>();
        optionsBuilder
            .UseNpgsql("Host=localhost;Port=5432;Database=hookrelay;Username=hookrelay;Password=hookrelay_dev")
            .UseSnakeCaseNamingConvention();

        return new HookRelayDbContext(optionsBuilder.Options);
    }
}

