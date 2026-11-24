using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Browser;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Licensing;
using LineBoard.Core.Relay;
using LineBoard.Core.Services;
using LineBoard.UI;
using LineBoard.UI.ViewModels;

[assembly: SupportedOSPlatform("browser")]

namespace LineBoard.Browser;

/// <summary>
/// Browser board composition root. Mirrors LineBoard.Desktop/Program.cs and LineBoard.Android's
/// AndroidBootstrap - same KdsViewModel, same App, same MainView - but every service the board
/// reads is backed by <see cref="RemoteBoard"/>, a mirror of the Windows KDS that served this
/// page. Nothing here listens for printers, reads files, opens a POS database or checks a licence file:
///   orders    -> RemoteOrderService (snapshot mirror; bumps/taps become relay commands)
///   settings  -> RemoteSettingsService (the KDS's, read-only; the SETTINGS buttons disable)
///   licence   -> RemoteLicenseService (licensed-by-server: shows the KDS's own state)
///   listener  -> RemoteListenerStatus (the KDS's listener health, or "lost the KDS")
///   chime     -> none (the KDS owns the sound)
/// </summary>
internal static class Program
{
    private static async Task Main(string[] args)
    {
        // main.js passes the page URL as the only argument.
        var page = args.Length > 0 && Uri.TryCreate(args[0], UriKind.Absolute, out var u)
            ? u
            : new Uri("http://localhost:8080/board/");

        var board = new RemoteBoard(ZoomFrom(page));

        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService>(board.Settings);
        services.AddSingleton<IOrderService>(board.Orders);
        services.AddSingleton<ILicenseService>(board.License);
        services.AddSingleton<IPrinterListenerService>(board.Listener);
        services.AddSingleton<IChimeService, NullChimeService>();
        services.AddSingleton<KdsViewModel>();
        App.Services = services.BuildServiceProvider();

        App.FontFamilyMap = MapSkinFont;
        await BuildAvaloniaApp()
            .With(new FontManagerOptions
            {
                DefaultFamilyName = SansFamily,
                FontFallbacks = [new FontFallback { FontFamily = new FontFamily(SansFamily) }],
            })
            .StartBrowserAppAsync("out");

        // The App has resolved the view-model by now. Every mirror event is marshalled to the UI
        // thread; on WebAssembly that is the only thread, but Post keeps the order explicit.
        var vm = App.Services.GetRequiredService<KdsViewModel>();
        board.SettingsChanged += () => Dispatcher.UIThread.Post(vm.ApplyExternalSettings);
        board.LicenseChanged  += () => Dispatcher.UIThread.Post(vm.RefreshLicense);
        board.HealthChanged   += () => Dispatcher.UIThread.Post(vm.RefreshHealth);
        board.Changed         += () => Dispatcher.UIThread.Post(vm.RefreshBoard);

        // BOARD PIN: the session cookie rides the socket by itself. When the PIN changes the KDS
        // closes the socket with 4401 (or refuses it; /board/session then says 401) and the
        // page reloads into the PIN screen instead of sitting on "disconnected" forever.
        _ = new RemoteBoardClient(RemoteBoardClient.SocketUriFor(page), board)
        {
            SignedOut = BoardHost.ReloadPage,
            SessionCheck = BoardHost.SessionCheck,
        }.RunAsync(CancellationToken.None);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>();

    // Bundled fonts (Assets/Fonts), addressed straight from the assembly's resources. A
    // "fonts:" collection key would not do for the default family: the FontManager resolves
    // its default while it is being created, before ConfigureFonts can add a collection.
    private const string FontAssets = "avares://LineBoard.Browser/Assets/Fonts";
    private const string SansFamily = FontAssets + "#Selawik";

    // Skin family (a Windows font) -> the bundled metric-compatible stand-in.
    internal static FontFamily? MapSkinFont(string skinFamily) => skinFamily.Trim() switch
    {
        var f when f.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase)    => new FontFamily(SansFamily),
        var f when f.Equals("Arial", StringComparison.OrdinalIgnoreCase)       => new FontFamily(FontAssets + "#Liberation Sans"),
        var f when f.Equals("Consolas", StringComparison.OrdinalIgnoreCase)
                || f.Equals("Courier New", StringComparison.OrdinalIgnoreCase) => new FontFamily(FontAssets + "#Liberation Mono"),
        var f when f.Equals("Bahnschrift", StringComparison.OrdinalIgnoreCase) => new FontFamily(FontAssets + "#Barlow Semi Condensed"),
        _ => new FontFamily(SansFamily),
    };

    // ?zoom=0.7 - this screen's own BOARD ZOOM (a phone or a large TV is rarely the same size as the KDS panel).
    private static double? ZoomFrom(Uri page)
    {
        foreach (var part in page.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2 && kv[0].Equals("zoom", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(Uri.UnescapeDataString(kv[1]), NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                return z;
        }
        return null;
    }
}
