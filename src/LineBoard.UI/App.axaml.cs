using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Services;
using LineBoard.UI.ViewModels;
using LineBoard.UI.Views;

namespace LineBoard.UI;

public class App : Application
{
    public static IServiceProvider Services { get; set; } = null!;

    /// <summary>
    /// Optional head-supplied font substitution for the skins' <c>KdsFontFamily</c>. The skins
    /// name Windows fonts (Segoe UI, Arial, Consolas, Bahnschrift, Courier New); a head with no
    /// such system fonts (the WebAssembly browser board) maps each name to a bundled
    /// metric-compatible family. Null on Desktop/Android: the skin's family is used as-is.
    /// </summary>
    public static Func<string, Avalonia.Media.FontFamily?>? FontFamilyMap { get; set; }
    private ResourceInclude? _activeKdsTheme;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        // Catch exceptions on the UI thread (binding/render/command handlers). Log them but keep
        // the display alive — a full crash+restart would wipe every active order from the board,
        // which is worse in a live kitchen than surviving a single glitch. The scheduled task
        // still restarts the process if it dies outright (AppDomain path in Program.cs).
        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            DiagnosticsLog.Error("ui", e.Exception);
            BugReports.CaptureNonFatal(e.Exception, "ui-dispatcher");   // capped per session
            e.Handled = true;
        };

        var vm = Services.GetRequiredService<KdsViewModel>();
        var dbFeed = Services.GetService<IPosFeedService>();
        ApplyKdsTheme(vm.ThemePreset);
        ApplyCustomColours(vm);
        vm.SettingsApplied += () => { ApplyKdsTheme(vm.ThemePreset); ApplyCustomColours(vm); };
        if (dbFeed is not null) vm.SettingsApplied += () => System.Threading.Tasks.Task.Run(dbFeed.Restart);
        vm.ThemePreviewRequested += ApplyKdsTheme;

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Field visual-diagnostic mode: render the real touch settings overlay immediately.
            // This avoids coordinate-dependent remote click harnesses on mixed-DPI kiosks while
            // exercising the exact same view-model and controls as the SETTINGS touch button.
            if (desktop.Args?.Any(arg =>
                    string.Equals(arg, "--open-settings", StringComparison.OrdinalIgnoreCase)) == true)
                vm.OpenSettingsCommand.Execute(null);

            var mainWindow = new MainWindow { DataContext = vm };

            // Demo/tablet mode keeps the normal Windows chrome so the presenter can minimize,
            // resize, or switch away from KDS. Production launches remain full-screen/topmost.
            if (desktop.Args?.Any(arg =>
                    string.Equals(arg, "--windowed", StringComparison.OrdinalIgnoreCase)) == true)
            {
                mainWindow.WindowState = Avalonia.Controls.WindowState.Normal;
                mainWindow.Topmost = false;
                mainWindow.WindowedLaunch = true;   // ALLOW MINIMIZE leaves this shell alone
                // Keep demo mode resizable, but retain the same edge-to-edge visual shell
                // as production so the OS title bar does not become a fifth KDS theme.
                mainWindow.SystemDecorations = Avalonia.Controls.SystemDecorations.None;
                mainWindow.CanResize = true;
            }

            desktop.MainWindow = mainWindow;
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new MainView { DataContext = vm };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Replace the one application-wide KDS palette in place. DynamicResource consumers update
    /// immediately, so changing skins does not recreate the window, board, or ticket VMs.
    /// </summary>
    // Public so the headless screenshot harness (tools/LineBoard.Shots) applies skins through the
    // exact same code path the running app uses, instead of re-implementing the merge.
    public void ApplyKdsTheme(string? preset)
    {
        var safePreset = preset switch
        {
            "ClassicContrast" => "ClassicContrast",
            "DarkKitchen"     => "DarkKitchen",
            "DenseTerminal"   => "DenseTerminal",
            "GreenTerminal"   => "GreenTerminal",
            "LiveOps"         => "LiveOps",
            "CleanSquare"     => "CleanSquare",
            "HighContrast"    => "HighContrast",
            "Charcoal"      => "Charcoal",
            "ModernMonochrome"=> "ModernMonochrome",
            "TouchWorkflow"   => "TouchWorkflow",
            "Fleet"           => "Fleet",
            _                 => "HybridExpo",
        };
        var source = new Uri($"avares://LineBoard.UI/Themes/{safePreset}.axaml");
        var next = new ResourceInclude(source) { Source = source };
        if (_activeKdsTheme is not null)
            Resources.MergedDictionaries.Remove(_activeKdsTheme);
        Resources.MergedDictionaries.Add(next);
        _activeKdsTheme = next;
        foreach (var key in CustomColourKeys) Resources.Remove(key);
        ApplyFontFamilyMap(next);
    }

    // CUSTOM TICKET COLOURS: the card body and screen background pickers were saved but never drawn
    // (a11y audit 2026-10-18). Applied as app-level entries that shadow the skin, like the font map,
    // and only when the saved palette differs from the skin's own - an untouched board renders the
    // skin exactly. ApplyKdsTheme clears them, so a skin preview in Settings shows the skin itself.
    public void ApplyCustomColours(KdsViewModel vm)
    {
        if (_activeKdsTheme is null) return;
        if (vm.UsesCustomCard)
        {
            if (_activeKdsTheme.TryGetResource("KdsCard", null, out var card) && _activeKdsTheme.TryGetResource("KdsCardFooter", null, out var foot)
                && card is Avalonia.Media.ISolidColorBrush c && foot is Avalonia.Media.ISolidColorBrush f && c.Color == f.Color)
                Resources["KdsCardFooter"] = vm.CardNormalBrush;
            Resources["KdsCard"] = vm.CardNormalBrush;
        }
        if (vm.UsesCustomScreen) Resources["KdsScreen"] = vm.ScreenBackgroundBrush;
    }

    private static readonly string[] CustomColourKeys = { "KdsCard", "KdsCardFooter", "KdsScreen" };

    // The app's own entry wins over the merged skin dictionary, so the substitute shadows the
    // skin's Windows family; it is replaced (or removed) on every skin switch.
    private void ApplyFontFamilyMap(ResourceInclude skin)
    {
        if (FontFamilyMap is null) return;
        Resources.Remove("KdsFontFamily");
        if (skin.TryGetResource("KdsFontFamily", null, out var value)
            && value is Avalonia.Media.FontFamily skinFamily
            && FontFamilyMap(skinFamily.Name) is { } mapped)
            Resources["KdsFontFamily"] = mapped;
    }
}
