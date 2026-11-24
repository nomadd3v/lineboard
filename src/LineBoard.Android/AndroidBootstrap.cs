using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Licensing;
using LineBoard.Core.Services;
using LineBoard.UI;
using LineBoard.UI.ViewModels;

namespace LineBoard.Android;

internal static class AndroidBootstrap
{
    private static readonly object _gate = new();
    private static bool _initialized;

    public static void EnsureServices()
    {
        if (_initialized) return;
        lock (_gate)
        {
            if (_initialized) return;
            var services = new ServiceCollection();
            services.AddSingleton<ISettingsService, SettingsService>();
            services.AddSingleton<IRulesService, RulesService>();
            services.AddSingleton<IOrderService, OrderService>();
            services.AddSingleton<IPosFeedService, SamplePosFeed>();
            services.AddSingleton<IPrinterListenerService, PrinterListenerService>();
            services.AddSingleton<IChimeService, AndroidChimeService>();
            // Licensing on Android (2026-10-18). Every Android device reports the same machine name,
            // so the machine id comes from ANDROID_ID - set BEFORE anything reads a fingerprint.
            LicenseCodec.DeviceIdProvider = DeviceId;
            // No Tailscale CLI here: a verified check-in with the licence server's renewal service is the
            // tailnet proof for a dev licence (DevLicense.CheckInEvery). Customer licences ignore it.
            // KdsViewModel has required ILicenseService since the licensing work; without it the
            // Android head crashed on launch (CannotResolveService), first seen on a low-end tablet 2026-10-16.
            var license = new LicenseService(new LicenseServiceOptions
            {
                Probe = new CheckInProbe(),
                CheckInIsTailnetProof = true,
            });
            license.EnableDevRenewal(new HttpDevRenewClient());
            services.AddSingleton<ILicenseService>(license);
            // LAN settings page (also how a licence gets onto the device: paste it there). No
            // browser-board relay on Android. Started from MainActivity, once.
            services.AddSingleton<IWebSettingsServer>(sp => new WebSettingsServer(
                sp.GetRequiredService<ISettingsService>(), relay: null,
                rules: sp.GetRequiredService<IRulesService>(), license: license));
            services.AddSingleton<KdsViewModel>();
            // Low-end renderer: build about 1.5 screens of cards, not every ticket (Fire TV / low-end tablet).
            // A Core static on purpose - see RenderBudget for why not KdsViewModel.
            LineBoard.Core.Layout.RenderBudget.Pages = 1.5;
            LineBoard.Core.Layout.RenderBudget.AdmitPerPass = 1;
            LineBoard.Core.Layout.RenderBudget.DeferTeardown = true;   // lever B: retire cards, tear down on idle
            LineBoard.UI.Diagnostics.AvaloniaLayoutLogSink.SlowPassMs = 200;   // perf dig: explain any layout pass >= 200 ms
            LineBoard.Core.Layout.RenderBudget.LeanCards = true;
            // TV remote buttons (Menu / Back / media keys) drive Settings and the board - see TvRemote.
            // Only on a TV: on a phone the remote mapping put focus rings on a touch board (2026-10-17).
            LineBoard.UI.Input.TvRemote.Enabled = global::Android.App.Application.Context.PackageManager?
                .HasSystemFeature(global::Android.Content.PM.PackageManager.FeatureLeanback) ?? true;
            // Layout-pass timing into the KDS log (perf work, 2026-10-16).
            Avalonia.Logging.Logger.Sink = new LineBoard.UI.Diagnostics.AvaloniaLayoutLogSink();
            App.Services = services.BuildServiceProvider();
            App.Services.GetRequiredService<ILicenseService>().Refresh();
            _initialized = true;
        }
    }

    private static int _webStarted;

    /// <summary>Start the LAN settings page once per process (best effort, never throws).</summary>
    public static void StartWebSettingsOnce()
    {
        if (Interlocked.Exchange(ref _webStarted, 1) != 0) return;
        try { App.Services.GetRequiredService<IWebSettingsServer>().Start(); }
        catch (Exception ex) { global::Android.Util.Log.Error("LineBoard", $"LAN settings page failed to start: {ex.Message}"); }
    }

    private static string? _deviceId;

    /// <summary>
    /// Settings.Secure.ANDROID_ID: per device (API 25 / Fire OS 7), per device + signing key on
    /// API 26+, reset by a factory reset. When it is missing (or the old emulator constant) a
    /// random id persisted in app storage stands in - never the machine name, which every Android
    /// device shares.
    /// </summary>
    private static string? DeviceId()
    {
        if (_deviceId is not null) return _deviceId;
        string? id = null;
        try
        {
            id = global::Android.Provider.Settings.Secure.GetString(
                global::Android.App.Application.Context.ContentResolver,
                global::Android.Provider.Settings.Secure.AndroidId);
        }
        catch { /* fall back below */ }
        if (string.IsNullOrWhiteSpace(id) || id == "9774d56d682e549c")
            id = LicenseCodec.PersistedInstallId(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LineBoard", "install.id"));
        return _deviceId = id;
    }
}
