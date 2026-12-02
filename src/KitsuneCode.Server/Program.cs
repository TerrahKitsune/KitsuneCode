using KitsuneCode.Core.Agent;
using KitsuneCode.Core.Config;
using KitsuneCode.Core.Control;
using KitsuneCode.Core.Storage;
using KitsuneCode.Server;
using KitsuneCode.Server.Endpoints;
using KitsuneCode.Server.Security;
using KitsuneCode.Storage.Sqlite;

ServerOptions options;
try
{
    options = ServerOptions.Parse(args);
}
catch (ServerUsageException e)
{
    Console.Error.WriteLine($"kc-server: {e.Message}");
    Console.Error.WriteLine(ServerOptions.Usage);
    return ExitCode.Usage;
}
catch (SecretException e)
{
    Console.Error.WriteLine($"kc-server: {e.Message}");
    return ExitCode.Failure;
}

// No command line or environment URLs reach the host: it listens only where --listen says.
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(options.Listen));

builder.Services.AddProblemDetails();
builder.Services.AddHttpLogging();
builder.Services.AddHostFiltering(hosts => hosts.AllowedHosts = options.AllowedHosts);
if (options.ApiKey is { } apiKey)
{
    builder.Services.AddApiKeyAuthentication(apiKey);
}

builder.Services.AddSingleton(KitsunePaths.FromEnvironment());
builder.Services.AddSingleton<ISessionStore>(services => new SqliteSessionStore(services.GetRequiredService<KitsunePaths>().Database));
builder.Services.AddSingleton<SessionControl>();

var app = builder.Build();

app.UseExceptionHandler();
app.UseHttpLogging();
app.UseHostFiltering();
app.UseMiddleware<OriginCheck>();
app.UseMiddleware<JsonBodyCheck>();
if (options.ApiKey is not null)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

app.MapSessionEndpoints();

foreach (string line in options.StartupLines())
{
    Console.Error.WriteLine(line);
}

await app.RunAsync();
return ExitCode.Ok;
