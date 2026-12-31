using System.Net;
using HomeAssistantMCPSharp.Configuration;
using HomeAssistantMCPSharp.Hosting;
using HomeAssistantMCPSharp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using Serilog;

namespace HomeAssistantMCPSharp;

public static class Program
{
    public static int Main(string[] args)
    {
        // When running as a Windows Service the working directory is
        // C:\Windows\System32, so resolve config and logs relative to the exe.
        var contentRoot = GetContentRoot();
        var isService = WindowsServiceHelpers.IsWindowsService();
        if (!isService)
        {
            McpSharpIcon.ApplyConsoleWindowIcon();
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(contentRoot, "logs", "hamcp-bootstrap-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                shared: true)
            .CreateBootstrapLogger();

        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = contentRoot,
            });

            builder.Configuration
                .SetBasePath(contentRoot)
                .AddJsonFile(ResolveConfigFile(contentRoot, "appsettings.json"), optional: true, reloadOnChange: true)
                .AddJsonFile(ResolveConfigFile(contentRoot, $"appsettings.{builder.Environment.EnvironmentName}.json"), optional: true, reloadOnChange: true)
                .AddJsonFile(ResolveConfigFile(contentRoot, "appsettings.Local.json"), optional: true, reloadOnChange: true)
                .AddJsonFile(ResolveConfigFile(contentRoot, "HomeAssistantMCPSharp.json"), optional: true, reloadOnChange: true)
                .AddJsonFile(ResolveConfigFile(contentRoot, $"HomeAssistantMCPSharp.{builder.Environment.EnvironmentName}.json"), optional: true, reloadOnChange: true)
                .AddJsonFile(ResolveConfigFile(contentRoot, "HomeAssistantMCPSharp.Local.json"), optional: true, reloadOnChange: true)
                .AddEnvironmentVariables()
                .AddEnvironmentVariables(prefix: "HAMCP_")
                .AddCommandLine(args);

            var secretProtection = SecretProtectionBootstrapper.Apply(
                builder.Configuration,
                contentRoot,
                Path.Combine(contentRoot, ResolveConfigFile(contentRoot, "HomeAssistantMCPSharp.Local.json")),
                keyPath => Log.Warning(
                    "Generated the AES-GCM master key at {KeyPath}. Back it up; protected secrets cannot be recovered without it.",
                    keyPath));
            if (secretProtection.ProtectedSecretCount > 0)
            {
                Log.Information(
                    "Protected {SecretCount} plaintext configuration secret(s) using {ProtectionScheme}.",
                    secretProtection.ProtectedSecretCount,
                    secretProtection.ActiveScheme);
            }

            // Serilog resolves relative sink paths against the working directory, which is
            // C:\Windows\System32 for a Windows Service. Anchor them to the content root instead.
            builder.Configuration.AddInMemoryCollection(GetAnchoredSerilogPaths(builder.Configuration, contentRoot));

            if (isService)
            {
                var svcOptions = builder.Configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
                builder.Host.UseWindowsService(o => o.ServiceName = svcOptions.WindowsServiceName);
            }

            builder.Host.UseSerilog((ctx, services, cfg) => cfg
                .ReadFrom.Configuration(ctx.Configuration)

                .ReadFrom.Services(services)
                .Enrich.FromLogContext());

            builder.Services.Configure<HomeAssistantOptions>(
                builder.Configuration.GetSection(HomeAssistantOptions.SectionName));
            builder.Services.Configure<ServerOptions>(
                builder.Configuration.GetSection(ServerOptions.SectionName));
            builder.Services.Configure<DevelopmentOptions>(
                builder.Configuration.GetSection(DevelopmentOptions.SectionName));
            builder.Services.AddSingleton<HomeAssistantWebSocketClient>();
            builder.Services.AddSingleton<IHomeAssistantCommands>(sp => sp.GetRequiredService<HomeAssistantWebSocketClient>());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<HomeAssistantMCPSharp.Services.MediaReferences>();
            builder.Services.AddSingleton<DashboardYamlService>();
            builder.Services.AddSingleton<ConfigRootTransportFactory>();
            builder.Services.AddSingleton<HomeAssistantDevelopmentService>();

            // Typed HttpClient for Home Assistant REST API
            builder.Services.AddHttpClient<HomeAssistantService>((sp, http) =>
            {
                var opts = sp.GetRequiredService<IOptions<HomeAssistantOptions>>().Value;
                var baseUrl = string.IsNullOrWhiteSpace(opts.BaseUrl) ? "http://homeassistant.local:8123/" : opts.BaseUrl;
                if (!baseUrl.EndsWith('/')) baseUrl += "/";
                http.BaseAddress = new Uri(baseUrl);
                http.Timeout = TimeSpan.FromSeconds(Math.Max(1, opts.RequestTimeoutSeconds));
                if (!string.IsNullOrWhiteSpace(opts.AccessToken))
                {
                    http.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", opts.AccessToken);
                }
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    string.IsNullOrWhiteSpace(opts.UserAgent) ? "HomeAssistantMCPSharp" : opts.UserAgent);
                http.DefaultRequestHeaders.Accept.Add(
                    new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
            })
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var opts = sp.GetRequiredService<IOptions<HomeAssistantOptions>>().Value;
                var handler = new HttpClientHandler();
                if (opts.IgnoreCertificateErrors)
                {
                    handler.ServerCertificateCustomValidationCallback =
                        HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
                }
                return handler;
            });

            builder.Services
                .AddMcpServer()
                .WithHttpTransport(o => o.Stateless = false)
                .WithToolsFromAssembly()
                .WithResourcesFromAssembly();

            var server = builder.Configuration.GetSection(ServerOptions.SectionName).Get<ServerOptions>() ?? new ServerOptions();
            builder.WebHost.ConfigureKestrel(k =>
            {
                if (IPAddress.TryParse(server.Host, out var ip))
                {
                    k.Listen(ip, server.Port);
                }
                else if (string.Equals(server.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                {
                    k.ListenLocalhost(server.Port);
                }
                else
                {
                    k.ListenAnyIP(server.Port);
                }
            });

            var app = builder.Build();

            app.UseSerilogRequestLogging();

            // Surface any swallowed exceptions from the host as fatal log entries.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception in AppDomain");
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Log.Error(e.Exception, "Unobserved task exception");
                e.SetObserved();
            };

            var ha = app.Services.GetRequiredService<HomeAssistantService>();
            LogStartup(
                "HomeAssistantMCPSharp",
                $"http://{server.Host}:{server.Port}{server.Path}",
                "HTTP",
                isService ? "WindowsService" : "Console",
                contentRoot,
                $"Read-only: {ha.IsReadOnly}",
                $"Home Assistant: {ha.BaseAddress}");

            app.UseMiddleware<McpPasswordMiddleware>();

            app.MapFavicon();
            app.MapGet("/healthz", () => new
            {
                status = "ok",
                server = "HomeAssistantMCPSharp",
                path = server.Path,
                readOnly = ha.IsReadOnly,
                timeUtc = DateTimeOffset.UtcNow,
            });
            app.MapMcp(server.Path);

            app.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Server terminated unexpectedly");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static void LogStartup(string serviceName, string endpoint, string transport, string mode, string contentRoot, params string[] details)
    {
        var startupLog = Log.ForContext("SourceContext", serviceName + ".Startup");
        startupLog.Information("{ServiceName} startup", serviceName);
        startupLog.Information("  Endpoint: {Endpoint}", endpoint);
        startupLog.Information("  Transport: {Transport}", transport);
        startupLog.Information("  Mode: {Mode}", mode);
        foreach (var detail in details)
        {
            startupLog.Information("  {Detail}", detail);
        }
        startupLog.Information("  Content root: {ContentRoot}", contentRoot);
    }
    private static string GetContentRoot()
    {
        // Prefer the executable's folder: single-file builds with IncludeAllContentForSelfExtract
        // set AppContext.BaseDirectory to a temp extraction folder, which would hide the
        // HomeAssistantMCPSharp.json sitting next to the exe.
        // When launched as "dotnet HomeAssistantMCPSharp.dll", ProcessPath points to dotnet.exe,
        // so fall back to AppContext.BaseDirectory, which stays with the app binaries.
        var processPath = Environment.ProcessPath;
        var isDotnetHost = string.Equals(
            Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
        if (!isDotnetHost && Path.GetDirectoryName(processPath) is { Length: > 0 } exeDir)
        {
            return exeDir;
        }

        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            return AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        return Directory.GetCurrentDirectory();
    }

    private static Dictionary<string, string?> GetAnchoredSerilogPaths(IConfiguration configuration, string contentRoot)
    {
        var overrides = new Dictionary<string, string?>();
        foreach (var sink in configuration.GetSection("Serilog:WriteTo").GetChildren())
        {
            var pathSection = sink.GetSection("Args:path");
            if (!string.IsNullOrWhiteSpace(pathSection.Value) && !Path.IsPathRooted(pathSection.Value))
            {
                overrides[pathSection.Path] = Path.GetFullPath(Path.Combine(contentRoot, pathSection.Value));
            }
        }

        return overrides;
    }

    private static string ResolveConfigFile(string contentRoot, string fileName)
    {
        if (File.Exists(Path.Combine(contentRoot, fileName)))
        {
            return fileName;
        }

        try
        {
            var match = Directory.EnumerateFiles(contentRoot, "*", SearchOption.TopDirectoryOnly)
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase));

            return match is null ? fileName : Path.GetFileName(match);
        }
        catch (DirectoryNotFoundException)
        {
            return fileName;
        }
    }
}
