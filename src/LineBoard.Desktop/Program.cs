using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Licensing;
using LineBoard.Core.Services;
using LineBoard.UI;
using LineBoard.UI.ViewModels;

namespace LineBoard.Desktop;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // Register crash capture FIRST, before any startup code can throw, so DI/settings/bind
        // failures are logged too. UI-thread exceptions are hooked separately in App.axaml.cs.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "unknown");
            DiagnosticsLog.Error("crash", ex);
            // The process is going down: write the report NOW (synchronous, no DI); it is
            // uploaded by the next launch. Flush so the log tail it ships with has this crash.
            BugReports.CaptureCrash(ex, "appdomain");
            DiagnosticsLog.Flush(1000);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            DiagnosticsLog.Error("task", e.Exception);
            e.SetObserved();   // logged — don't let it escalate to a process kill
        };

        DiagnosticsLog.Info("app", "Starting");

        App.Services = BuildServices();

        var lic = App.Services.GetRequiredService<ILicenseService>().Refresh();
        DiagnosticsLog.Info("license", $"{lic.State} customer={lic.Customer ?? "-"} expires={lic.Expires?.ToString("yyyy-MM-dd") ?? "-"}");

        // Crash / bug reports: upload anything a previous run left in the outbox, in the
        // background a few seconds after launch (never on the startup path of the board).
        BugReports.CustomerProvider = () => App.Services.GetRequiredService<ILicenseService>().Current.Customer;
        var settingsService = App.Services.GetRequiredService<ISettingsService>();
        BugReports.Current = new BugReportService(() => settingsService.Current);
        BugReports.Current.StartBackground();
        DebugCrashTrigger();

        App.Services.GetRequiredService<IPrinterListenerService>().Start();
        App.Services.GetRequiredService<IPosFeedService>().Start();
        App.Services.GetRequiredService<IWebSettingsServer>().Start();   // best-effort LAN settings page

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

        App.Services.GetRequiredService<IWebSettingsServer>().Stop();
        App.Services.GetRequiredService<IPosFeedService>().Stop();
        App.Services.GetRequiredService<IPrinterListenerService>().Stop();
        BugReports.Current?.Dispose();
        DiagnosticsLog.Info("app", "Stopped");
    }

    /// <summary>
    /// Test hook for the crash-report path: LINEBOARD_DEBUG_CRASH=1 throws on a background thread
    /// ~8 s after launch, which reaches AppDomain.UnhandledException exactly like a real fatal
    /// crash (a UI-thread throw would be swallowed by the dispatcher hook and prove nothing).
    /// </summary>
    private static void DebugCrashTrigger()
    {
        if (Environment.GetEnvironmentVariable("LINEBOARD_DEBUG_CRASH") != "1") return;
        DiagnosticsLog.Info("app", "LINEBOARD_DEBUG_CRASH=1: crashing in 8 s (test of the crash reporter)");
        new Thread(() =>
        {
            Thread.Sleep(8000);
            throw new InvalidOperationException("LINEBOARD_DEBUG_CRASH test crash (deliberate)");
        }) { IsBackground = true, Name = "debug-crash" }.Start();
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();

    private static IServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IRulesService, RulesService>();
        services.AddSingleton<IOrderService, OrderService>();
        services.AddSingleton<IPosFeedService, SamplePosFeed>();
        services.AddSingleton<IPrinterListenerService, PrinterListenerService>();
        // Browser board relay (opt-in, KdsSettings.BrowserBoardEnabled) rides the web server.
        services.AddSingleton<LineBoard.Core.Relay.IBoardRelay, LineBoard.Core.Relay.BoardRelay>();
        services.AddSingleton<IWebSettingsServer, WebSettingsServer>();
        services.AddSingleton<IChimeService, NullChimeService>();
        // Dev licences renew from the licence server over the tailnet (only the real app does this - the
        // headless Bench/Shots tools construct LicenseService without renewal).
        var license = new LicenseService();
        license.EnableDevRenewal(new HttpDevRenewClient());
        services.AddSingleton<ILicenseService>(license);
        services.AddSingleton<KdsViewModel>();
        return services.BuildServiceProvider();
    }
}
