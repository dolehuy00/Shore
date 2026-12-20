using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Shore.Core.Platform;
using Shore.Engine;
using Shore.Engine.Hosting;
using Shore.Engine.Kestrel;
using Shore.Engine.Settings;
using Shore.Platform.Windows;
using Shore.Server;

// The group server (docs/23-group-server.md §5), run by the MSI with SERVER_MODE=1 as the service "ShoreServer".
// Started by hand it runs in the console until Ctrl+C:
//   Shore.Server.exe [--data <folder>]      default folder %ProgramData%\Shore\Server

const string ServiceName = "ShoreServer";

int dataAt = Array.FindIndex(args, a => a.Equals("--data", StringComparison.OrdinalIgnoreCase));
string data = dataAt >= 0 && dataAt + 1 < args.Length ? Path.GetFullPath(args[dataAt + 1]) : ServerFolder.Default;
ServerFolder.CreatePrivate(data);
var paths = new AppPaths(data, Path.Combine(data, "files"));
paths.EnsureCreated();

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .WriteTo.File(
        Path.Combine(paths.LogsDirectory, "shore-server-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30,
        formatProvider: CultureInfo.InvariantCulture,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

try
{
    Log.Information("Shore group server {Version} starting, data in {Data}", LocalDevice.AppVersion, data);
    // What members see until IT names it otherwise in its settings.json.
    SettingsService.DefaultDisplayName = $"Shore Server · {Environment.MachineName}";

    HostApplicationBuilder builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
    {
        Args = args,
        ContentRootPath = AppContext.BaseDirectory,
        DisableDefaults = true,
    });
    builder.Services.AddWindowsService(options => options.ServiceName = ServiceName);
    builder.Services.AddSerilog();
    builder.Services.AddSingleton(new EngineOptions { IsGroupServer = true });
    // The key of the account the server runs as; policies as for the app; audit to the Application log.
    builder.Services.AddSingleton<ISecretProtector>(new DpapiSecretProtector());
    builder.Services.AddSingleton<IPolicyProvider>(new ServerPolicy(new RegistryPolicyProvider()));
    builder.Services.AddSingleton<IAuditSink, EventLogAuditSink>();
    builder.Services.AddShoreEngine(paths);
    builder.Services.AddTransfers();
    builder.Services.AddPeerApi();
    builder.Services.AddKestrelPeerApi();
    builder.Services.AddMulticastDiscovery();

    using IHost host = builder.Build();
    await host.RunAsync();
    Log.Information("Shore group server stopped");
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Shore group server terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
