using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Enums;
using LineBoard.Core.Licensing;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.UI;
using LineBoard.UI.ViewModels;
using LineBoard.UI.Views;

namespace LineBoard.Shots;

/// <summary>
/// Renders every KDS skin to PNG without a display.
///
/// This exists because the board's appearance is the product: a skin can compile, pass all
/// 114 Core tests, and still be wrong, and the build server has no X server to eyeball it on.
/// It drives the REAL MainWindow, MainView, view-model and theme dictionaries — the only
/// things faked are the order feed (normally an ESC/POS printer listener) and the settings
/// file path.
/// </summary>
internal static class Program
{
    // Both shipping form factors. tablet is the constraint that matters: at 1280x800 a skin
    // that only works at 1080p will clip its rails or force a horizontal scrollbar.
    private static readonly (string Name, int Width, int Height)[] Sizes =
    [
        ("tablet-1280x800",  1280, 800),
        // The kitchen tablet is PORTRAIT 800x1280 - the panel the demo actually runs on.
        ("tablet-portrait",  800, 1280),
        ("hd-1920x1080", 1920, 1080),
        // kiosk class (1024x768 touch panel).
        ("kiosk-1024x768", 1024, 768),
        // Desktop monitor: Settings shows as a PANEL over the dimmed board (2026-10-05).
        ("desk-2560x1440", 2560, 1440),
        // Phone (large phone: 1080x2410 px at 420 dpi = 411x918 dp), portrait and landscape (2026-10-17).
        ("phone-portrait",  411, 918),
        ("phone-landscape", 918, 411),
        // Fire TV Stick (1920x1080 at 2x = 960x540 logical) - the Android licensing card has to
        // show the machine ID there without scrolling (2026-10-18).
        ("firetv-960x540", 960, 540),
    ];

