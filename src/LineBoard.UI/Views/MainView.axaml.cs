using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Services;
using LineBoard.Core.ViewModels;
using LineBoard.UI.Input;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

public partial class MainView : UserControl
{
    private Dictionary<Key, KdsAction> _map = new();

    public MainView()
    {
        InitializeComponent();
        RebuildMap();
        if (TvRemote.Enabled)
        {
            Classes.Add("tv-remote");
            SettingsHost.PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty) OnSettingsVisibilityForRemote(SettingsHost.IsVisible);
            };
        }
        if (this.FindControl<Border>("SettingsHost") is { } host)
            host.SizeChanged += (_, e) => ApplySettingsLayout(e.NewSize);
        SizeChanged += (_, _) => { ApplyRailDensity(); ApplyViewport(); };
    }

    // PHONE: the view model decides compact from the size the screen actually gives the board
    // (unzoomed, after system-bar insets). Rotation arrives here as a plain resize.
    private void ApplyViewport()
    {
        if (DataContext is not KdsViewModel vm) return;
        var w = Bounds.Width - Padding.Left - Padding.Right;
        var h = Bounds.Height - Padding.Top - Padding.Bottom;
        if (vm.SetViewport(w, h)) ApplySkinTemplates();
        Classes.Set("compact", vm.IsCompact);
    }

    // Android 15+ draws every app edge to edge: without this the rail sat under the status bar and
    // the bottom of every card under the gesture bar. A KDS is a
    // dedicated screen, so the system bars are hidden (a swipe still reveals them) and whatever
    // the display reserves - a camera cutout, a bar that will not hide - becomes padding.
    private Avalonia.Controls.Platform.IInsetsManager? _insets;

    private void ApplySafeArea(TopLevel? top)
    {
        if (top?.InsetsManager is not { } insets) return;
        // Edge-to-edge so the hidden status bar's slot is painted by our own background (padded by
        // SafeAreaPadding) instead of the window's white theme colour.
        try { insets.DisplayEdgeToEdge = true; insets.IsSystemBarVisible = false; } catch (System.Exception) { /* not supported here */ }
        if (_insets is not null) _insets.SafeAreaChanged -= OnSafeAreaChanged;
        _insets = insets;
        insets.SafeAreaChanged += OnSafeAreaChanged;
        PadForSafeArea();
    }

    private void OnSafeAreaChanged(object? sender, Avalonia.Controls.Platform.SafeAreaChangedArgs e) => PadForSafeArea();

    private void PadForSafeArea()
    {
        if (_insets is null) return;
        Padding = _insets.SafeAreaPadding;
        ApplyViewport();
    }

    // ALLOW MINIMIZE's board button drops its MINIMIZE label below this many logical px of rail
    // width (portrait 800, a zoomed-in board), leaving the 48px icon key so it still fits.
    public const double NarrowRailWidth = 1000;

    private void ApplyRailDensity()
    {
        var scale = (DataContext as KdsViewModel)?.UiScale ?? 1.0;
        if (scale <= 0) scale = 1.0;
        Classes.Set("narrow-rail", Bounds.Width / scale < NarrowRailWidth);
        Classes.Set("low-motion", LineBoard.Core.Layout.RenderBudget.Pages is not null);
        Classes.Set("flat", LineBoard.Core.Layout.RenderBudget.FlatCards);
    }

    // ── Settings: panel on a wide screen, full screen on a tablet / kiosk ─────────────────
    // A full-screen Settings is hard to use with a mouse. At 1366+ wide with 860+ tall there is room to keep the board
    // in view, so Settings becomes a centred panel (max 1200x760, shrinking with the window) over
    // the dimmed board. tablet 1280x800, kiosk 1024x768 and the 800x1280 portrait tablet keep the
    // full-screen touch layout unchanged.
    public const double PanelMinWidth = 1366, PanelMinHeight = 860;
    public const double PanelMaxWidth = 1200, PanelMaxHeight = 760;

    /// <summary>True when Settings shows as a panel for a host area of this size.</summary>
    public static bool UsesSettingsPanel(Size area) => area.Width >= PanelMinWidth && area.Height >= PanelMinHeight;

    private void ApplySettingsLayout(Size area)
    {
        if (this.FindControl<Border>("SettingsFrame") is not { } frame) return;
        var pane = this.FindControl<SettingsView>("SettingsPane");
        var panel = UsesSettingsPanel(area);
        if (pane is not null) pane.IsPanel = panel;
        // TV head: the touch layout is sized for a 1280x800 panel; a 1080p TV at Android's density is
        // ~960x540 logical, so the drawer is scaled to fit (it is driven by a remote, not fingers).
        if (pane is not null && TvRemote.Enabled)
        {
            double k = Math.Min(1.0, Math.Min(area.Height / 800.0, area.Width / 1280.0));
            SettingsScale.LayoutTransform = k < 0.999 ? new ScaleTransform(k, k) : null;
        }
        if (panel)
        {
            frame.Width  = Math.Min(PanelMaxWidth,  area.Width  - 96);
            frame.Height = Math.Min(PanelMaxHeight, area.Height - 96);
            frame.HorizontalAlignment = HorizontalAlignment.Center;
            frame.VerticalAlignment   = VerticalAlignment.Center;
            frame.CornerRadius    = new CornerRadius(12);
            frame.BorderThickness = new Thickness(1);
            frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("SettingsBorder"));
            frame.BoxShadow       = BoxShadows.Parse("0 12 48 0 #99000000");
        }
        else
        {
            frame.Width = double.NaN;
            frame.Height = double.NaN;
            frame.HorizontalAlignment = HorizontalAlignment.Stretch;
            frame.VerticalAlignment   = VerticalAlignment.Stretch;
            frame.CornerRadius    = default;
            frame.BorderThickness = default;
            frame.BoxShadow       = default;
        }
    }

    /// <summary>
    /// Point the queue and pinned panes at the ACTIVE SKIN'S ticket template.
    ///
    /// Each preset owns its own ticket geometry (see the composition note at the top of
    /// MainView.axaml), so the board cannot use one shared template with per-skin classes.
    /// The alternative — stacking all five layouts in one template and toggling IsVisible —
    /// would build four dead visual trees for every card on a GPU-less kiosk, so the choice
    /// is made once here instead, whenever the skin changes.
    /// </summary>
    private string? _appliedTemplateKey;

    private void ApplySkinTemplates(string? preset = null)
    {
        preset ??= (DataContext as KdsViewModel)?.ThemePreset;

        var key = preset switch
        {
            "ClassicContrast" => "ClassicCardTemplate",
            "DarkKitchen"     => "DarkCardTemplate",
            "DenseTerminal"   => "AmberCardTemplate",
            "GreenTerminal"   => "GreenCardTemplate",
            "LiveOps"         => "LiveOpsCardTemplate",
            "CleanSquare" or "HighContrast" => LineBoard.Core.Layout.RenderBudget.LeanCards ? "LeanCleanSquareCardTemplate" : "CleanSquareCardTemplate",
            "Charcoal"      => "CharcoalCardTemplate",
            "ModernMonochrome"=> "GreenCardTemplate",
            "TouchWorkflow"   => "HybridCardTemplate",
            "Fleet"           => LineBoard.Core.Layout.RenderBudget.LeanCards ? "LeanFleetCardTemplate" : "FleetCardTemplate",
            _                 => "HybridCardTemplate",
        };

        // Same skin as last time (every Settings close lands here): leave the panes alone. A new
        // template instance recreates every card from scratch - 0.5-1 s and a 2 s stall per Settings
        // close on a low-end TV box - for nothing.
        if (key == _appliedTemplateKey) { ApplyUiScale(); return; }
        if (!this.TryGetResource(key, null, out var found)) return;
        if (found is not IDataTemplate skinTemplate) return;
        _appliedTemplateKey = key;
        // Long tickets carry over: the panes also hold page SPACERS, which the skin template must
        // never build a ticket for.
        IDataTemplate template = new CarryOverTemplate(skinTemplate);

        // Both queue panes get the template; only one of them is visible (see MainView.axaml) -
        // Charcoal uses the column-fill pane, every other skin the row-wrapping one.
        if (this.FindControl<ItemsControl>("OrdersItems") is { } queue) queue.ItemTemplate = template;
        if (this.FindControl<ItemsControl>("OrdersColumnItems") is { } columns) columns.ItemTemplate = template;

        if (this.FindControl<ItemsControl>("PinnedItems") is { } pinned) pinned.ItemTemplate = template;

        ApplyUiScale();
    }

    /// <summary>
    /// Applies the configured board zoom (see MainView.axaml, ScaleRoot). Assigned in code
    /// rather than bound: a LayoutTransform sits outside the visual tree, so it has no
    /// DataContext of its own to bind through.
    /// </summary>
    private void ApplyUiScale()
    {
        if (this.FindControl<LayoutTransformControl>("ScaleRoot") is not { } host) return;
        var scale = (DataContext as KdsViewModel)?.UiScale ?? 1.0;
        // 1.0 gets no transform at all - an identity ScaleTransform still forces the extra
        // measure/arrange pass, and every existing site runs at native scale.
        host.LayoutTransform = Math.Abs(scale - 1.0) < 0.001
            ? null
            : new ScaleTransform(scale, scale);
        ApplyRailDensity();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        var top = TopLevel.GetTopLevel(this);
        top?.AddHandler(InputElement.KeyDownEvent, OnGlobalKeyDown, RoutingStrategies.Tunnel);
        ApplySafeArea(top);

        if (DataContext is KdsViewModel vm)
        {
            vm.SettingsApplied -= OnSettingsApplied;
            vm.SettingsApplied += OnSettingsApplied;
            vm.BoardRebuilt -= OnBoardRebuilt;
            vm.BoardRebuilt += OnBoardRebuilt;
            // Live theme preview from the settings drawer swaps the palette AND the ticket
            // template, otherwise picking a skin recolours the old skin's layout.
            vm.ThemePreviewRequested -= OnThemePreviewRequested;
            vm.ThemePreviewRequested += OnThemePreviewRequested;
        }

        ApplySkinTemplates();

        LayoutUpdated -= OnBoardLayoutUpdated;
        LayoutUpdated += OnBoardLayoutUpdated;

        var web = App.Services?.GetService<IWebSettingsServer>();
        if (web is not null)
        {
            // /health answers, remotely and in one request, the questions support could not answer
            // before: is the port bound, when did a ticket last arrive, is the UI thread still
            // ticking (a wedged UI keeps the web server alive, so "the page loads" proved nothing),
            // is the DB feed connected, and is the licence about to block the display.
            web.HealthJson = () =>
            {
                var listener = App.Services?.GetService<IPrinterListenerService>();
                var feed     = App.Services?.GetService<IPosFeedService>();
                // NEVER touch a control property (DataContext) here - this runs on the web server's
                // thread and Avalonia throws "Call from invalid thread". The view model is a DI
                // singleton, so resolve it from the container instead.
                var vmLocal  = App.Services?.GetService<KdsViewModel>();
                string Iso(DateTime? t) => t is { } v ? $"\"{v:yyyy-MM-ddTHH:mm:ssZ}\"" : "null";
                double? staleSec = vmLocal is null ? null : vmLocal.SecondsSinceLastTick;
                return "{" +
                    $"\"listening\":{(listener?.IsListening == true).ToString().ToLowerInvariant()}," +
                    $"\"listenerError\":{(listener?.LastError is { } e ? $"\"{e.Replace("\"", "'")}\"" : "null")}," +
                    $"\"lastTicketUtc\":{Iso(listener?.LastTicketUtc)}," +
                    $"\"droppedTickets\":{listener?.DroppedTickets ?? 0}," +
                    $"\"activeOrders\":{vmLocal?.ActiveOrderCount ?? 0}," +
                    $"\"uiSecondsSinceTick\":{(staleSec is { } ss ? ss.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "null")}," +
                    $"\"dbFeedRunning\":{(feed?.IsRunning == true).ToString().ToLowerInvariant()}," +
                    $"\"dbFeedError\":{(feed?.LastError is { } fe ? $"\"{fe.Replace("\"", "'")}\"" : "null")}," +
                    $"\"dbFeedLastPollUtc\":{Iso(feed?.LastPollUtc)}," +
                    $"\"licenseState\":\"{vmLocal?.LicenseStateName ?? "unknown"}\"," +
                    $"\"droppedLogLines\":{DiagnosticsLog.DroppedLines}" +
                    "}";
            };
            web.SettingsChanged -= OnRemoteSettingsChanged;
            web.SettingsChanged += OnRemoteSettingsChanged;
        }

        // Browser board relay (opt-in): commands from a browser are applied on THIS thread, the
        // one that owns the board, and the board is reconciled straight after. Without the
        // refresh an item tap made in a browser would not show here until the next structural
        // change, because the tick only rebuilds when ids or statuses move.
        var relay = App.Services?.GetService<LineBoard.Core.Relay.IBoardRelay>();
        if (relay is not null)
        {
            relay.Dispatch = apply => Dispatcher.UIThread.Post(() =>
            {
                apply();
                App.Services?.GetService<KdsViewModel>()?.RefreshBoard();
            });
        }

        // Licence changed after startup (pasted on the LAN page, renewed / checked in with the
        // server): re-read now so the banner clears at once, not on the next minute tick.
        if (App.Services?.GetService<LineBoard.Core.Licensing.ILicenseService>() is LineBoard.Core.Licensing.LicenseService lic)
        {
            lic.Changed -= OnLicenseChanged;
            lic.Changed += OnLicenseChanged;
        }

        RebuildMap();
    }

    private void OnLicenseChanged()
        => Dispatcher.UIThread.Post(() => App.Services?.GetService<KdsViewModel>()?.RefreshLicense());

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        var top = TopLevel.GetTopLevel(this);
        top?.RemoveHandler(InputElement.KeyDownEvent, OnGlobalKeyDown);
        LayoutUpdated -= OnBoardLayoutUpdated;

        if (DataContext is KdsViewModel vm)
        {
            vm.SettingsApplied -= OnSettingsApplied;
            vm.ThemePreviewRequested -= OnThemePreviewRequested;
        }

        var web = App.Services?.GetService<IWebSettingsServer>();
        if (web is not null)
            web.SettingsChanged -= OnRemoteSettingsChanged;
        if (App.Services?.GetService<LineBoard.Core.Licensing.ILicenseService>() is LineBoard.Core.Licensing.LicenseService lic)
            lic.Changed -= OnLicenseChanged;
    }

    private void OnSettingsApplied()
    {
        RebuildMap();
        ApplySkinTemplates();
        // Off the UI thread: Restart() waits for the old accept loop to unwind, and the board must
        // not freeze for that whole time every time someone saves settings.
        var listener = App.Services?.GetService<IPrinterListenerService>();
        if (listener is not null) System.Threading.Tasks.Task.Run(listener.Restart);
    }

    private void OnThemePreviewRequested(string preset) => ApplySkinTemplates(preset);

    // Settings changed from the LAN web page — fires on a background thread, so marshal
    // to the UI thread before touching the view-model / view.
    private void OnRemoteSettingsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is KdsViewModel vm) vm.NotifySettingsChanged();
            OnSettingsApplied();
        });
    }

    private void OnGlobalKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not KdsViewModel vm) return;
        if (vm.IsSettingsOpen)
        {
            // Settings owns key input while open. Esc closes it (asking first when there are
            // unsaved edits) - except inside a key-assignment box, where Esc is a key to assign.
            // The TV remote's Menu button closes it the same way.
            bool inArmedBox = e.Source is TextBox { Tag: string } box && box.Classes.Contains("armed");
            if ((e.Key == Key.Escape || (TvRemote.Enabled && e.Key == TvRemote.Menu))
                && e.Source is not TextBox { Tag: string })
            {
                vm.HandleSettingsEscape();
                e.Handled = true;
                return;
            }
            // TV remote: the D-pad walks Settings in reading order (Down/Right = next control,
            // Up/Left = previous). Geometry-based XYFocus was tried first and jumped from the tab
            // row straight to CANCEL, so it is predictable order instead. An armed key box keeps
            // the arrows: they are assignable keys there.
            if (TvRemote.Enabled && !inArmedBox && e.Key is Key.Down or Key.Right or Key.Up or Key.Left)
            {
                MoveSettingsFocus(e.Key);
                e.Handled = true;
            }
            return;
        }
        if (TvRemote.Enabled)
        {
            if (e.Key == TvRemote.Menu && !vm.ShowTrash)
            {
                if (vm.OpenSettingsCommand.CanExecute(null)) vm.OpenSettingsCommand.Execute(null);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && vm.ShowTrash)
            {
                vm.CloseTrashCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }
        if (TvRemote.TryMapAction(e.Key, out var action) || _map.TryGetValue(e.Key, out action))
        {
            // LATENCY INSTRUMENTATION: time the WHOLE button-to-render path, not just the handler.
            //  • handler = time HandleAction takes to APPLY the change (VM work).
            //  • rendered = keypress → the change flushed to the compositor (the frame that puts it
            //    on screen). RequestCompositionUpdate fires after layout+render of the dirtied visuals,
            //    so it captures handler + layout + render — everything but the final GPU scan-out.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            vm.HandleAction(action);
            e.Handled = true;
            long handlerMs = sw.ElapsedMilliseconds;

            var comp = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(this)?.Compositor;
            if (comp is not null)
                comp.RequestCompositionUpdate(() =>
                {
                    sw.Stop();
                    DiagnosticsLog.Info("perf",
                        $"latency {action} handler={handlerMs}ms rendered={sw.ElapsedMilliseconds}ms cards={vm.Orders.Count + vm.PinnedOrders.Count}");
                });

            // Keep the relevant card on screen. For In Progress this follows the card
            // to its new pinned-to-front position so it doesn't scroll out of view.
            if (action is KdsAction.PrevCard or KdsAction.NextCard
                       or KdsAction.Bump or KdsAction.Recall or KdsAction.InProgress)
                BringSelectionIntoView();
        }
    }

    // Lean card: a tap on a line is the item tap (there are no separate modifier rows).
    private void OnLeanLineTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (sender is Control { DataContext: ItemLineViewModel line } && DataContext is KdsViewModel vm
            && vm.TouchItemCommand.CanExecute(line))
        {
            vm.TouchItemCommand.Execute(line);
            e.Handled = true;
        }
    }

    // Tap / click a card to select (focus) it — touch and mouse share this pointer path.
    private void OnCardTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (sender is Control { DataContext: LineBoard.Core.ViewModels.OrderCardViewModel card }
            && DataContext is KdsViewModel vm)
            vm.SelectOrderCommand.Execute(card.Id);
    }

    private void BringSelectionIntoView()
    {
        // Defer until after RefreshOrders rebuilds the item containers + lays out,
        // then scroll the selected card's index into view DIRECTLY (don't rely on
        // the container being realized yet — that caused a one-step-behind scroll).
        Dispatcher.UIThread.Post(() =>
        {
            // Whichever queue pane is live: the column pane whenever the board pages sideways
            // (BOARD FILLS: COLUMNS, the default, and always Charcoal), else the rows pane.
            // The first part of a carried-over ticket is the one brought into view.
            var columnFill = (DataContext as KdsViewModel)?.IsColumnFlow == true;
            var sv    = this.FindControl<ScrollViewer>(columnFill ? "OrdersColumnScroll" : "OrdersScroll");
            var items = this.FindControl<ItemsControl>(columnFill ? "OrdersColumnItems"  : "OrdersItems");
            if (sv is null || items is null || DataContext is not KdsViewModel vm) return;

            int idx = -1;
            for (int i = 0; i < vm.Orders.Count; i++)
                if (vm.Orders[i].IsSelected) { idx = i; break; }
            if (idx < 0) return;

            items.UpdateLayout();   // force container realization for the new list

            if (items.ContainerFromIndex(idx) is Control c)
            {
                // The responsive panel wraps rows, so keep both axes in view.
                var b = c.Bounds;
                double left = b.X, right = b.X + b.Width;
                double top = b.Y, bottom = b.Y + b.Height;
                double x = sv.Offset.X, y = sv.Offset.Y;

                if (left < x) x = left;
                else if (right > x + sv.Viewport.Width) x = right - sv.Viewport.Width;
                if (top < y) y = top;
                else if (bottom > y + sv.Viewport.Height) y = bottom - sv.Viewport.Height;

                sv.Offset = new Vector(Math.Max(0, x), Math.Max(0, y));
                DiagnosticsLog.Info("nav", $"follow idx={idx} card=({b.X:0},{b.Y:0} {b.Width:0}x{b.Height:0}) viewport={sv.Viewport.Width:0}x{sv.Viewport.Height:0} offset={sv.Offset.X:0},{sv.Offset.Y:0} extent={sv.Extent.Width:0}x{sv.Extent.Height:0}");
            }
            else DiagnosticsLog.Info("nav", $"follow idx={idx} no container (cards={vm.Orders.Count})");
        }, DispatcherPriority.Background);
    }

    private void RebuildMap()
    {
        var map = new Dictionary<Key, KdsAction>();
        var settings = App.Services?.GetService<ISettingsService>();
        if (settings is not null)
        {
            foreach (var (action, name) in settings.Current.ButtonMappings)
                if (Enum.TryParse<Key>(name, ignoreCase: true, out var key))
                    map[key] = action;
        }
        _map = map;
    }
}
