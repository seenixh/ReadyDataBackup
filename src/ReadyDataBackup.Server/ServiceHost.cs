using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ReadyDataBackup.Core.Storage;
using ReadyDataBackup.Core.Util;

namespace ReadyDataBackup.Server;

/// <summary>
/// Entry point of <c>ReadyDataBackup.exe --service</c>. Runs as the Windows service "ReadyDataBackup" (LocalSystem)
/// and keeps the web dashboard running according to Settings › Remote access. Can also be started from a console
/// for testing, in which case it stops on Ctrl+C or when the process is ended.
/// </summary>
public static class ServiceHost
{
    public const string ServiceName = "ReadyDataBackup";
    public const string DisplayName = "Ready Data Backup";
    public const string Description = "Hosts the Ready Data Backup web dashboard so backups can be monitored and managed from other devices on the network. Backups themselves run from Task Scheduler and do not depend on this service.";

    public static string Version
    {
        get
        {
            var asm = Assembly.GetEntryAssembly() ?? typeof(ServiceHost).Assembly;
            var v = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? asm.GetName().Version?.ToString() ?? "?";
            var plus = v.IndexOf('+');
            return plus > 0 ? v[..plus] : v;
        }
    }

    public static int Run(AppPaths paths, string exePath)
    {
        try
        {
            var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
            {
                ApplicationName = "ReadyDataBackup",
                ContentRootPath = AppContext.BaseDirectory,
                DisableDefaults = true,
            });
            builder.Services.AddWindowsService(o => o.ServiceName = ServiceName);
            builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
            builder.Logging.ClearProviders();
            builder.Logging.AddProvider(new EngineLogProvider());
            builder.Services.AddSingleton(new ServerContext(paths, exePath));
            builder.Services.AddHostedService<WebSupervisor>();
            using var host = builder.Build();
            host.Run();
            return 0;
        }
        catch (Exception ex)
        {
            EngineLog.Error("Service host crashed", ex);
            return 1;
        }
    }
}

/// <summary>Routes ASP.NET Core / hosting log messages into the shared diagnostic log.</summary>
internal sealed class EngineLogProvider : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Logger(categoryName);
    public void Dispose() { }

    private sealed class Logger(string category) : ILogger
    {
        private readonly string _short = category.Contains('.') ? category[(category.LastIndexOf('.') + 1)..] : category;

        // ASP.NET Core's own request chatter is noise even in debug mode; our request log line covers it.
        private readonly bool _framework = category.StartsWith("Microsoft.", StringComparison.Ordinal) || category.StartsWith("System.", StringComparison.Ordinal);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Warning || (!_framework && logLevel >= LogLevel.Information && EngineLog.DebugEnabled);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = $"{_short}: {formatter(state, exception)}";
            if (logLevel >= LogLevel.Error) EngineLog.Error(message, exception);
            else if (logLevel == LogLevel.Warning) EngineLog.Warn(exception == null ? message : $"{message}: {exception.Message}");
            else EngineLog.Debug(message);
        }
    }
}
