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
    // the bottom of every card under the gesture bar (Pixel 10 Pro, 2026-10-17). A KDS is a
    // dedicated screen, so the system bars are hidden (a swipe still reveals them) and whatever
    // the display reserves - a camera cutout, a bar that will not hide - becomes padding.
    private Avalonia.Controls.Platform.IInsetsManager? _insets;

    private void ApplySafeArea(TopLevel? top)
    {
        if (top?.InsetsManager is not { } insets) return;
        // Edge-to-edge so the hidden status bar's slot is painted by our own background (padded by
        // SafeAreaPadding) instead of the window's white theme colour (Pixel 10 Pro, 2026-10-17).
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
    // the owner (2026-10-05): "the new settings are way better.. but do they have to take the whole
    // screen? hard for mouse users". At 1366+ wide with 860+ tall there is room to keep the board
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
        // close on the Fire TV - for nothing.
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

    // ══════════════════════════════════════════════════════════════════════════════════
    // LONG TICKETS: CARRY OVER - measure what was actually rendered, hand it to the plan.
    //
    // The split is decided in Core (TicketSplitter / BoardPagePlanner) from REAL rendered heights:
    // each dish block (qty + wrapped name + modifier rows + gap), the band above the list, the
    // list padding, the footer and the card's bottom inset - read straight off the skin's own
    // template, so a skin's fonts, wrapping width and paddings are what decide, never an
    // estimate. A new ticket renders whole for one layout pass, is measured, and the board
    // re-plans; the next measurement reproduces the same numbers, so it settles.
    //
    // Cost per pass (it runs after layout passes, coalesced, at Background priority): a direct
    // walk card Border -> Grid rows -> realised line containers; modifier rows are descended into
    // only for a dish that is already cut or taller than 40% of the pane. No visual-tree search.
    // ══════════════════════════════════════════════════════════════════════════════════
    private bool _carryMeasurePending;

    // Only re-measure when something that decides the plan may have moved: the cards (plan
    // signature), the board size, or the text/skin settings - plus a 10 s backstop for changes
    // none of those see (e.g. an order's lines edited in place). Every per-second timer tick
    // re-laid the board and re-ran the walk over every card; on a low-end tablet that was a steady
    // ~19% UI-thread CPU on an idle board (2026-10-16).
    // PERF INSTRUMENTATION (2026-10-16): where does a board change spend its time on a Fire TV?
    //  • RebuildFrom (VM) = collection work; the new cards' trees are built in the layout pass.
    //  • "layout after rebuild" = rebuild end -> the Loaded-priority job after the next layout pass,
    //    i.e. template materialisation + styling + measure of the new cards (logged when >= 50 ms).
    //  • "carry walk" = the carry-over measure walk when it runs.
    //  • latency ... rendered= (above) = everything up to the compositor.
    // Found with these: a skin card costs ~800 ms to first-measure on a Fire TV (~300 controls at
    // ~2 ms each), a LeanItemBlock card ~60 ms - hence RenderBudget.LeanCards.
    private void OnBoardRebuilt()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Dispatcher.UIThread.Post(() =>
        {
            if (sw.ElapsedMilliseconds >= 50)
                DiagnosticsLog.Info("perf", $"layout after rebuild {sw.ElapsedMilliseconds}ms");
        }, DispatcherPriority.Loaded);
    }

    private string _lastMeasureKey = "";
    private long _lastMeasureAt;

    private void OnBoardLayoutUpdated(object? sender, EventArgs e)
    {
        if (_carryMeasurePending) return;
        if (DataContext is not KdsViewModel { IsCarryOver: true } vm) return;
        var key = string.Join("|", vm.CarryPlanSignature, Math.Round(Bounds.Width), Math.Round(Bounds.Height),
            vm.ThemePreset, vm.ItemFontSize, vm.ModifierFontSize, vm.UiScale, vm.IsColumnFlow);
        long now = Environment.TickCount64;
        if (key == _lastMeasureKey && now - _lastMeasureAt < 10_000) return;
        _lastMeasureKey = key;
        _lastMeasureAt = now;
        _carryMeasurePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            MeasureCarryOver();
            DiagnosticsLog.Info("perf", $"carry walk {sw.ElapsedMilliseconds}ms");
        }, DispatcherPriority.Background);
    }

    /// <summary>Measure the board and report it. Returns true when the plan changed (the render harness loops on it).</summary>
    public bool MeasureCarryOver()
    {
        _carryMeasurePending = false;
        if (DataContext is not KdsViewModel vm || !vm.IsCarryOver) return false;

        bool columnFlow = vm.IsColumnFlow;
        var queue  = this.FindControl<ItemsControl>(columnFlow ? "OrdersColumnItems" : "OrdersItems");
        var scroll = this.FindControl<ScrollViewer>(columnFlow ? "OrdersColumnScroll" : "OrdersScroll");
        var pinned = this.FindControl<ItemsControl>("PinnedItems");
        if (queue is null || scroll is null || !scroll.IsVisible) return false;

        // The height a card may take: the column pane is pinned to the board height; the rows
        // pane scrolls, so a card must fit its viewport.
        double paneHeight = columnFlow ? queue.Bounds.Height : scroll.Viewport.Height;
        if (paneHeight <= 0) return false;
        double pinnedHeight = pinned is { Bounds.Height: > 0 } ? pinned.Bounds.Height : paneHeight;

        var readings = new Dictionary<Guid, TicketReading>();
        double slotWidth = 0;
        var probe = RenderBudget.LeanCards ? _leanProbe : null;
        ReadPane(queue, paneHeight, readings, ref slotWidth, probe);
        if (pinned is not null) ReadPane(pinned, pinnedHeight, readings, ref slotWidth, probe);
        if (slotWidth <= 0) return false;

        double viewWidth = scroll.Viewport.Width > 0 ? scroll.Viewport.Width : scroll.Bounds.Width;
        int perPage = Math.Max(1, (int)Math.Floor((viewWidth + 1) / slotWidth));
        var epoch = string.Join("|", vm.ThemePreset, Math.Round(slotWidth), vm.ItemFontSize,
            vm.ModifierFontSize, vm.UiScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), columnFlow);

        var measures = new Dictionary<Guid, TicketMeasure>(readings.Count);
        foreach (var (id, reading) in readings)
            if (reading.Build() is { } m) measures[id] = m;
        if (probe is not null)
        {
            // The probe's line geometry was observed above; pair it with real chrome from this epoch.
            _leanProbe.Commit(epoch, measures.Values.FirstOrDefault());
            vm.PreMeasure ??= PreMeasureLean;
        }

        return vm.ReportCarryMeasurements(epoch,
            new BoardGeometry(paneHeight, slotWidth, perPage, columnFlow),
            new BoardGeometry(pinnedHeight, slotWidth, int.MaxValue, ColumnFlow: false),
            measures);
    }

    // LEVER C: TextLayout pre-measure for new lean tickets (see Layout/LeanPreMeasure).
    private readonly LineBoard.UI.Layout.LeanPreMeasure _leanProbe = new();
    private TicketMeasure? PreMeasureLean(LineBoard.Core.Models.KdsOrder order)
    {
        if (!RenderBudget.LeanCards || DataContext is not KdsViewModel vm) return null;
        if (_leanProbe.Epoch != vm.CarryEpoch) return null;     // text size / skin / width moved: wait for the walk
        return _leanProbe.Measure(order);
    }

    /// <summary>Diagnostics (Shots harness): every realized lean line, real height vs the TextLayout pre-measure.</summary>
    public IEnumerable<(double Real, double Synth, double Width, string Text)> PreMeasureSelfCheck()
    {
        if (!_leanProbe.Ready) yield break;
        foreach (var blk in this.GetVisualDescendants().OfType<LineBoard.UI.Controls.LeanItemBlock>())
            if (blk.DataContext is ItemLineViewModel line && blk.Bounds.Width > 0)
                yield return _leanProbe.Compare(blk, line);
    }

    private static void ReadPane(ItemsControl pane, double paneHeight, Dictionary<Guid, TicketReading> readings, ref double slotWidth,
        LineBoard.UI.Layout.LeanPreMeasure? probe = null)
    {
        foreach (var container in pane.GetRealizedContainers())
        {
            if (container.DataContext is not OrderCardViewModel card || card.IsSpacer || card.IsRetired) continue;
            if (container is not ContentPresenter { Child: Border root } || root.Child is not Grid grid) continue;

            // The item list is the grid child that is (or scrolls) an ItemsControl; the footer is the
            // row under it. Most skins put the list in row 1, Fleet in row 2 (its accent bar is row 0) -
            // a hard-coded row 1 meant Fleet was never measured, so it never carried over (2026-10-18).
            Control? host = null, foot = null;
            foreach (var child in grid.Children)
                if (child is ItemsControl or ScrollViewer { Content: ItemsControl }) { host = child; break; }
            if (host is not null)
            {
                int footRow = Grid.GetRow(host) + 1;
                foreach (var child in grid.Children)
                    if (Grid.GetRow(child) == footRow) { foot = child; break; }
            }
            var list = host as ItemsControl ?? (host as ScrollViewer)?.Content as ItemsControl;
            if (host is null || list is null) continue;
            if (host.TranslatePoint(new Point(0, 0), root) is not { } origin) continue;

            slotWidth = Math.Max(slotWidth, container.Bounds.Width);

            if (!readings.TryGetValue(card.Id, out var reading))
                readings[card.Id] = reading = new TicketReading(card.OrderItems);

            double rows = 0;
            foreach (var lineContainer in list.GetRealizedContainers())
            {
                if (lineContainer.DataContext is not ItemLineViewModel line) continue;
                double h = lineContainer.DesiredSize.Height;
                rows += h;
                if (probe is not null && lineContainer is ContentPresenter { Child: Border { Child: LineBoard.UI.Controls.LeanItemBlock blk } })
                    probe.ObserveLine(blk, lineContainer);
                bool cut = line.IsContinuation || line.ModifierStart > 0
                           || line.Modifiers.Count < line.Item.ModifierList.Length;
                if ((cut || h > 0.4 * paneHeight) && line.Modifiers.Count > 0
                    && FindModifierList(lineContainer, line) is { } mods)
                {
                    double modRows = 0;
                    foreach (var modContainer in mods.GetRealizedContainers())
                    {
                        if (modContainer.DataContext is not ModifierLineViewModel ml) continue;
                        reading.SetModifier(line.Index, ml.ModifierIndex, modContainer.DesiredSize.Height);
                        modRows += modContainer.DesiredSize.Height;
                    }
                    reading.SetHead(line.Index, h - modRows, line.IsContinuation);
                }
                else
                {
                    reading.SetWhole(line.Index, h, line.IsContinuation);
                }
            }

            // Chrome. Above the list: the card's outer margin + everything above row 1 (the band);
            // the list's own padding; the footer if this part shows it (NaN = not on screen here);
            // below: grid margin, card border / padding, outer margin.
            double head = root.Margin.Top + origin.Y - host.Margin.Top;
            // The first part carries the band; a continuation part carries whatever the skin puts
            // there instead (Clean Square / Charcoal: a slim strip), measured separately so the
            // plan fills the space the dropped band frees up.
            if (card.IsContinuationPart)
                reading.ContHeadChrome = double.IsNaN(reading.ContHeadChrome) ? head : Math.Max(reading.ContHeadChrome, head);
            else
                reading.HeadChrome = double.IsNaN(reading.HeadChrome) ? head : Math.Max(reading.HeadChrome, head);
            reading.ListChrome = Math.Max(double.IsNaN(reading.ListChrome) ? 0 : reading.ListChrome, host.DesiredSize.Height - rows);
            if (foot is not null && foot.IsVisible) reading.Footer = foot.DesiredSize.Height;
            else if (card.ShowFooter) reading.Footer = 0;      // a skin without a ticket footer (Modern Monochrome)
            reading.BottomChrome = root.Margin.Bottom + root.BorderThickness.Bottom + root.Padding.Bottom + grid.Margin.Bottom;
        }
    }

    /// <summary>The modifier rows' ItemsControl inside one dish block (bound to that line's Modifiers).</summary>
    private static ItemsControl? FindModifierList(Control block, ItemLineViewModel line)
    {
        foreach (var v in block.GetVisualDescendants())
            if (v is ItemsControl ic && ReferenceEquals(ic.ItemsSource, line.Modifiers)) return ic;
        return null;
    }

    /// <summary>One pass's measurements of one ticket, gathered across all of its part cards.</summary>
    private sealed class TicketReading
    {
        private readonly IReadOnlyList<LineBoard.Core.Models.OrderItem> _items;
        private readonly double[] _whole;
        private readonly double[] _head;
        private readonly double[] _contHead;
        private readonly double[][] _mods;
        public double HeadChrome = double.NaN;
        public double ContHeadChrome = double.NaN;
        public double ListChrome = double.NaN;
        public double Footer = double.NaN;
        public double BottomChrome = double.NaN;

        public TicketReading(IReadOnlyList<LineBoard.Core.Models.OrderItem> items)
        {
            _items = items;
            _whole = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _head = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _contHead = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _mods = items.Select(i => Enumerable.Repeat(double.NaN, i.ModifierList.Length).ToArray()).ToArray();
        }

        public void SetWhole(int item, double h, bool continuation)
        {
            if ((uint)item >= (uint)_whole.Length) return;
            if (continuation) _contHead[item] = h;   // a "(cont.)" piece with no rows of its own
            else _whole[item] = h;
        }

        public void SetHead(int item, double h, bool continuation)
        {
            if ((uint)item >= (uint)_head.Length) return;
            if (continuation) _contHead[item] = Math.Max(double.IsNaN(_contHead[item]) ? 0 : _contHead[item], h);
            else _head[item] = h;
        }

        public void SetModifier(int item, int modifier, double h)
        {
            if ((uint)item >= (uint)_mods.Length || (uint)modifier >= (uint)_mods[item].Length) return;
            _mods[item][modifier] = h;
        }

        public TicketMeasure? Build()
        {
            var items = new List<ItemMeasure>(_items.Count);
            for (int i = 0; i < _items.Count; i++)
            {
                var count = _items[i].ModifierList.Length;
                var cont = double.IsNaN(_contHead[i]) ? (double?)null : _contHead[i];
                if (!double.IsNaN(_head[i]) && _mods[i].All(m => !double.IsNaN(m)))
                    items.Add(new ItemMeasure { Head = _head[i], Modifiers = _mods[i], ModifierCount = count, ContinuationHead = cont });
                else if (!double.IsNaN(_whole[i]))
                    items.Add(new ItemMeasure { Head = _whole[i], ModifierCount = count, ContinuationHead = cont });
                else
                    return null;     // a line not on screen this pass: keep the last full reading
            }
            if (double.IsNaN(HeadChrome) || double.IsNaN(ListChrome)) return null;
            return new TicketMeasure
            {
                HeadChrome = HeadChrome,
                ContHeadChrome = ContHeadChrome,
                ListChrome = ListChrome,
                Footer = Footer,
                BottomChrome = BottomChrome,
                Items = items,
            };
        }
    }

    /// <summary>
    /// The pane's item template: the active skin's ticket for a ticket (or a ticket PART), and an
    /// invisible, untappable slot-sized box for a page spacer. Forwards recycling to the skin
    /// template so ticket containers keep being reused; a spacer is never recycled into a ticket.
    /// </summary>
    private sealed class CarryOverTemplate : IRecyclingDataTemplate
    {
        private const string SpacerTag = "carry-spacer";
        private readonly IDataTemplate _inner;
        public CarryOverTemplate(IDataTemplate inner) => _inner = inner;

        public bool Match(object? data) => true;

        public Control? Build(object? param) => Build(param, null);

        public Control? Build(object? data, Control? existing)
        {
            if (data is OrderCardViewModel { IsSpacer: true })
            {
                var spacer = new Border { Tag = SpacerTag, IsHitTestVisible = false, Background = null };
                spacer.Bind(Layoutable.WidthProperty, new Avalonia.Data.Binding(nameof(OrderCardViewModel.SpacerWidth)));
                spacer.Bind(Layoutable.HeightProperty, new Avalonia.Data.Binding(nameof(OrderCardViewModel.SpacerHeight)));
                return spacer;
            }
            if (existing is { Tag: SpacerTag }) existing = null;
            var built = _inner is IRecyclingDataTemplate recycling ? recycling.Build(data, existing) : _inner.Build(data);
            if (built is Border card && card.Classes.Contains("card"))
                AttachSelectionRing(card);
            // LEVER B: a retired card collapses out of layout this frame; its teardown comes later.
            if (RenderBudget.DeferTeardown && built is not null && existing is null)
                built.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding("!" + nameof(OrderCardViewModel.IsRetired)));
            return built;
        }

        // The selection ring is an OVERLAY inside the card, so selecting a card never changes its
        // layout. It used to thicken the card's own border to 4px, which narrowed the text column:
        // lines re-wrapped, and with LONG TICKETS: CARRY OVER, tapping a ticket could move where it
        // splits. The ring is the card Grid's last child, spanning every row, pulled out over the
        // card's border + padding by a negative margin (it measures 0, so no row grows), drawn on
        // top, and clipped by the card. Not an adorner: the adorner layer paints above EVERY
        // overlay, so the ring showed through Settings and the Trash.
        private const string RingTag = "selection-ring";

        private static void AttachSelectionRing(Border card)
        {
            if (card.Child is not Grid grid) return;
            if (grid.Children.OfType<Border>().Any(b => Equals(b.Tag, RingTag))) return;
            var ring = new Border
            {
                Tag = RingTag,
                BorderThickness = new Thickness(4),
                IsHitTestVisible = false,
                IsVisible = card.Classes.Contains("selected"),
            };
            Grid.SetRowSpan(ring, Math.Max(1, grid.RowDefinitions.Count));
            Grid.SetColumnSpan(ring, Math.Max(1, grid.ColumnDefinitions.Count));
            void Fit()
            {
                var b = card.BorderThickness; var p = card.Padding; var g = grid.Margin;
                ring.Margin = new Thickness(-(b.Left + p.Left + g.Left), -(b.Top + p.Top + g.Top),
                                            -(b.Right + p.Right + g.Right), -(b.Bottom + p.Bottom + g.Bottom));
            }
            Fit();
            card.PropertyChanged += (_, e) =>
            {
                if (e.Property == Border.BorderThicknessProperty || e.Property == Decorator.PaddingProperty) Fit();
            };
            ring.Bind(Border.BorderBrushProperty, card.GetResourceObservable("KdsSelected"));
            ring.Bind(Border.CornerRadiusProperty, card.GetObservable(Border.CornerRadiusProperty));
            // Two-tone (a11y 1.4.11): a 2px inner line in KdsSelectedInner, so the ring still shows
            // where the outer colour matches what it crosses (blue ring on a blue header band).
            var inner = new Border { BorderThickness = new Thickness(2), IsHitTestVisible = false };
            inner.Bind(Border.BorderBrushProperty, card.GetResourceObservable("KdsSelectedInner"));
            void Round()
            {
                var r = card.CornerRadius;
                inner.CornerRadius = new CornerRadius(Math.Max(0, r.TopLeft - 4), Math.Max(0, r.TopRight - 4),
                                                      Math.Max(0, r.BottomRight - 4), Math.Max(0, r.BottomLeft - 4));
            }
            Round();
            card.PropertyChanged += (_, e) => { if (e.Property == Border.CornerRadiusProperty) Round(); };
            ring.Child = inner;
            card.Classes.CollectionChanged += (_, _) => ring.IsVisible = card.Classes.Contains("selected");
            grid.Children.Add(ring);
        }
    }

    // TV remote: Settings has no pointer. While it is open the board and header behind it are
    // disabled so the D-pad (XYFocus, turned on in the constructor) cannot wander onto them, and
    // focus starts on the selected tab; OK presses the focused control.
    private void OnSettingsVisibilityForRemote(bool open)
    {
        // Focus is confined by MoveSettingsFocus / FocusFirstSetting (they only ever pick controls
        // inside SettingsPane) and the board branch of OnGlobalKeyDown is skipped while Settings is
        // open, so the board is NOT disabled here: toggling IsEnabled restyled every card on the
        // board (450-600 controls, 0.4-0.7 s and a 2 s stall per open/close on the Fire TV).
        if (open)
        {
            Dispatcher.UIThread.Post(FocusFirstSetting, DispatcherPriority.ContextIdle);
            if (DataContext is KdsViewModel { Settings: { } svm })
                svm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(SettingsViewModel.ConfirmingDiscard) or nameof(SettingsViewModel.ConfirmingReset)
                        && (svm.ConfirmingDiscard || svm.ConfirmingReset))
                        Dispatcher.UIThread.Post(OnSettingsConfirmStrip, DispatcherPriority.ContextIdle);
                };
        }
        else TopLevel.GetTopLevel(this)?.FocusManager?.ClearFocus();   // or the ring stays on a hidden button
    }

    /// <summary>
    /// Right / Left step through Settings' controls in reading order; Down / Up step to the next
    /// control that starts below / ends above the current one (so Down from a tab enters the page
    /// instead of picking the next tab, and Down from a stepper's + goes to the next row). Always
    /// clamped, never wrapped: Up from the first tab stays put rather than landing on the footer.
    /// </summary>
    private void MoveSettingsFocus(Key key)
    {
        var current = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as InputElement;
        var controls = SettingsFocusables();
        int i = current is null ? -1 : controls.IndexOf(current);
        if (i < 0) { FocusFirstSetting(); return; }
        Rect Box(InputElement c) => c is Visual v && v.TranslatePoint(default, SettingsPane) is { } p
            ? new Rect(p, v.Bounds.Size) : default;
        var cur = Box(controls[i]);
        int j = i;
        switch (key)
        {
            case Key.Right: j = Math.Min(i + 1, controls.Count - 1); break;
            case Key.Left:  j = Math.Max(i - 1, 0); break;
            case Key.Down:
                for (int k = i + 1; k < controls.Count; k++)
                    if (Box(controls[k]).Top >= cur.Bottom - 1) { j = k; break; }
                break;
            case Key.Up:
                for (int k = i - 1; k >= 0; k--)
                    if (Box(controls[k]).Bottom <= cur.Top + 1) { j = k; break; }
                break;
        }
        if (j != i) controls[j].Focus(NavigationMethod.Directional);
    }

    /// <summary>Settings' focusable controls in reading (visual tree) order.</summary>
    private List<InputElement> SettingsFocusables() => SettingsPane.GetVisualDescendants().OfType<InputElement>()
        .Where(c => c.Focusable && c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();

    /// <summary>A confirm strip (discard / reset) replaced the footer: put the ring on its KEEP button.</summary>
    private void OnSettingsConfirmStrip()
    {
        var keep = SettingsFocusables().OfType<Button>()
            .FirstOrDefault(b => b.Content is string t && t.StartsWith("KEEP", StringComparison.Ordinal));
        keep?.Focus(NavigationMethod.Directional);
    }

    private void FocusFirstSetting()
    {
        var controls = SettingsFocusables();
        var first = controls.OfType<Button>().FirstOrDefault(b => b.Classes.Contains("tab") && b.Classes.Contains("on"))
                    ?? controls.FirstOrDefault();
        first?.Focus(NavigationMethod.Directional);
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
