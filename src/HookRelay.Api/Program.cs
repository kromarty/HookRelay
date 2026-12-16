using HookRelay.Api;

var builder = ApiHost.CreateBuilder(args);
var app = ApiHost.Build(builder);
await app.RunAsync();

public partial class Program;
