namespace HookRelay.Worker;

// Explicit namespaced entry point prevents a global Program type collision with HookRelay.Api in integration tests (ADR-0005).
internal static class Program
{
    private static async Task Main(string[] args)
    {
        using var host = WorkerHost.CreateBuilder(args).Build();
        await host.RunAsync();
    }
}
