namespace HookRelay.SampleReceiver;

internal static class Program
{
    private static async Task Main(string[] args)
    {
        var builder = SampleReceiverApp.CreateBuilder(args);
        var app = builder.Build();

        app.MapEndpoints();

        await app.RunAsync();
    }
}