    // Overrides for a focused render:
    //   LINEBOARD_SHOTS_PRESETS=CleanSquare,Charcoal   only these skins (archived skins too:
    //                                         DarkKitchen, DenseTerminal, GreenTerminal, TouchWorkflow)
    //   LINEBOARD_SHOTS_SIZES=hd-1920x1080,tablet-1280x800  only these sizes
    //   LINEBOARD_SHOTS_STRESS=/tmp/kds-stress   board = the ESC/POS .bin files in that folder
    //                                         (any folder of ESC/POS .bin ticket captures)
    //   LINEBOARD_SHOTS_COLUMNS=8                COLUMNS setting for the render (default 4)
    //   LINEBOARD_SHOTS_SKIP_SETTINGS=1          board only, no Settings / Ticket Tool shots
    //   LINEBOARD_SHOTS_SKIN_PALETTE=1           seed each skin's own item/modifier/card/screen colours,
    //                                         as picking the skin in Settings does (otherwise the
    //                                         factory black item text is unreadable on dark skins)
    //   LINEBOARD_SHOTS_STRESS_MARK=1            mark some stress lines kitchen-done / expo-verified
    //                                         so the inline state (tick / tint) is in the capture
    //   LINEBOARD_SHOTS_LONG_TICKETS=Scroll      LONG TICKETS setting (default CarryOver)
    //   LINEBOARD_SHOTS_FLOW=Rows                BOARD FILLS setting (default Columns)
    //   LINEBOARD_SHOTS_SELECT_NEXT=3            press NEXT 3 times before capture; prints a select: line
    //                                         (did selecting a split ticket move the split?)
    //   LINEBOARD_SHOTS_SETTINGS_SKIN=CleanSquare  which skin the Settings shots are taken on (default HybridExpo)
    //   LINEBOARD_SHOTS_PINNED=6                 six in-progress tickets (fills the pinned pane's cap)
    //   LINEBOARD_SHOTS_ALLOW_MINIMIZE=1         ALLOW MINIMIZE on, so the board shows its MINIMIZE button
    //   LINEBOARD_SHOTS_BOTTOM_BUTTONS=1         BOTTOM BUTTONS on: top rail hidden, big-tile bottom rail
    private static string[]? EnvList(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static readonly string[] Presets =
    [
        "HybridExpo",
        "ClassicContrast",
        "ModernMonochrome",
        "LiveOps",
        "CleanSquare",
        "Charcoal",
        "Fleet",
    ];

    [STAThread]
    public static void Main(string[] args)
    {
        var outDir = Path.GetFullPath(args.Length > 0 ? args[0] : "out/shots");
        Directory.CreateDirectory(outDir);

        // Settings go to a scratch file: the harness mutates ThemePreset per shot and must
        // never write over the operator's real %APPDATA% settings.
        var scratchSettings = Path.Combine(Path.GetTempPath(), $"lineboard-shots-{Guid.NewGuid():N}.json");

        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService>(_ => new SettingsService(scratchSettings));
        // Rules go to a scratch file too: the built-in Ticket Format Tool's SAVE must never touch
        // this box's real rules.json.
        var scratchRules = Path.Combine(Path.GetTempPath(), $"lineboard-shots-rules-{Guid.NewGuid():N}.json");
        services.AddSingleton<IRulesService>(_ => new RulesService(scratchRules));
        services.AddSingleton<IOrderService, OrderService>();
        services.AddSingleton<IPrinterListenerService, PrinterListenerService>();
        services.AddSingleton<IWebSettingsServer, WebSettingsServer>();
        services.AddSingleton<IChimeService, NullChimeService>();
        services.AddSingleton<ILicenseService, LicenseService>();
        services.AddSingleton<KdsViewModel>();
        App.Services = services.BuildServiceProvider();
        // LINEBOARD_SHOTS_TVREMOTE=1  render as the Android TV head: remote keys on, plus TvRemote-*.png
        // shots of Menu -> Settings with D-pad focus (the focus ring is the thing to check).
        var tvRemote = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_TVREMOTE") == "1";
        LineBoard.UI.Input.TvRemote.Enabled = tvRemote;
        // LINEBOARD_SHOTS_LEAN=1  render the Android head's lean cards (RenderBudget.LeanCards)
        LineBoard.Core.Layout.RenderBudget.LeanCards = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_LEAN") == "1";
        // NB: the printer listener and LAN settings server are resolved but never Start()ed —
        // no port lease is needed and nothing binds 9100/8080.

        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .UseSkia()
            .SetupWithoutStarting();

        var orders = App.Services.GetRequiredService<IOrderService>();
        var stressDir = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_STRESS");
        // LINEBOARD_SHOTS_EMPTY=1  no tickets at all: renders the empty-board state (clock + NO OPEN ORDERS)
        var emptyBoard = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_EMPTY") == "1";
        if (emptyBoard) { /* nothing seeded */ }
        else if (!string.IsNullOrWhiteSpace(stressDir)) SeedStress(orders, stressDir);
        else SeedBoard(orders);
        // LINEBOARD_SHOTS_TRASH=1  delete two seeded tickets and open the deleted-orders overlay
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_TRASH") == "1")
            foreach (var o in orders.GetActiveOrders().Take(2).ToList()) orders.DeleteOrder(o.Id);
        var onlyPresets = EnvList("LINEBOARD_SHOTS_PRESETS");
        var onlySizes = EnvList("LINEBOARD_SHOTS_SIZES");
        var skipSettings = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_SKIP_SETTINGS") == "1";
        var skinPalette = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_SKIN_PALETTE") == "1";

        var settings = App.Services.GetRequiredService<ISettingsService>();
        var vm = App.Services.GetRequiredService<KdsViewModel>();
        // The view-model restores the last board snapshot on construction (crash recovery), so an
        // empty render has to clear what came back as well as seed nothing.
        if (emptyBoard)
        {
            foreach (var o in orders.GetActiveOrders().ToList()) orders.DeleteOrder(o.Id);
            orders.ClearDeleted();
            vm.RefreshBoard();
        }
        // The Ticket Format Tool reads a scratch captures folder seeded from the built-in test
        // tickets (files only - nothing is sent to a printer port).
        var shotCaptures = SeedCaptures();
        LineBoard.UI.ViewModels.TicketToolViewModel.CaptureDir = shotCaptures;
        // A reporter (scratch outbox, never started) so the PRINTER tab shows SEND BUG REPORT.
        BugReports.Current ??= new BugReportService(() => settings.Current,
            new BugReportOutbox(Path.Combine(Path.GetTempPath(), $"lineboard-shots-reports-{Guid.NewGuid():N}")));

        if (int.TryParse(Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_COLUMNS"), out var cols))
            settings.Current.ColumnCount = cols;
        // LINEBOARD_SHOTS_FONT=23  TEXT SIZE for the render (the dev box runs 23)
        if (int.TryParse(Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_FONT"), out var font))
            settings.Current.ItemFontSize = font;
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_LONG_TICKETS") is { Length: > 0 } longTickets)
            settings.Current.LongTicketMode = longTickets;
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_FLOW") is { Length: > 0 } flow)
            settings.Current.BoardFlow = flow;
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_ALLOW_MINIMIZE") == "1")
            settings.Current.AllowMinimize = true;
        // LINEBOARD_SHOTS_BOTTOM_BUTTONS=1  BOTTOM BUTTONS on: no top rail, big-tile bottom rail on every skin
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_BOTTOM_BUTTONS") == "1")
            settings.Current.BottomRailButtons = true;

        // Named presets may include the archived skins (kept rendering for kiosks still on them).
        var presets = onlyPresets ?? Presets;
        foreach (var (sizeName, width, height) in Sizes)
        foreach (var preset in presets)
        {
            if (onlySizes is not null && !onlySizes.Contains(sizeName)) continue;
            // The default (full) run never rendered kiosk: keep it opt-in so the dossier set is stable.
            if (onlySizes is null && sizeName == "kiosk-1024x768") continue;
            settings.Current.ThemePreset = preset;
            if (skinPalette)
            {
                var (item, modifier, card, screen) = SettingsViewModel.DefaultPalette(preset);
                settings.Current.ItemColor = item;
                settings.Current.ModifierColor = modifier;
                settings.Current.CardNormalColor = card;
                settings.Current.ScreenBackgroundColor = screen;
            }
            // LINEBOARD_SHOTS_CUSTOM_COLOURS=#FFF8E1,#202A44  CUSTOM TICKET COLOURS: card body, screen
            if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_CUSTOM_COLOURS") is { Length: > 0 } custom)
            {
                var parts = custom.Split(',');
                settings.Current.CardNormalColor = parts[0];
                if (parts.Length > 1) settings.Current.ScreenBackgroundColor = parts[1];
            }
            ((App)Application.Current!).ApplyKdsTheme(preset);
            ((App)Application.Current!).ApplyCustomColours(vm);
            vm.NotifySettingsChanged();

            // FullScreen is meaningless headless and would ignore Width/Height, so the shot
            // window is explicitly sized to the target panel instead.
            var window = new MainWindow
            {
                DataContext = vm,
                WindowState = WindowState.Normal,
                Topmost     = false,
                Width       = width,
                Height      = height,
            };
            // The dev build is unlicensed, and the grace watermark covers the whole top rail —
            // which is exactly the part of the shell each skin composes differently. Clear it
            // AFTER the window exists so the capture shows the rail, not the nag.
            // LINEBOARD_SHOTS_LICENSE_BANNER=1 keeps it, to check where the banner sits.
            var keepBanner = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_LICENSE_BANNER") == "1";
            if (!keepBanner) vm.LicenseWarningVisible = false;

            window.Show();
            if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_TRASH") == "1") vm.ShowTrash = true;

            // ALLOW MINIMIZE applies live through NotifySettingsChanged alone - the LAN-save path,
            // which raises no SettingsApplied. Flip it and read the window's Topmost back.
            if (preset == presets[0])
            {
                var wasAllow = settings.Current.AllowMinimize;
                settings.Current.AllowMinimize = false; vm.NotifySettingsChanged();
                var topOff = window.Topmost;
                settings.Current.AllowMinimize = true; vm.NotifySettingsChanged();
                var topOn = window.Topmost;
                settings.Current.AllowMinimize = wasAllow; vm.NotifySettingsChanged();
                Console.WriteLine($"allow-minimize: {sizeName} liveTopmost off={topOff} on={topOn} (want True/False)");
            }

            // Two passes: the first realises containers and applies the skin's ticket
            // template, the second lets the resulting layout settle before capture.
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(width, height));
            window.Arrange(new Rect(0, 0, width, height));
            if (!keepBanner) vm.LicenseWarningVisible = false;
            Dispatcher.UIThread.RunJobs();

            // LONG TICKETS: CARRY OVER settles in a few layout passes: render whole, measure, split,
            // re-measure (same numbers -> same plan). Drive it until the plan stops moving.
            // replans = every measurement that changed the plan (incl. those run from LayoutUpdated);
            // settled = a final explicit measure left the plan alone (a fixed point, no oscillation).
            var board = window.GetVisualDescendants().OfType<MainView>().FirstOrDefault();
            bool Settle()
            {
                if (board is null) return true;
                for (int pass = 0; pass < 10; pass++)
                {
                    window.Measure(new Size(width, height));
                    window.Arrange(new Rect(0, 0, width, height));
                    Dispatcher.UIThread.RunJobs();
                    if (!board.MeasureCarryOver())
                    {
                        window.Measure(new Size(width, height));
                        window.Arrange(new Rect(0, 0, width, height));
                        Dispatcher.UIThread.RunJobs();
                        return true;
                    }
                    Dispatcher.UIThread.RunJobs();
                }
                return false;
            }
            var settled = Settle();
            Console.WriteLine($"carry: {preset} {sizeName} replans={vm.CarryReplans} settled={settled} mode={settings.Current.LongTicketMode}");
            // LINEBOARD_SHOTS_PREMEASURE_CHECK=1  (lean) print every line whose TextLayout pre-measure differs from the rendered block
            if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_PREMEASURE_CHECK") == "1")
            {
                int n = 0, bad = 0;
                foreach (var (real, synth, lineW, text) in board.PreMeasureSelfCheck())
                {
                    n++;
                    if (Math.Abs(real - Math.Ceiling(synth)) > 0.5) { bad++; Console.WriteLine($"premeasure-miss: real={real:0.##} synth={synth:0.##} w={lineW:0} {text}"); }
                }
                Console.WriteLine($"premeasure-check: {preset} {sizeName} lines={n} misses={bad}");
            }

            //   LINEBOARD_SHOTS_SELECT_NEXT=N: press NEXT N times before the capture, then report whether
            //   the selection moved the split (it must not) and how many parts show the highlight.
            if (int.TryParse(Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_SELECT_NEXT"), out var nexts) && nexts > 0)
            {
                var sigBefore = vm.CarryPlanSignature;
                var replansBefore = vm.CarryReplans;
                for (int i = 0; i < nexts; i++) vm.SelectNextCardCommand.Execute(null);
                var settledSel = Settle();
                var selected = vm.Orders.Concat(vm.PinnedOrders).Where(c => c.IsSelected).ToList();
                var rings = window.GetVisualDescendants().OfType<Border>()
                    .Count(b => Equals(b.Tag, "selection-ring") && b.IsEffectivelyVisible);
                Console.WriteLine($"select: {preset} {sizeName} order={selected.FirstOrDefault()?.OrderNumber} highlightedParts={selected.Count}/{selected.FirstOrDefault()?.PartCount} rings={rings} planUnchanged={sigBefore == vm.CarryPlanSignature} replansFromSelect={vm.CarryReplans - replansBefore} settled={settledSel}");
            }

            CountCards(window, preset, sizeName);
            var frame = window.CaptureRenderedFrame();
            var path = Path.Combine(outDir, $"{preset}-{sizeName}.png");
            if (frame is null)
            {
                Console.Error.WriteLine($"FAILED to capture {path}");
            }
            else
            {
                frame.Save(path);
                Console.WriteLine($"wrote {path}");
            }

            if (tvRemote && preset == (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_SETTINGS_SKIN") ?? "HybridExpo"))
            {
                void Press(Key k, string name)
                {
                    window.KeyPress(k, RawInputModifiers.None, PhysicalKey.None, null);
                    window.KeyRelease(k, RawInputModifiers.None, PhysicalKey.None, null);
                    for (int r = 0; r < 3; r++) { Dispatcher.UIThread.RunJobs(); window.Measure(new Size(width, height)); window.Arrange(new Rect(0, 0, width, height)); }
                    var focused = window.FocusManager?.GetFocusedElement();
                    Console.WriteLine($"tv-remote {name}: settingsOpen={vm.IsSettingsOpen} focus={focused?.GetType().Name} '{(focused as ContentControl)?.Content}'");
                    var path = Path.Combine(outDir, $"TvRemote-{name}-{sizeName}.png");
                    window.CaptureRenderedFrame()?.Save(path);
                }
                Press(Key.F9, "1-menu");
                Press(Key.Right, "2-right");
                Press(Key.Down, "3-down");
                Press(Key.Down, "4-down");
                Press(Key.Up, "5-up");
                Press(Key.Up, "6-up");
                Press(Key.Up, "7-up");
                Press(Key.Escape, "8-back");
            }

            // The settings drawer is a shipping touch surface, not a diagnostic dialog.
            // Capture it at both kiosk sizes so controls cannot silently clip as it evolves.
            if (preset == (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_SETTINGS_SKIN") ?? "HybridExpo") && !skipSettings)
            {
                // Touch mode hides the key/bump-bar assignments, which is exactly the section
                // worth having a baseline of - capture with it revealed.
                settings.Current.TouchMode = false;
                vm.OpenSettingsCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                foreach (var tab in SettingsViewModel.KnownSections)
                {
                    vm.Settings!.SelectSectionCommand.Execute(tab);
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(width, height));
                    window.Arrange(new Rect(0, 0, width, height));
                    Dispatcher.UIThread.RunJobs();
                    CheckSettings(window, tab, sizeName);
                    var settingsFrame = window.CaptureRenderedFrame();
                    var settingsPath = Path.Combine(outDir, $"Settings-{tab}-{sizeName}.png");
                    settingsFrame?.Save(settingsPath);
                    Console.WriteLine($"wrote {settingsPath}");
                }
                // Opening Settings and paging every tab must not count as an edit: the real view's
                // two-way bindings (colour pickers, switches, steppers) must not write back a
                // different value. Otherwise X / Esc would always ask "unsaved changes?".
                var dirty = vm.Settings!.UnsavedChangeNames();
                Console.WriteLine($"settings-clean: {sizeName} untouchedDirty={dirty.Count > 0} {string.Join(",", dirty)}");

                // RESET TO DEFAULTS confirm strip (the owner, 2026-10-02): capture it armed, then
                // disarm - the shot must not actually reset the harness's settings.
                vm.Settings!.SelectSectionCommand.Execute("WORKFLOW");
                vm.Settings!.AskResetCommand.Execute(null);
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(width, height));
                window.Arrange(new Rect(0, 0, width, height));
                Dispatcher.UIThread.RunJobs();
                var confirmFrame = window.CaptureRenderedFrame();
                var confirmPath = Path.Combine(outDir, $"Settings-RESET-CONFIRM-{sizeName}.png");
                confirmFrame?.Save(confirmPath);
                Console.WriteLine($"wrote {confirmPath}");
                vm.Settings!.CancelResetCommand.Execute(null);

                // Unsaved-changes strip: edit something, then X / Esc. Capture it, keep editing.
                vm.Settings!.WarningMinutes++;
                vm.HandleSettingsEscape();
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(width, height));
                window.Arrange(new Rect(0, 0, width, height));
                Dispatcher.UIThread.RunJobs();
                var discardFrame = window.CaptureRenderedFrame();
                var discardPath = Path.Combine(outDir, $"Settings-DISCARD-CONFIRM-{sizeName}.png");
                discardFrame?.Save(discardPath);
                Console.WriteLine($"wrote {discardPath} confirming={vm.Settings!.ConfirmingDiscard} stillOpen={vm.IsSettingsOpen}");
                vm.HandleSettingsEscape();   // Esc again = keep editing

                // Undo the edit by hand: now X / Esc must close straight away, no question.
                vm.Settings!.WarningMinutes--;
                vm.HandleSettingsEscape();
                Dispatcher.UIThread.RunJobs();
                Console.WriteLine($"settings-clean: {sizeName} escClosesWhenClean={!vm.IsSettingsOpen}");
                if (vm.IsSettingsOpen) vm.CancelSettingsCommand.Execute(null);

                // PINs (2026-10-05): the board-PIN keypad, the admin card LOCKED, and the 32-key
                // support-code pad must fit every size, and typing on a pad is not an "edit".
                void Snap(string name)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(width, height));
                    window.Arrange(new Rect(0, 0, width, height));
                    Dispatcher.UIThread.RunJobs();
                    // Render first: hit-testing reads the last rendered scene, and right after
                    // Settings reopens that scene is still the bare board.
                    var path = Path.Combine(outDir, $"Settings-{name}-{sizeName}.png");
                    window.CaptureRenderedFrame()?.Save(path);
                    CheckSettings(window, name, sizeName);
                    Console.WriteLine($"wrote {path}");
                }
                vm.OpenSettingsCommand.Execute(null);
                vm.Settings!.SelectSectionCommand.Execute("WORKFLOW");
                vm.Settings!.SetBoardPinCommand.Execute(null);
                foreach (var d in "246") vm.Settings!.PinPadKeyCommand.Execute(d.ToString());
                Snap("PINPAD");
                Console.WriteLine($"settings-clean: {sizeName} padDirty={vm.Settings!.HasUnsavedChanges} {string.Join(",", vm.Settings!.UnsavedChangeNames())}");
                vm.HandleSettingsEscape();   // Esc closes the keypad first, Settings stays open
                Console.WriteLine($"settings-clean: {sizeName} escClosesPadFirst={!vm.Settings!.PinPadOpen && vm.IsSettingsOpen}");
                vm.CancelSettingsCommand.Execute(null);

                var savedAdmin = (settings.Current.AdminPinHash, settings.Current.AdminPinRequired);
                settings.Current.AdminPinHash = LineBoard.Core.Security.PinHasher.Hash("1234");
                settings.Current.AdminPinRequired = true;
                vm.OpenSettingsCommand.Execute(null);
                vm.Settings!.SelectSectionCommand.Execute("WORKFLOW");
                Snap("WORKFLOW-LOCKED");
                vm.Settings!.EnterSupportCodeCommand.Execute(null);
                foreach (var ch in "7K2QDM") vm.Settings!.PinPadKeyCommand.Execute(ch.ToString());
                Snap("SUPPORTCODE");
                vm.Settings!.ClosePinPad();
                vm.CancelSettingsCommand.Execute(null);
                (settings.Current.AdminPinHash, settings.Current.AdminPinRequired) = savedAdmin;

                // Ticket Format Tool, built in (2026-10-05): over Settings, from PRINTER. The
                // first capture is selected; strip one line so the rules column shows a pattern
                // and the footer shows the unsaved state. Nothing is saved.
                vm.OpenSettingsCommand.Execute(null);
                vm.Settings!.SelectSectionCommand.Execute("PRINTER");
                vm.Settings!.OpenTicketToolCommand.Execute(null);
                var tool = vm.Settings!.TicketTool!;
                tool.SelectedFile = tool.CaptureFiles.FirstOrDefault(c => c.Name.EndsWith("120004_000.bin")) ?? tool.SelectedFile;
                tool.SelectedLine = tool.Lines.FirstOrDefault(l => l.Kind == "DESTINATION");
                tool.StripSelectedLineCommand.Execute(null);
                tool.SelectedLine = tool.Lines.FirstOrDefault(l => l.Kind == "MODIFIER");
                Snap("TICKETTOOL");
                Console.WriteLine($"ticket-tool: {sizeName} captures={tool.CaptureFiles.Count} lines={tool.Lines.Count} pane={tool.Pane} unsaved={tool.HasUnsavedRules} settingsDirty={vm.Settings!.HasUnsavedChanges}");
                tool.SelectPaneCommand.Execute("PREVIEW");
                Snap("TICKETTOOL-PREVIEW");
                tool.SelectPaneCommand.Execute("TICKETS");
                Snap("TICKETTOOL-TICKETS");
                tool.SelectPaneCommand.Execute("LINES");
                tool.RequestCloseCommand.Execute(null);   // unsaved: asks first
                Snap("TICKETTOOL-CLOSE-CONFIRM");
                tool.DiscardAndCloseCommand.Execute(null);
                Console.WriteLine($"ticket-tool: {sizeName} closed={!vm.Settings!.IsTicketToolOpen} rulesSaved={App.Services.GetRequiredService<IRulesService>().Current is not null}");
                vm.CancelSettingsCommand.Execute(null);

                // ALLOW MINIMIZE (2026-10-06): the last row on DISPLAY, below the fold at kiosk
                // sizes - scroll the body to the end so the switch is in the capture.
                vm.OpenSettingsCommand.Execute(null);
                vm.Settings!.SelectSectionCommand.Execute("DISPLAY");
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(width, height));
                window.Arrange(new Rect(0, 0, width, height));
                Dispatcher.UIThread.RunJobs();
                var minimizeRow = window.GetVisualDescendants().OfType<SettingsView>().FirstOrDefault(v => v.IsEffectivelyVisible)?
                    .GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ToggleButton>()
                    .FirstOrDefault(t => Equals(t.Content, "ALLOW MINIMIZE"));
                Dispatcher.UIThread.RunJobs();
                if (minimizeRow?.FindAncestorOfType<ScrollViewer>() is { } body)
                {
                    body.Offset = new Vector(0, Math.Max(0, body.Extent.Height - body.Viewport.Height));
                    Dispatcher.UIThread.RunJobs();
                    Console.WriteLine($"allow-minimize: {sizeName} scroll extent={body.Extent.Height:0} viewport={body.Viewport.Height:0} offset={body.Offset.Y:0}");
                }
                Snap("DISPLAY-MINIMIZE");
                Console.WriteLine($"allow-minimize: {sizeName} row={vm.Settings!.ShowAllowMinimize} on={vm.Settings!.AllowMinimize} boardButton={vm.ShowMinimizeButton}");
                vm.CancelSettingsCommand.Execute(null);

                settings.Current.TouchMode = true;
                Dispatcher.UIThread.RunJobs();
            }

            window.Close();
            Dispatcher.UIThread.RunJobs();
        }


        // LINEBOARD_SHOTS_WEB_DIR=<dir>: also write the LAN admin page's Ticket Format page as static
        // HTML (as served, and in the preview state) for a headless-browser capture. Rendered
        // straight from WebSettingsServer - no listener is started, nothing binds a port.
        if (Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_WEB_DIR") is { Length: > 0 } webDir)
        {
            Directory.CreateDirectory(webDir);
            var rulesSvc = App.Services.GetRequiredService<IRulesService>();
            var web = new WebSettingsServer(settings, rules: rulesSvc) { CaptureDir = shotCaptures };
            var pick = TicketCaptures.List(shotCaptures).FirstOrDefault()?.Name;   // newest: the real tablet ticket when seeded
            File.WriteAllText(Path.Combine(webDir, "ticket-format.html"), web.RenderTicketFormatPage(pick, null, [], null));
            var trial = TicketRules.Clone(rulesSvc.Current);
            trial.CustomStripPatterns = ["Dine In"];
            File.WriteAllText(Path.Combine(webDir, "ticket-format-preview.html"), web.RenderTicketFormatPage(pick, trial, [], null));
            Console.WriteLine($"wrote {webDir}/ticket-format.html, ticket-format-preview.html");
        }

        try { File.Delete(scratchSettings); } catch { /* scratch file, best effort */ }
        try { File.Delete(scratchRules); } catch { /* scratch file, best effort */ }
        try { Directory.Delete(shotCaptures, true); } catch { /* scratch */ }
    }

    /// <summary>
    /// Settings fit check, printed for every Settings shot: panel or full screen, the frame size,
    /// the card-grid column count, and how many visible controls are cut off by the frame's
    /// edges (clippedX = past the left/right edge; clippedY = header/tabs/footer controls past
    /// the top/bottom - the middle section scrolls, so only the fixed rows count).
    /// </summary>
    private static void CheckSettings(Window window, string tab, string sizeName)
    {
        var view = window.GetVisualDescendants().OfType<SettingsView>().FirstOrDefault(v => v.IsEffectivelyVisible);
        var frame = window.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "SettingsFrame");
        if (view is null || frame is null) { Console.WriteLine($"settings: {tab} {sizeName} (not open)"); return; }
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        int clippedX = 0, clippedY = 0;
        var w = view.Bounds.Width; var h = view.Bounds.Height;
        foreach (var c in view.GetVisualDescendants().OfType<Control>()
                     .Where(c => (c is TextBlock or Button or Avalonia.Controls.Primitives.ToggleButton or RepeatButton) && c.IsEffectivelyVisible))
        {
            if (c.TranslatePoint(new Point(0, 0), view) is not { } tl) continue;
            if (tl.X < -0.5 || tl.X + c.Bounds.Width > w + 0.5) clippedX++;
            var inScroll = scroll is not null && c.GetVisualAncestors().Contains(scroll);
            if (!inScroll && (tl.Y < -0.5 || tl.Y + c.Bounds.Height > h + 0.5)) clippedY++;
        }
        var fp = frame.TranslatePoint(new Point(0, 0), window) ?? default;
        var inWindow = fp.X >= 0 && fp.Y >= 0 && fp.X + frame.Bounds.Width <= window.Bounds.Width + 0.5
                       && fp.Y + frame.Bounds.Height <= window.Bounds.Height + 0.5;
        var scrolls = scroll is not null && scroll.Extent.Height > scroll.Viewport.Height + 0.5;
        // Backdrop: a click on the dimmed board (top-left card area) must land on the scrim,
        // never on a ticket underneath.
        var host = window.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "SettingsHost");
        var hit = Avalonia.Input.InputExtensions.InputHitTest(window, new Point(100, 300)) as Visual;
        var backdropBlocks = hit is not null && host is not null && (hit == host || hit.GetVisualAncestors().Contains(host));
        Console.WriteLine($"settings: {tab} {sizeName} mode={(view.IsPanel ? "panel" : "full")} frame={frame.Bounds.Width:0}x{frame.Bounds.Height:0} " +
                          $"cols={view.Cols} clippedX={clippedX} clippedY={clippedY} inWindow={inWindow} bodyScrolls={scrolls} backdropBlocks={backdropBlocks}{(backdropBlocks ? "" : $" hit={hit?.GetType().Name ?? "null"}")}");
    }

    /// <summary>
    /// Density check, printed for every board shot: how many tickets are WHOLLY on screen,
    /// how many are cut by the right edge of the queue pane (a partial card), and how many run
    /// past its bottom (footer clipped). "cards: SKIN SIZE whole=7 partialX=0 clippedY=0".
    /// </summary>
    private static void CountCards(Window window, string preset, string sizeName)
    {
        var scroll = window.GetVisualDescendants().OfType<ScrollViewer>()
            .FirstOrDefault(sv => sv.IsVisible && sv.Name is "OrdersColumnScroll" or "OrdersScroll");
        if (scroll is null) { Console.WriteLine($"cards: {preset} {sizeName} (no queue pane)"); return; }
        var view = scroll.Viewport;
        int whole = 0, partialX = 0, clippedY = 0, scrolls = 0, scrollBars = 0, parts = 0, spacers = 0;
        var ticketsOnScreen = new HashSet<Guid>();
        var tags = new List<string>();
        foreach (var card in scroll.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("card")))
        {
            // Carry-over checks, on EVERY card (on screen or not): nothing inside a card may scroll
            // or show a scroll bar, and the continuation tags read as the plan says.
            foreach (var inner in card.GetVisualDescendants().OfType<ScrollViewer>())
                if (inner.Extent.Height > inner.Viewport.Height + 0.5) scrolls++;
            scrollBars += card.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
                .Count(b => b.IsEffectivelyVisible && b.Orientation == Avalonia.Layout.Orientation.Vertical);
            if (card.DataContext is LineBoard.Core.ViewModels.OrderCardViewModel { IsSplit: true } part)
            {
                parts++;
                var tag = part.IsContinuationPart ? part.ContinuedTagDisplay : part.FirstPartSuffix.Trim();
                if (card.TranslatePoint(new Point(0, 0), scroll) is { } at)
                    tags.Add($"#{part.OrderNumber}:{tag}@{at.X:0}{(part.ShowFooter ? "+bump" : "")}");
            }

            if (card.TranslatePoint(new Point(0, 0), scroll) is not { } tl) continue;
            var r = new Rect(tl, card.Bounds.Size);
            if (r.X >= view.Width || r.Right <= 0) continue;          // off-screen page
            var cutX = r.X < -0.5 || r.Right > view.Width + 0.5;
            // A card squeezed by the pane height clips its own footer inside its bounds, so also
            // check that the bump button (every skin's last row) ends inside the card.
            var footerCut = card.GetVisualDescendants().OfType<Button>()
                .Where(b => b.IsEffectivelyVisible && b.Classes.Any(c => c.EndsWith("bump")))
                .Any(b => b.TranslatePoint(new Point(0, b.Bounds.Height), card) is { } p && p.Y > card.Bounds.Height + 0.5);
            var cutY = r.Bottom > view.Height + 0.5 || footerCut;
            if (cutX) partialX++;
            if (cutY) clippedY++;
            if (!cutX && !cutY) { whole++; if (card.DataContext is LineBoard.Core.ViewModels.OrderCardViewModel t) ticketsOnScreen.Add(t.Id); }
        }
        spacers = scroll.GetVisualDescendants().OfType<Border>().Count(b => Equals(b.Tag, "carry-spacer"));
        Console.WriteLine($"cards: {preset} {sizeName} whole={whole} tickets={ticketsOnScreen.Count} partialX={partialX} clippedY={clippedY} viewport={view.Width:0}x{view.Height:0}");
        Console.WriteLine($"carry: {preset} {sizeName} parts={parts} spacers={spacers} inCardScroll={scrolls} inCardScrollBars={scrollBars} {string.Join(" ", tags)}");
    }

    /// <summary>A scratch captures folder holding the built-in test tickets, one file each.</summary>
    private static string SeedCaptures()
    {
        var captures = Path.Combine(Path.GetTempPath(), $"lineboard-shots-captures-{Guid.NewGuid():N}");
        Directory.CreateDirectory(captures);
        var i = 0;
        foreach (var scenario in TestTickets.All)
            File.WriteAllBytes(Path.Combine(captures, $"ticket_20261005_1200{i++:00}_000.bin"), scenario.Data);
        // A real stock-POS ticket (tablet, test fixture) as the newest capture, when run from the repo root.
        var spanish = Path.Combine("tests", "LineBoard.Tests", "Fixtures", "indent_spanish_ticket.bin");
        if (File.Exists(spanish)) File.Copy(spanish, Path.Combine(captures, "ticket_20261005_130000_000.bin"));
        return captures;
    }

    /// <summary>
    /// Board = the stress set from send_tickets.py, parsed by the real ESC/POS parser so the
    /// capture shows exactly what the listener would have built. Tickets are aged 40s apart,
    /// oldest first, so the urgency bands appear the way they do on a live rush.
    /// </summary>
    private static void SeedStress(IOrderService orders, string dir)
    {
        var mark = Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_STRESS_MARK") == "1";
        static void MarkLine(OrderItem item, int stage)
        {
            item.CompletionStage = stage;
            for (var m = 0; m < item.ModifierCompletionStages.Count; m++) item.ModifierCompletionStages[m] = stage;
        }
        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f, StringComparer.Ordinal).ToArray();
        var now = DateTime.UtcNow;
        var n = 0;
        foreach (var file in files)
        {
            var order = EscPosParser.Parse(File.ReadAllBytes(file));
            if (order is null) { Console.Error.WriteLine($"stress: parser returned null for {file}"); continue; }
            order.CreatedAt = now.AddSeconds(-40 * (files.Length - n));
            foreach (var item in order.Items)
                while (item.ModifierCompletionStages.Count < item.ModifierList.Length)
                    item.ModifierCompletionStages.Add(0);
            if (mark && order.Items.Count > 0)
            {
                // Every third ticket: first line kitchen-done (with its modifiers); every fifth:
                // last line expo-verified. Enough to see both inline states on any board size.
                if (n % 3 == 0) MarkLine(order.Items[0], 1);
                if (n % 5 == 1) MarkLine(order.Items[^1], 2);
                // Mixed states, so a done dish cannot be seen washing its modifiers (or the reverse):
                // dish done with its modifiers still open, and one modifier done under an open dish.
                if (n % 4 == 2) order.Items[0].CompletionStage = 1;
                if (n % 4 == 3 && order.Items[0].ModifierCompletionStages.Count > 0)
                    order.Items[0].ModifierCompletionStages[0] = 1;
            }
            orders.AddOrder(order);
            n++;
        }
        Console.WriteLine($"stress: {n} tickets from {dir}");
    }

    /// <summary>
    /// A board that exercises what the mockups actually show: a range of urgency states, a
    /// long multi-item ticket that has to scroll inside its own card, seat/allergy modifier
    /// text, and lines already marked Kitchen Done / Expo Verified so the completion states
    /// are visible in the capture rather than having to be clicked into existence.
    /// </summary>
    private static void SeedBoard(IOrderService orders)
    {
        var now = DateTime.UtcNow;

        KdsOrder Order(string number, string server, string dest, int agedSeconds,
            OrderStatus status, params OrderItem[] items)
        {
            var order = new KdsOrder
            {
                OrderNumber = number,
                ServerName  = server,
                Destination = dest,
                CreatedAt   = now.AddSeconds(-agedSeconds),
                Status      = status,
                Items       = items.ToList(),
            };
            foreach (var item in order.Items)
                while (item.ModifierCompletionStages.Count < item.ModifierList.Length)
                    item.ModifierCompletionStages.Add(0);
            return order;
        }

        static OrderItem Item(string name, int qty, string mods = "", int stage = 0, params int[] modStages)
        {
            var item = new OrderItem { Name = name, Quantity = qty, Modifiers = mods, CompletionStage = stage };
            item.ModifierCompletionStages = modStages.ToList();
            return item;
        }

        // In progress + partially completed — shows the pinned pane and both done states.
        // DB back-channel: dine-in, fired to the kitchen.
        var o1042 = Order("1042", "Sam U.", "Table A2", 258, OrderStatus.InProgress,
            Item("Guacamole", 1, "Chipotle Cream\nQueso", stage: 1, modStages: [2, 0]),
            Item("Street Tacos (3)", 1, "Cilantro Lime Crema", stage: 2));
        o1042.OrderTypeLabel = "DINE-IN"; o1042.IsFired = true;
        orders.AddOrder(o1042);

        // LINEBOARD_SHOTS_PINNED=N: N in-progress tickets, so the pinned pane hits its half-board cap.
        if (int.TryParse(Environment.GetEnvironmentVariable("LINEBOARD_SHOTS_PINNED"), out var pinned))
            for (var i = 1; i < pinned; i++)
            {
                var copy = Order($"{1100 + i}", "Sam U.", "Table A2", 258 + i * 50, OrderStatus.InProgress,
                    Item("Guacamole", 1, "Chipotle Cream\nQueso", stage: 1, modStages: [2, 0]),
                    Item("Street Tacos (3)", 1, "Cilantro Lime Crema", stage: 2));
                orders.AddOrder(copy);
            }

        // Plain active ticket. DB back-channel: phone-in pickup.
        var o1043 = Order("1043", "Jordan R.", "Table B4", 157, OrderStatus.New,
            Item("Burrito", 1, "Steak\nWhite Rice\nPinto Beans\nSour Cream\nCheese\nLettuce"),
            Item("Chips & Salsa", 1));
        o1043.OrderTypeLabel = "PICKUP";
        orders.AddOrder(o1043);

        // Seat-grouped + remake: both were previously dropped by the parser, so the baseline
        // captures never showed them. Seat headers must read as headers over their run of items.
        var seated = Order("1047", "Casey L.", "Table E1", 300, OrderStatus.New,
            Item("Guacamole", 1, "Chipotle Cream"),
            Item("Street Tacos (3)", 1, "Cilantro Lime Crema"),
            Item("Burrito Bowl", 1, "Chicken\nNo Sour Cream\nExtra Cheese\nDouble Meat\nSub Brown Rice\nLight Sauce\nAllergen: Tree Nuts"));
        seated.Items[0].SeatLabel = "SEAT 1";
        seated.Items[1].SeatLabel = "SEAT 2";
        seated.Items[2].SeatLabel = "SEAT 2";
        seated.IsRemake = true;
        // DB back-channel: dine-in, and the last item was voided off the check → struck + dimmed.
        seated.OrderTypeLabel = "DINE-IN";
        seated.Items[2].IsVoided = true;
        orders.AddOrder(seated);

        // Past the 5-minute warning threshold. DB back-channel: delivery, on hold (fire-at time).
        var o1044 = Order("1044", "D. Martin", "Table C1", 432, OrderStatus.New,
            Item("Tacos", 2, "Carnitas\nOnions\nCilantro\nSalsa Roja"),
            Item("Chips & Queso", 1),
            Item("Agua Fresca", 1, "Horchata"));
        o1044.OrderTypeLabel = "DELIVERY"; o1044.IsHeld = true;
        orders.AddOrder(o1044);

        // Past the 10-minute overdue threshold. DB back-channel: takeout, already paid.
        var o1041 = Order("1041", "J. Smith", "Table D3", 767, OrderStatus.New,
            Item("Burrito Bowl", 1, "Chicken\nBrown Rice\nBlack Beans\nFajita Veg\nPico de Gallo\nGuacamole"),
            Item("Quesadilla", 1, "Chicken\nNo Sour Cream"),
            Item("Chips & Guacamole", 1, "No Salt"),
            Item("Fountain Drink", 2));
        o1041.OrderTypeLabel = "TAKEOUT"; o1041.IsPaid = true;
        orders.AddOrder(o1041);

        // NB: four tickets on purpose. One pins to the in-progress pane and three queue, which
        // is exactly the default ColumnCount, so the capture shows full-width cards instead of a
        // clipped fifth column and a horizontal scrollbar.
    }
}
