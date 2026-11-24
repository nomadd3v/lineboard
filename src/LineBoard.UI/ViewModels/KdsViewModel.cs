using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Licensing;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.UI.ViewModels;

public record AllDayItemViewModel(string Name, int Count);

public partial class KdsViewModel : ObservableObject
{
    private readonly IOrderService _orderService;
    private readonly ISettingsService _settingsService;
    private readonly IChimeService _chimeService;
    private readonly ILicenseService _licenseService;
    private readonly IPrinterListenerService _printerListener;
    /// <summary>Per-site parse rules: the built-in Ticket Format Tool edits them (null = tool hidden).</summary>
    private readonly IRulesService? _rulesService;
    private readonly DispatcherTimer _refreshTimer;

    private Guid? _selectedOrderId;
    private readonly Dictionary<Guid, int> _scrollOffsets = new();
    private int _selectedItemIndex = -1;

    public KdsViewModel(IOrderService orderService, ISettingsService settingsService,
        IPrinterListenerService printerListener, IChimeService chimeService,
        ILicenseService licenseService, IRulesService? rulesService = null)
    {
        _rulesService    = rulesService;
        _orderService    = orderService;
        _settingsService = settingsService;
        _chimeService    = chimeService;
        _licenseService  = licenseService;
        _printerListener = printerListener;

        printerListener.OnOrderArrived += () =>
        {
            if (_settingsService.Current.ArrivalSoundEnabled)
                Task.Run(_chimeService.PlayArrival);
        };

        // Crash recovery: bring back a recent board before the first render, so a restart mid-service
        // does not cost the kitchen every open ticket.
        try
        {
            int restored = _orderService.RestoreSnapshot();
            if (restored > 0) DiagnosticsLog.Info("board", $"board restored with {restored} order(s)");
        }
        catch (Exception ex) { DiagnosticsLog.Info("board", $"restore skipped: {ex.Message}"); }

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refreshTimer.Tick += (_, _) => OnTick();
        _refreshTimer.Start();

        UpdateLicense();   // fail-open: unlicensed just shows a watermark, never blocks
        RefreshOrders();
    }

    // ── Printer listener health ──────────────────────────────────────────────
    // Polled on the existing per-second tick rather than via an event, so there is no
    // cross-thread marshalling and no second timer on a GPU-less kiosk.
    [ObservableProperty] private bool _listenerFaultVisible;
    [ObservableProperty] private string _listenerFaultMessage = "";

    private void UpdateListenerHealth()
    {
        var down = _printerListener.IsStartRequested && !_printerListener.IsListening;
        var text = down
            ? $"PRINTER LISTENER DOWN - no tickets are arriving{(string.IsNullOrEmpty(_printerListener.LastError) ? "" : $" ({_printerListener.LastError})")}"
            : "";
        if (ListenerFaultVisible != down)  ListenerFaultVisible = down;
        if (ListenerFaultMessage != text)  ListenerFaultMessage = text;
    }

    // License state driving the UI:
    //  • LicenseWarningVisible + LicenseWatermark → header watermark banner (grace / unlicensed).
    //  • LicenseBlocked + LicenseBlockMessage     → full-screen lock overlay (expired past grace).
    [ObservableProperty] private string _licenseWatermark = "";
    [ObservableProperty] private bool _licenseWarningVisible;
    [ObservableProperty] private bool _licenseBlocked;
    [ObservableProperty] private string _licenseBlockMessage = "";
    private int _licenseTick;

    private void UpdateLicense()
    {
        var info = _licenseService.Refresh();
        LicenseWatermark = info.Watermark;
        LicenseWarningVisible = info.Watermark.Length > 0 && !info.Blocked;
        LicenseBlocked = info.Blocked;
        LicenseBlockMessage = info.Blocked
            ? $"DISPLAY LOCKED\n\nLicense expired {info.Expires:yyyy-MM-dd}\nContact support to reactivate"
            : "";
    }

    /// <summary>The scrolling queue (New orders).</summary>
    public ObservableCollection<OrderCardViewModel> Orders { get; } = [];
    /// <summary>The frozen pane (In-Progress orders) — pinned, does not scroll.</summary>
    public ObservableCollection<OrderCardViewModel> PinnedOrders { get; } = [];
    /// <summary>Deleted/cancelled orders shown in the Trash panel (restorable).</summary>
    public ObservableCollection<OrderCardViewModel> DeletedOrders { get; } = [];
    // Distinct tickets, not cards: a carried-over ticket renders as several part cards and a
    // spacer is no ticket at all.
    public int OpenOrderCount => CardReconciler.TicketCount(Orders) + CardReconciler.TicketCount(PinnedOrders) + HiddenOrderCount;

    // ── Empty board (chrome polish 2026-10-17) ───────────────────────────────
    // Nothing on either pane and nothing queued off-board: the board shows its resting state
    // (wall clock + "NO OPEN ORDERS") instead of a bare screen. Re-evaluated on every rebuild.
    public bool IsBoardEmpty => Orders.Count == 0 && PinnedOrders.Count == 0 && HiddenOrderCount == 0;
    /// <summary>Local wall clock for the empty-board state, refreshed on the per-second tick.</summary>
    public string WallClockDisplay => DateTime.Now.ToString("h:mm");
    public string WallDateDisplay  => DateTime.Now.ToString("dddd, MMMM d");
    public ObservableCollection<AllDayItemViewModel> AllDayItems { get; } = [];
    public IReadOnlyList<AllDayItemViewModel> AllDaySummaryItems => AllDayItems.Take(3).ToList();

    [ObservableProperty]
    private int _activeOrderCount;

    [ObservableProperty]
    private bool _showTrash;

    partial void OnShowTrashChanged(bool value) => RefreshOrders();

    [RelayCommand]
    private void ToggleTrash() => ShowTrash = !ShowTrash;

    [RelayCommand]
    private void CloseTrash() => ShowTrash = false;

    [RelayCommand]
    private void RestoreOrder(Guid orderId)
    {
        _orderService.RestoreDeleted(orderId);
        RefreshOrders();
    }

    [RelayCommand]
    private void ClearTrash()
    {
        _orderService.ClearDeleted();
        RefreshOrders();
    }

    /// <summary>Toolbar/touch entry point for deleting the currently selected order.</summary>
    [RelayCommand]
    private void DeleteSelectedOrder() => DeleteSelected();

    // ── Settings modal ───────────────────────────────────────────────────────
    [ObservableProperty]
    private bool _isSettingsOpen;

    [ObservableProperty]
    private SettingsViewModel? _settings;

    /// <summary>Raised after settings are saved so the view can rebuild key maps / restart listeners.</summary>
    public event Action? SettingsApplied;
    public event Action<string>? ThemePreviewRequested;
    private string? _themeBeforeSettings;

    /// <summary>
    /// False on a browser board: its settings are the Windows KDS's, mirrored read-only, so the
    /// SETTINGS buttons render disabled instead of opening a screen whose SAVE would go nowhere.
    /// </summary>
    public bool CanOpenSettings => !_settingsService.IsReadOnly;

    // ── ALLOW MINIMIZE (KdsSettings.AllowMinimize) ──────────────────────────
    /// <summary>
    /// The board's MINIMIZE button: only when the setting is on AND this is the desktop head.
    /// The OS gate matters on the browser board, which mirrors the Windows box's settings - a
    /// browser tab has no window for the KDS to minimize.
    /// </summary>
    public bool ShowMinimizeButton =>
        _settingsService.Current.AllowMinimize && SettingsViewModel.WindowControlsSupported;

    /// <summary>Raised by the MINIMIZE button; MainWindow owns the window and does the minimizing.</summary>
    public event Action? MinimizeRequested;
    /// <summary>After every RebuildFrom (perf: the view times the layout pass that follows).</summary>
    public event Action? BoardRebuilt;

    [RelayCommand]
    private void MinimizeWindow()
    {
        if (ShowMinimizeButton) MinimizeRequested?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanOpenSettings))]
    private void OpenSettings()
    {
        _themeBeforeSettings = ThemePreset;
        Settings = new SettingsViewModel(_settingsService, _rulesService, _licenseService);
        Settings.ThemePreviewRequested += preset => ThemePreviewRequested?.Invoke(preset);
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void SaveSettings()
    {
        if (Settings is null) return;
        if (!Settings.Validate()) { OnPropertyChanged(nameof(Settings)); return; }
        Settings.Save();
        NotifySettingsChanged();
        IsSettingsOpen = false;
        SettingsApplied?.Invoke();
        _themeBeforeSettings = null;
    }

    [RelayCommand]
    private void CancelSettings()
    {
        if (_themeBeforeSettings is not null)
            ThemePreviewRequested?.Invoke(_themeBeforeSettings);
        Settings = null;
        IsSettingsOpen = false;
        _themeBeforeSettings = null;
    }

    /// <summary>
    /// The panel's X and the Esc key. With no unsaved changes this closes like CANCEL; with
    /// unsaved changes it only raises the "discard?" strip. Never loses an edit silently.
    /// </summary>
    [RelayCommand]
    private void RequestCloseSettings()
    {
        if (Settings is null || !IsSettingsOpen) return;
        if (Settings.ConfirmingDiscard) return;           // already asking
        if (!Settings.HasUnsavedChanges) { CancelSettings(); return; }
        Settings.ConfirmingReset = false;
        Settings.ConfirmingDiscard = true;
    }

    /// <summary>Esc while Settings is open: answers an open question first, else asks to close.</summary>
    public void HandleSettingsEscape()
    {
        if (Settings is null || !IsSettingsOpen) return;
        if (Settings.PinPadOpen)        { Settings.ClosePinPad(); return; }              // the keypad first
        if (Settings.IsTicketToolOpen)  { Settings.CloseTicketTool(); return; }          // then the ticket tool
        if (Settings.ConfirmingDiscard) { Settings.ConfirmingDiscard = false; return; }  // Esc = keep editing
        if (Settings.ConfirmingReset)   { Settings.ConfirmingReset = false;   return; }
        RequestCloseSettings();
    }

    [RelayCommand]
    private void ResetSettings() => Settings?.ResetDefaults();

    // -1 = hidden, 0 = counter1, 1 = counter2
    [ObservableProperty]
    private int _activeCounterIndex = -1;

    partial void OnActiveCounterIndexChanged(int value)
    {
        OnPropertyChanged(nameof(ShowCounter));
        if (value >= 0) RefreshAllDay();
    }

    public bool ShowCounter => ActiveCounterIndex >= 0;

    // ── Display settings (live-updated after settings save) ──────────────────

    public int ColumnCount            => _settingsService.Current.ColumnCount;
    public int ItemFontSize           => _settingsService.Current.ItemFontSize;
    // Board zoom. Anything outside the supported range falls back to 1.0 rather than clamping:
    // a partial write (or any writer that serialises an uninitialised 0) would clamp to 0.5 and
    // render a live kitchen board at half size, which is a far worse failure than ignoring a
    // deliberate out-of-range value.
    public double UiScale             =>
        _settingsService.Current.UiScale is >= 0.5 and <= 2.0 ? _settingsService.Current.UiScale : 1.0;
    public int ModifierFontSize       => Math.Max(12, _settingsService.Current.ItemFontSize - 3);
    // Clean Square's desktop card and Fleet were drawn at fixed sizes, so TEXT SIZE widened their
    // columns without enlarging a single word (a11y audit 2026-10-18). They now follow it, offset so
    // the default TEXT SIZE (22) still renders exactly the tuned 20 / 18 / 15. Floored at those sizes:
    // a box saved below 22 (turned down for more tickets) must never get smaller text than it had.
    public int CleanItemFontSize      => Math.Max(20, _settingsService.Current.ItemFontSize - 2);
    public int FleetItemFontSize      => Math.Max(18, _settingsService.Current.ItemFontSize - 4);
    public int FleetModifierFontSize  => Math.Max(15, _settingsService.Current.ItemFontSize - 7);
    // Card headers (order number, timer, table, server) follow TEXT SIZE above the default 22, as one
    // unit (a LayoutTransformControl), so a header can never shrink below its tuned size. Null = 1:1.
    public double HeaderScale         => Math.Max(1.0, _settingsService.Current.ItemFontSize / 22.0);
    public ITransform? HeaderTransform => HeaderScale > 1.0 ? new ScaleTransform(HeaderScale, HeaderScale) : null;
    // Item / modifier colour is the SKIN's choice by DEFAULT, not a lock. Selecting a theme
    // seeds these two settings with that skin's approved pair (SettingsViewModel.ApplyTheme),
    // so an untouched board still looks exactly like its mockup: amber prints cream on black,
    // green phosphor dims the modifier a stop, dark cards use yellow modifiers on white items,
    // hybrid expo uses purple modifiers on black. What changed (2026-09-23): the skin no longer
    // OVERRIDES the setting afterwards. Every skin used to hard-code the pair and only Classic
    // Contrast read it back, so the colour pickers were dead controls on seven of eight themes.
    // Read the setting always - the per-theme defaults live in ApplyTheme where they belong.
    public IBrush ItemColorBrush         => ParseBrush(_settingsService.Current.ItemColor, ThemeDefaultItem);
    public IBrush ModifierColorBrush     => ParseBrush(SettingsViewModel.UpgradeModifierDefault(ThemePreset, _settingsService.Current.ModifierColor), ThemeDefaultModifier);

    // Fallbacks only - used when the stored value is missing or unparseable (e.g. a settings.json
    // written before the theme existed). Keep in step with SettingsViewModel.ApplyTheme.
    private string ThemeDefaultItem      => ThemePreset switch
    {
        "DenseTerminal"    => "#E8DDC7",
        "GreenTerminal"    => "#78E89F",
        "DarkKitchen"      => "#F7FAFC",
        "ModernMonochrome" => "#F4F6F8",
        "ClassicContrast"  => "#101010",
        "TouchWorkflow"    => "#111111",
        "Charcoal"       => "#101010",
        "Fleet"            => "#16181C",
        "HighContrast"     => "#000000",
        _                  => "#101820",
    };
    private string ThemeDefaultModifier  => ThemePreset switch
    {
        "DenseTerminal"    => "#E8DDC7",
        "GreenTerminal"    => "#4FB477",
        "DarkKitchen"      => "#FFD21F",
        "ModernMonochrome" => "#B8BEC5",
        "ClassicContrast"  => "#C2182B",
        "Charcoal"       => "#A30000",
        "CleanSquare"      => "#4B2A8C",
        "Fleet"            => "#2B4C9B",
        "HighContrast"     => "#8B0000",
        _                  => "#6038A0",
    };
    // A done modifier on Clean Square / Charcoal (polish pass 2026-10-15): slate on the white card,
    // 5.8:1. Same value as each theme's KdsDoneLine key; the converter needs a brush, not a resource.
    public IBrush DoneLineBrush { get; } = new SolidColorBrush(Color.Parse("#5F6670"));
    // The white-card skins get a dark teal: the cyan default is 1.7:1 on white (a11y audit 2026-10-18).
    public IBrush SectionHeaderBrush     => IsTerminalTheme ? TerminalSectionHeaderBrush : IsGreenTerminalTheme ? GreenTerminalSectionHeaderBrush : IsClassicTheme ? ClassicSectionHeaderBrush
                                          : ThemePreset is "Fleet" or "CleanSquare" or "HighContrast" or "Charcoal" ? LightCardSectionHeaderBrush : DefaultSectionHeaderBrush;
    public IBrush DoneTextBrush          => IsTerminalTheme || IsGreenTerminalTheme ? TerminalDoneTextBrush : DefaultDoneTextBrush;
    public IBrush CardNormalBrush        => ParseBrush(_settingsService.Current.CardNormalColor,      "#FFFFFF");
    public IBrush ScreenBackgroundBrush  => ParseBrush(_settingsService.Current.ScreenBackgroundColor,"#000000");
    public string ThemePreset            => _settingsService.Current.ThemePreset;
    public bool UsesCustomCard           => UsesCustomPalette && SettingsViewModel.IsCustomSurface(_settingsService.Current.CardNormalColor,
                                                SettingsViewModel.DefaultPalette(ThemePreset).Card, new KdsSettings().CardNormalColor);
    public bool UsesCustomScreen         => UsesCustomPalette && SettingsViewModel.IsCustomSurface(_settingsService.Current.ScreenBackgroundColor,
                                                SettingsViewModel.DefaultPalette(ThemePreset).Screen, new KdsSettings().ScreenBackgroundColor);
    public bool UsesCustomPalette        => SettingsViewModel.IsCustomPalette(ThemePreset, _settingsService.Current.ItemColor,
                                                _settingsService.Current.ModifierColor, _settingsService.Current.CardNormalColor,
                                                _settingsService.Current.ScreenBackgroundColor);
    public string StationRoleName        => StationRoleLabels.Name(_settingsService.Current.StationRole);
    public string StationRoleDisplay     => StationRoleLabels.Header(_settingsService.Current.StationRole);
    public string ServiceSummaryDisplay  => StationRoleLabels.ServiceSummary(_settingsService.Current.StationRole, OpenOrderCount);
    public bool IsHybridTheme            => ThemePreset == "HybridExpo";
    public bool IsClassicTheme           => ThemePreset == "ClassicContrast";

    /// <summary>
    /// Column-fill packing: the board pages sideways instead of scrolling down. Charcoal is
    /// built around it and always uses it; every other skin follows the BoardFlow setting.
    /// </summary>
    public bool IsColumnFlow             => !IsCompactNarrow
                                          && (IsCharcoalTheme
                                              || !string.Equals(_settingsService.Current.BoardFlow, "Rows",
                                                                StringComparison.OrdinalIgnoreCase));
    /// <summary>
    /// LONG TICKETS: CARRY OVER (the default) - a ticket taller than the board continues on the
    /// next card instead of scrolling inside its own. SCROLL keeps the 2026-09-23 behaviour.
    /// </summary>
    // Phone portrait scrolls one column down, so a ticket never needs to continue on another card.
    public bool IsCarryOver              => !IsCompactNarrow && KdsSettings.IsCarryOverMode(_settingsService.Current.LongTicketMode);
    /// <summary>No scroll bar inside a card in carry mode (nothing in it can overflow); Auto in scroll mode.</summary>
    public Avalonia.Controls.Primitives.ScrollBarVisibility CardScrollBarVisibility => IsCarryOver
        ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
    public bool IsDarkTheme              => ThemePreset == "DarkKitchen";
    public bool IsTerminalTheme          => ThemePreset == "DenseTerminal";
    public bool IsGreenTerminalTheme     => ThemePreset == "GreenTerminal";
    public bool IsMonochromeTheme        => ThemePreset == "ModernMonochrome";
    public bool IsNotMonochromeTheme     => !IsMonochromeTheme;
    public bool IsWorkflowTheme          => ThemePreset == "TouchWorkflow";
    public bool IsLiveOpsTheme           => ThemePreset == "LiveOps";
    // High Contrast rides Clean Square's templates and rails; only its palette differs.
    public bool IsCleanSquareTheme       => ThemePreset is "CleanSquare" or "HighContrast";
    public bool IsCharcoalTheme        => ThemePreset == "Charcoal";
    /// <summary>Fleet (2026-10-17): the corporate skin; its own card template, top rail and bottom rail.</summary>
    public bool IsFleetTheme             => ThemePreset == "Fleet";
    /// <summary>
    /// How the queue packs tickets. Horizontal (rows) everywhere except Charcoal, which fills
    /// COLUMNS top-to-bottom in the reference design: a row-wrapping board reserves the height of the tallest
    /// ticket in each row, so one long ticket leaves dead board beside every short one.
    /// </summary>
    public Avalonia.Layout.Orientation QueueOrientation =>
        IsCharcoalTheme ? Avalonia.Layout.Orientation.Vertical : Avalonia.Layout.Orientation.Horizontal;
    // LiveOps, Clean Square and Charcoal all ride DarkKitchen's rail layout + control
    // styling — their boards/rails are dark even though their cards are white. Charcoal
    // joins deliberately: it is where the top rail and the ALL DAY footer rail come from,
    // and the reference chrome is the same charcoal.
    public bool IsDarkFamily             => IsDarkTheme || IsLiveOpsTheme || IsCleanSquareTheme || IsCharcoalTheme;
    public bool IsHybridFamily           => IsHybridTheme || IsWorkflowTheme;
    public bool IsGreenFamily            => IsGreenTerminalTheme;
    public bool IsTerminalFamily         => IsTerminalTheme || IsGreenTerminalTheme || IsMonochromeTheme;
    public bool IsCardTheme              => !IsTerminalFamily;
    /// <summary>
    /// The right-hand QUEUE rail. Only the hybrid-family skins compose one, and a site can turn
    /// it off to give the whole width to tickets - it is informational, not operational.
    /// </summary>
    // BOTTOM BUTTONS already carries HOLD / RECALL, so the hybrid side rail folds away with the top rail.
    public bool QueueRailVisible         => IsHybridFamily && _settingsService.Current.ShowQueueRail && !BottomRailButtons && !IsCompact;

    // ── Per-deployment feature switches (the view binds these to hide UI) ─────
    public bool TrashFeature      => _settingsService.Current.EnableTrash;
    /// <summary>BOTTOM BUTTONS (KdsSettings.BottomRailButtons): top rail hidden, one big-tile bottom rail on every skin.</summary>
    public bool BottomRailButtons => _settingsService.Current.BottomRailButtons;
    public bool SkinRailsVisible  => !BottomRailButtons && !IsCompact;
    /// <summary>The shared big-tile bottom rail: BOTTOM BUTTONS, or forced on a phone-sized board.</summary>
    public bool BigRailVisible    => BottomRailButtons || IsCompact;
    /// <summary>The desktop/TV BOTTOM BUTTONS rail; a phone gets the compact rail instead.</summary>
    public bool WideBigRailVisible => BottomRailButtons && !IsCompact;

    // ── PHONE (the owner, 2026-10-17: "make s functional mobile portrait and landscape to for small devices
    // like mobile phones"). Driven by the live window size, never by platform or a setting, and
    // re-evaluated on every resize because rotation does not restart the activity. Thresholds are in
    // logical px: a Pixel 10 Pro is 411x918 / 918x411; the Fire TV (960x540), tablet portrait (800 wide)
    // and kiosk (768 tall) all stay out of it.
    public const double CompactNarrowBelow = 600;
    public const double CompactShortBelow  = 480;
    /// <summary>Portrait phone: one scrolling column, in-progress tickets first, no split tickets.</summary>
    public bool IsCompactNarrow { get; private set; }
    /// <summary>Landscape phone: no top rail, one slim bottom rail.</summary>
    public bool IsCompactShort  { get; private set; }
    public bool IsCompact => IsCompactNarrow || IsCompactShort;

    /// <summary>Called by the view with its unzoomed size on every resize. Returns true when the mode changed.</summary>
    public bool SetViewport(double width, double height)
    {
        if (width <= 0 || height <= 0) return false;
        bool narrow = width < CompactNarrowBelow, shortH = height < CompactShortBelow;
        if (narrow == IsCompactNarrow && shortH == IsCompactShort) return false;
        IsCompactNarrow = narrow;
        IsCompactShort = shortH;
        DiagnosticsLog.Info("layout", $"viewport {width:0}x{height:0} compact narrow={narrow} short={shortH}");
        foreach (var n in new[] { nameof(IsCompactNarrow), nameof(IsCompactShort), nameof(IsCompact),
                     nameof(SkinRailsVisible), nameof(BigRailVisible), nameof(WideBigRailVisible), nameof(QueueRailVisible),
                     nameof(IsColumnFlow), nameof(IsCarryOver), nameof(CardScrollBarVisibility) })
            OnPropertyChanged(n);
        _carryMeasures.Clear();
        _carryEpoch = "";
        RefreshOrders();
        return true;
    }
    public bool CounterFeature    => _settingsService.Current.EnableCounter;
    // ALL DAY bottom rails stay hidden until the counter modes are actually wired into settings.
    public bool ClassicAllDayVisible => IsClassicTheme && CounterFeature;
    public bool DarkAllDayVisible    => IsDarkFamily && CounterFeature;
    public bool InProgressFeature => _settingsService.Current.EnableInProgress;

    public void NotifySettingsChanged()
    {
        OnPropertyChanged(nameof(ColumnCount));
        OnPropertyChanged(nameof(ItemFontSize));
        OnPropertyChanged(nameof(UiScale));
        OnPropertyChanged(nameof(ModifierFontSize));
        OnPropertyChanged(nameof(CleanItemFontSize));
        OnPropertyChanged(nameof(FleetItemFontSize));
        OnPropertyChanged(nameof(FleetModifierFontSize));
        OnPropertyChanged(nameof(HeaderScale));
        OnPropertyChanged(nameof(HeaderTransform));
        OnPropertyChanged(nameof(ItemColorBrush));
        OnPropertyChanged(nameof(ModifierColorBrush));
        OnPropertyChanged(nameof(SectionHeaderBrush));
        OnPropertyChanged(nameof(DoneTextBrush));
        OnPropertyChanged(nameof(CardNormalBrush));
        OnPropertyChanged(nameof(ScreenBackgroundBrush));
        OnPropertyChanged(nameof(ThemePreset));
        OnPropertyChanged(nameof(ShowMinimizeButton));
        OnPropertyChanged(nameof(BottomRailButtons));
        OnPropertyChanged(nameof(SkinRailsVisible));
        OnPropertyChanged(nameof(BigRailVisible));
        OnPropertyChanged(nameof(WideBigRailVisible));
        OnPropertyChanged(nameof(StationRoleDisplay));
        OnPropertyChanged(nameof(StationRoleName));
        OnPropertyChanged(nameof(ServiceSummaryDisplay));
        OnPropertyChanged(nameof(IsHybridTheme));
        OnPropertyChanged(nameof(IsClassicTheme));
        OnPropertyChanged(nameof(IsColumnFlow));
        OnPropertyChanged(nameof(IsCarryOver));
        OnPropertyChanged(nameof(CardScrollBarVisibility));
        _carryMeasures.Clear();
        _carryEpoch = "";
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsTerminalTheme));
        OnPropertyChanged(nameof(IsGreenTerminalTheme));
        OnPropertyChanged(nameof(IsMonochromeTheme));
        OnPropertyChanged(nameof(IsNotMonochromeTheme));
        OnPropertyChanged(nameof(IsWorkflowTheme));
        OnPropertyChanged(nameof(IsLiveOpsTheme));
        OnPropertyChanged(nameof(IsCleanSquareTheme));
        OnPropertyChanged(nameof(IsCharcoalTheme));
        OnPropertyChanged(nameof(IsFleetTheme));
        OnPropertyChanged(nameof(QueueOrientation));
        OnPropertyChanged(nameof(IsDarkFamily));
        OnPropertyChanged(nameof(IsHybridFamily));
        OnPropertyChanged(nameof(IsGreenFamily));
        OnPropertyChanged(nameof(IsTerminalFamily));
        OnPropertyChanged(nameof(QueueRailVisible));
        OnPropertyChanged(nameof(IsCardTheme));
        OnPropertyChanged(nameof(TrashFeature));
        OnPropertyChanged(nameof(CounterFeature));
        OnPropertyChanged(nameof(ClassicAllDayVisible));
        OnPropertyChanged(nameof(DarkAllDayVisible));
        OnPropertyChanged(nameof(InProgressFeature));
        RefreshOrders();
    }

    private static readonly IBrush TerminalItemBrush          = new SolidColorBrush(Color.Parse("#E8DDC7"));
    private static readonly IBrush TerminalModifierBrush      = new SolidColorBrush(Color.Parse("#E8DDC7"));
    private static readonly IBrush TerminalSectionHeaderBrush = new SolidColorBrush(Color.Parse("#F4A51C"));
    private static readonly IBrush GreenTerminalItemBrush          = new SolidColorBrush(Color.Parse("#78E89F"));
    private static readonly IBrush GreenTerminalModifierBrush      = new SolidColorBrush(Color.Parse("#4FB477"));
    private static readonly IBrush GreenTerminalSectionHeaderBrush = new SolidColorBrush(Color.Parse("#B8F5CE"));
    private static readonly IBrush DarkItemBrush              = new SolidColorBrush(Color.Parse("#F5F7FA"));
    private static readonly IBrush DarkModifierBrush          = new SolidColorBrush(Color.Parse("#F2C310"));
    private static readonly IBrush HybridItemBrush            = new SolidColorBrush(Color.Parse("#111111"));
    private static readonly IBrush HybridModifierBrush        = new SolidColorBrush(Color.Parse("#5B21B6"));
    private static readonly IBrush MonochromeItemBrush        = new SolidColorBrush(Color.Parse("#F4F6F8"));
    private static readonly IBrush MonochromeModifierBrush    = new SolidColorBrush(Color.Parse("#B8BEC5"));
    private static readonly IBrush ClassicSectionHeaderBrush  = new SolidColorBrush(Color.Parse("#1B6D8F"));
    private static readonly IBrush DefaultSectionHeaderBrush  = new SolidColorBrush(Color.Parse("#54D6F0"));
    private static readonly IBrush LightCardSectionHeaderBrush = new SolidColorBrush(Color.Parse("#0D8199"));
    private static readonly IBrush TerminalDoneTextBrush      = new SolidColorBrush(Color.Parse("#E8FFF0"));
    private static readonly IBrush DefaultDoneTextBrush       = new SolidColorBrush(Color.Parse("#FFFFFF"));

    private static IBrush ParseBrush(string hex, string fallback)
    {
        try   { return new SolidColorBrush(Color.Parse(hex)); }
        catch { return new SolidColorBrush(Color.Parse(fallback)); }
    }

    // ── Bump bar entry point ─────────────────────────────────────────────────

    public void HandleAction(KdsAction action)
    {
        if (LicenseBlocked) return;   // display is locked (license expired past its grace window)

        // PERF INSTRUMENTATION (measurement build): time the WHOLE keypress. If a press is slow
        // AND a RebuildFrom line was logged for it, the rebuild is the cost; if it's slow with NO
        // rebuild line, the cost is in the in-place UpdateState/AllItems path. This discriminates
        // the wedge without guessing. Logged only when a press exceeds 50ms (real interactions are <5ms).
        var _perfSw = System.Diagnostics.Stopwatch.StartNew();
        switch (action)
        {
            case KdsAction.PrevCard:      SelectPrev();             break;
            case KdsAction.NextCard:      SelectNext();             break;
            case KdsAction.ScrollUp:      ScrollSelected(-1);       break;
            case KdsAction.ScrollDown:    ScrollSelected(1);        break;
            case KdsAction.Bump:          BumpSelected();           break;
            case KdsAction.Recall:        RecallOrder();            break;
            case KdsAction.InProgress:    if (_settingsService.Current.EnableInProgress) MarkSelectedInProgress(); break;
            case KdsAction.Delete:        DeleteSelected();         break;
            case KdsAction.ToggleTrash:   if (_settingsService.Current.EnableTrash) ShowTrash = !ShowTrash; break;
            case KdsAction.ToggleCounter: if (_settingsService.Current.EnableCounter) CycleCounter(); break;
            case KdsAction.BumpItem:      BumpFocusedItem();        break;
        }
        _perfSw.Stop();
        if (_perfSw.ElapsedMilliseconds > 50)
            DiagnosticsLog.Info("perf", $"action {action} {_perfSw.ElapsedMilliseconds}ms rendered={Orders.Count + PinnedOrders.Count}");
    }

    // ── Rail commands (operate on the CURRENT board selection) ───────────────
    // The rebuilt shells are touch-first: every skin's rail has to be able to drive the
    // board without a bump bar or keyboard, so these mirror the bump-bar actions exactly
    // (same HandleAction path, same licence gate, same perf instrumentation).

    [RelayCommand] private void BumpBoardSelection() => HandleAction(KdsAction.Bump);
    [RelayCommand] private void HoldBoardSelection() => HandleAction(KdsAction.InProgress);
    [RelayCommand] private void SelectPrevCard()     => HandleAction(KdsAction.PrevCard);
    [RelayCommand] private void SelectNextCard()     => HandleAction(KdsAction.NextCard);

    // ── Touch / mouse commands (operate on explicit order ID) ────────────────

    [RelayCommand]
    private void SelectOrder(Guid orderId)
    {
        _selectedOrderId  = orderId;
        _selectedItemIndex = -1;
        RefreshOrders();
    }

    [RelayCommand]
    private void BumpOrder(Guid orderId)
    {
        _orderService.BumpOrder(orderId);
        _scrollOffsets.Remove(orderId);
        if (_selectedOrderId == orderId)
        {
            _selectedOrderId   = null;
            _selectedItemIndex = -1;
        }
        RefreshOrders();
    }

    [RelayCommand]
    private void RecallOrder()
    {
        _orderService.RecallLastBumped();
        RefreshOrders();
    }

    [RelayCommand]
    private void MarkInProgress(Guid orderId)
    {
        _orderService.UpdateStatus(orderId, OrderStatus.InProgress);
        RefreshOrders();
    }

    [RelayCommand]
    private void TouchItem(ItemLineViewModel? line)
    {
        if (line is null) return;
        _orderService.AdvanceItemCompletion(line.OrderId, line.Index, IsExpoStation);
        RefreshTicket(line.OrderId);
    }

    [RelayCommand]
    private void TouchModifier(ModifierLineViewModel? line)
    {
        if (line is null) return;
        _orderService.AdvanceModifierCompletion(
            line.OrderId, line.ItemIndex, line.ModifierIndex, IsExpoStation);
        RefreshTicket(line.OrderId);
    }

    private bool IsExpoStation => StationRoleLabels.IsExpo(_settingsService.Current.StationRole);

    /// <summary>
    /// Re-read one ticket's state into EVERY card it renders as. A carried-over ticket's BUMP is
    /// on its last part, so a tick on part 1 must reach the last part's CanBumpOrder too.
    /// </summary>
    private void RefreshTicket(Guid orderId)
    {
        bool selected = _selectedOrderId == orderId;
        foreach (var card in FindCards(orderId))
            card.UpdateState(selected, _scrollOffsets.GetValueOrDefault(orderId), selected ? _selectedItemIndex : -1);
    }

    [RelayCommand]
    private void ScrollCardUp(Guid orderId) => ScrollCardById(orderId, -1);

    [RelayCommand]
    private void ScrollCardDown(Guid orderId) => ScrollCardById(orderId, 1);

    private void ScrollCardById(Guid id, int delta)
    {
        var order = _orderService.GetOrder(id);
        if (order is null) return;
        var current   = _scrollOffsets.TryGetValue(id, out var offset) ? offset : 0;
        // Page by a window that keeps a full card of items on screen; the last page shows the
        // final window-full (last item at the bottom), not a single item with blank space below.
        var maxOffset = Math.Max(0, order.Items.Count - OrderCardViewModel.MaxVisibleItems);
        _scrollOffsets[id] = Math.Clamp(current + delta, 0, maxOffset);
        RefreshOrders();
    }

    // ── Selection ────────────────────────────────────────────────────────────

    /// <summary>
    /// The on-screen left-to-right order of cards. With the sticky split ON this is
    /// In-Progress-first (frozen pane) then the queue; with it OFF it's pure arrival
    /// order so marking a card only highlights it in place (it does not jump to front).
    /// Navigation and display both use this so the arrows always match what's shown.
    /// </summary>
    // Sticky split is only active when BOTH the feature is enabled for this deployment
    // AND the user toggle is on.
    private bool SplitOn => _settingsService.Current.EnableStickySplit
                         && _settingsService.Current.FrozenPaneEnabled;

    private List<KdsOrder> DisplayOrder() => DisplayOrder(_orderService.GetActiveOrders());

    private List<KdsOrder> DisplayOrder(IReadOnlyList<KdsOrder> active)  // active: In-Progress-first, Rush, then arrival
    {
        // Split OFF: one list ordered by Rush then arrival — deliberately IGNORING
        // In-Progress status so marking a card only highlights it in place (never reorders).
        return SplitOn
            ? active.ToList()
            : active.OrderBy(o => o.Priority == OrderPriority.Rush ? 0 : 1)
                    .ThenBy(o => o.CreatedAt)
                    .ToList();
    }

    private void SelectPrev() => MoveSelection(-1);
    private void SelectNext() => MoveSelection(+1);

    // Move the order selection by ±1. Navigation doesn't change the order SET (only which card is
    // highlighted), so we update the two affected cards IN PLACE instead of rebuilding the whole
    // board — the old full rebuild on every arrow press was a primary wedge and also churned all
    // ~20 nested item-ListBoxes each keystroke.
    private void MoveSelection(int delta)
    {
        var active = DisplayOrder();
        if (active.Count == 0) return;

        var oldId    = _selectedOrderId;
        var idx      = IndexOf(active, oldId);
        int newIndex = idx < 0
            ? (delta > 0 ? 0 : active.Count - 1)
            : ((idx + delta) % active.Count + active.Count) % active.Count;
        var newId = active[newIndex].Id;

        _selectedOrderId   = newId;
        _selectedItemIndex = -1;

        if (FindCard(newId) is null)
        {
            // Target isn't currently rendered (it's beyond the queue cap) — fall back to a rebuild
            // so it can surface, exactly as before. Rare: only when arrowing past the cap.
            RefreshOrders();
            return;
        }
        // Every part of a carried-over ticket highlights together.
        if (oldId is { } o && o != newId)
            foreach (var card in FindCards(o))
                card.UpdateState(isSelected: false, scrollOffset: _scrollOffsets.GetValueOrDefault(o), selectedItemIndex: -1);
        foreach (var card in FindCards(newId))
            card.UpdateState(isSelected: true, scrollOffset: _scrollOffsets.GetValueOrDefault(newId), selectedItemIndex: -1);
    }

    private void ScrollSelected(int delta)
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);
        if (order is null) return;

        int itemCount = order.Items.Count;
        if (itemCount == 0) return;

        _selectedItemIndex = Math.Clamp(_selectedItemIndex + delta, 0, itemCount - 1);

        // Minimal "scroll into view": only move the list when the focused item crosses the
        // top or bottom edge of the visible window. Arrowing within the window just moves the
        // highlight and the card stays put (no full-list scroll on every press).
        _scrollOffsets[id] = WindowOffset(id, _selectedItemIndex, itemCount);

        // Update ONLY the selected ticket's cards in place — never rebuild the whole board just to
        // move item focus (that pegged the kiosk at ~50 active on every Down press).
        RefreshTicket(id);
    }

    // Keep the focused item inside the [offset, offset+window-1] visible window, scrolling
    // by the minimum needed. Returns the offset that shows a full window with the focused
    // item at whichever edge it just crossed (top when scrolling up, bottom when down).
    private int WindowOffset(Guid id, int focusIndex, int itemCount)
    {
        int window = OrderCardViewModel.MaxVisibleItems;
        int offset = _scrollOffsets.TryGetValue(id, out var cur) ? cur : 0;
        if (focusIndex < offset)                       offset = focusIndex;
        else if (focusIndex > offset + window - 1)     offset = focusIndex - window + 1;
        return Math.Clamp(offset, 0, Math.Max(0, itemCount - window));
    }

    private void BumpSelected()
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);

        // The completion gate is a workflow setting, not a per-skin decoration: when a site turns
        // RequireAllItemsToBump on, the bump bar and the rail tile must respect it exactly like
        // the card's own BUMP button does. Otherwise the setting only governs one input method.
        if (_settingsService.Current.RequireAllItemsToBump && order is not null
            && !CanBumpNow(order))
        {
            DiagnosticsLog.Info("perf", $"Bump blocked on {order.OrderNumber}: items not all checked");
            return;
        }

        if (_settingsService.Current.EnableTwoTouchBump
            && _settingsService.Current.TwoTouchBump && order?.Status == OrderStatus.New)
        {
            _orderService.UpdateStatus(id, OrderStatus.InProgress);
        }
        else
        {
            _orderService.BumpOrder(id);
            _scrollOffsets.Remove(id);
            _selectedItemIndex = -1;
            _selectedOrderId   = null;
        }
        RefreshOrders();
    }

    /// <summary>The same rule the card's BUMP button uses, evaluated against the live order.</summary>
    private bool CanBumpNow(KdsOrder order)
    {
        if (order.Items.Count == 0) return true;
        bool expo = IsExpoStation;
        return order.Items.All(i =>
            (expo ? i.CompletionStage == 2 : i.CompletionStage >= 1)
            && Enumerable.Range(0, i.ModifierList.Length).All(m =>
                m < i.ModifierCompletionStages.Count
                && (expo ? i.ModifierCompletionStages[m] == 2 : i.ModifierCompletionStages[m] >= 1)));
    }

    private void BumpFocusedItem()
    {
        if (_selectedOrderId is not { } id) return;
        if (_settingsService.Current.ItemByItemBump) { BumpNextItem(id); return; }
        if (_selectedItemIndex < 0) return;

        int bumpedIdx = _selectedItemIndex;
        _orderService.BumpItem(id, bumpedIdx);

        var order = _orderService.GetOrder(id);
        // Did the bump actually take? Tells "render regression" (flipped=true but no strike) apart from
        // "the key never ran / was eaten by the wedge" (flipped=false).
        DiagnosticsLog.Info("perf", $"BumpItem idx={bumpedIdx} flipped={order?.Items.ElementAtOrDefault(bumpedIdx)?.IsBumped}");
        if (order != null)
        {
            // Auto-advance focus to the next un-bumped item so repeated presses bump a run
            // of items in a row. Wrap past the end back to the first remaining un-bumped item.
            int count = order.Items.Count;
            int next = -1;
            for (int step = 1; step <= count; step++)
            {
                int candidate = (_selectedItemIndex + step) % count;
                if (!order.Items[candidate].IsBumped) { next = candidate; break; }
            }
            if (next >= 0)
            {
                _selectedItemIndex = next;
                _scrollOffsets[id] = WindowOffset(id, next, count);
            }
            // Even when every line is done, the ticket remains until the operator explicitly
            // bumps it. This prevents a stray line tap from clearing a live ticket.
            RefreshTicket(id);
        }
    }

    private void MarkSelectedInProgress()
    {
        if (_selectedOrderId is not { } id) return;
        var order = _orderService.GetOrder(id);
        if (order is null) return;
        // Toggle: In Progress -> back to New on a second press.
        var next = order.Status == OrderStatus.InProgress ? OrderStatus.New : OrderStatus.InProgress;
        _orderService.UpdateStatus(id, next);
        RefreshOrders();
    }

    // ITEM-BY-ITEM BUMP: each press strikes the ticket's next open line, top-down, whatever
    // line has focus. OrderService completes the ticket when the last open line is struck (that
    // rule lives there so the browser board's relay gets it too); here we only follow along.
    private void BumpNextItem(Guid id)
    {
        var order = _orderService.GetOrder(id);
        if (order is null) return;

        int idx = OrderService.NextItemToBump(order);
        if (idx < 0)
        {
            // Every line was already struck (by touch, say): one more press finishes the
            // ticket through the normal bump path, gates and all.
            BumpSelected();
            return;
        }

        _orderService.BumpItem(id, idx);
        var after = _orderService.GetOrder(id);
        DiagnosticsLog.Info("perf", $"BumpItem (item-by-item) idx={idx} completed={after is null}");
        if (after is null)
        {
            // The last open line finished the ticket; it is on the recall stack now.
            _scrollOffsets.Remove(id);
            _selectedItemIndex = -1;
            _selectedOrderId   = null;
            RefreshOrders();
            return;
        }

        int next = OrderService.NextItemToBump(after);
        _selectedItemIndex = next >= 0 ? next : idx;
        _scrollOffsets[id] = WindowOffset(id, _selectedItemIndex, after.Items.Count);
        RefreshTicket(id);
    }

    private void DeleteSelected()
    {
        if (_selectedOrderId is not { } id) return;
        _orderService.DeleteOrder(id);
        _scrollOffsets.Remove(id);
        _selectedItemIndex = -1;
        _selectedOrderId   = null;
        RefreshOrders();
    }

    private void CycleCounter()
    {
        ActiveCounterIndex = ActiveCounterIndex switch
        {
            -1 => 0,
             0 => 1,
             _  => -1,
        };
        RefreshAllDay();
    }

    private string _lastSignature = "";

    // PERF INSTRUMENTATION (measurement build). Measures UI-thread starvation directly: a
    // DispatcherTimer can't fire while the thread is blocked, so an inter-tick gap far over the
    // nominal 1s means a keypress/rebuild is monopolising the thread — the exact "wedge" signature.
    private readonly System.Diagnostics.Stopwatch _tickClock = System.Diagnostics.Stopwatch.StartNew();
    private long _lastTickMs;
    private int _checkpointTick;

    /// <summary>Seconds since the refresh timer last fired. A wedged UI thread keeps every
    /// background service alive, so this is the only way to tell a live board from a frozen one.</summary>
    public double SecondsSinceLastTick => (_tickClock.ElapsedMilliseconds - _lastTickMs) / 1000.0;

    /// <summary>Licence state name for the health endpoint.</summary>
    public string LicenseStateName => _licenseService.Current.State.ToString();

    // Hard cap on rendered queue cards. A real board never needs this many visible, and capping it
    // keeps BOTH the layout cost and the per-tick RefreshElapsed bounded — so a flood of hundreds of
    // orders can't saturate the UI thread. Orders beyond the cap are still tracked (and bumped as the
    // front clears); the header shows a "+N more" count so nothing is hidden silently.
    private const int MaxQueueCards = 20;

    // The pinned/in-progress pane renders in a NON-virtualized panel, so every card in it is fully
    // realized. Left uncapped, a site that leans on "mark in-progress" could force a layout pass
    // over dozens of complete card trees in one tick - seconds of frozen board on kiosk hardware.
    private const int MaxPinnedCards = 12;

    [ObservableProperty] private int _hiddenOrderCount;
    public bool HasHiddenOrders => HiddenOrderCount > 0;
    partial void OnHiddenOrderCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasHiddenOrders));
        OnPropertyChanged(nameof(OpenOrderCount));
        OnPropertyChanged(nameof(ServiceSummaryDisplay));
    }

    // Cheap fingerprint of the active set (ids + statuses, in display order). If it hasn't
    // changed between ticks, nothing structural happened and we can skip the full rebuild.
    private static string Signature(IReadOnlyList<KdsOrder> active)
        => string.Join("|", active.Select(o => $"{o.Id:N}:{(int)o.Status}"));

    // Per-second timer entry: only rebuild the card collection when the order SET actually
    // changed (new ticket, bump, auto-bump); otherwise just refresh timers/colours in place.
    private void OnTick()
    {
        UpdateListenerHealth();

        // Starvation probe: how long since the previous tick actually fired? Nominal is 1000ms; a
        // large gap means the UI thread was blocked in between (the wedge). Logged, not acted on.
        long nowMs = _tickClock.ElapsedMilliseconds;
        if (_lastTickMs > 0)
        {
            long gap = nowMs - _lastTickMs;
            if (gap > 1500) DiagnosticsLog.Info("perf", $"UI starved: {gap}ms between ticks (nominal 1000)");
        }
        _lastTickMs = nowMs;

        // Re-verify the license ~once a minute (kiosks run for days; expiry must surface without a restart).
        if (++_licenseTick >= 60) { _licenseTick = 0; UpdateLicense(); }

        // Checkpoint off the UI thread - disk I/O must never be in the tick path (see DiagnosticsLog).
        if (++_checkpointTick >= 5)
        {
            _checkpointTick = 0;
            var svc = _orderService;
            Task.Run(() => { try { svc.Checkpoint(); } catch { /* never break the board */ } });
        }

        var active = _orderService.GetActiveOrders();   // also runs the auto-bump sweep
        if (Signature(active) != _lastSignature)
        {
            RebuildFrom(active);
        }
        else
        {
            foreach (var c in Orders)       c.RefreshElapsed();
            foreach (var c in PinnedOrders) c.RefreshElapsed();
        }
        if (IsBoardEmpty)
        {
            OnPropertyChanged(nameof(WallClockDisplay));
            OnPropertyChanged(nameof(WallDateDisplay));
        }
    }

    // User actions call this — always rebuilds (selection/scroll/set may have changed).
    private void RefreshOrders() => RebuildFrom(_orderService.GetActiveOrders());

    // ── Changes that arrive from outside this board's own commands ──────────
    // The per-second tick only rebuilds when the set of ids/statuses moves, so an item tap made
    // somewhere else (a browser board through the relay, or the relay mirror on the browser
    // side) would sit unseen. These are called on the UI thread by whoever saw the change.

    /// <summary>Reconcile the board against the order service now.</summary>
    public void RefreshBoard() => RefreshOrders();

    /// <summary>Settings were replaced underneath the view-model (browser board mirror): re-read
    /// every setting-driven binding and re-apply skin, templates and key map.</summary>
    public void ApplyExternalSettings()
    {
        NotifySettingsChanged();
        SettingsApplied?.Invoke();
    }

    /// <summary>Re-read the licence now instead of waiting for the once-a-minute check.</summary>
    public void RefreshLicense() => UpdateLicense();

    /// <summary>Re-read the listener / connection fault banner now.</summary>
    public void RefreshHealth() => UpdateListenerHealth();

    private void RebuildFrom(IReadOnlyList<KdsOrder> active)
    {
        var _rebuildSw = System.Diagnostics.Stopwatch.StartNew();
        ActiveOrderCount = active.Count;

        // Orders can leave the board without passing through a UI command (the auto-bump sweep,
        // a ticket-complete print), and each of those used to leave its scroll offset behind
        // forever. Prune against the live set instead of trusting every caller to remember.
        if (_scrollOffsets.Count > active.Count)
        {
            var live = new HashSet<Guid>(active.Select(o => o.Id));
            foreach (var stale in _scrollOffsets.Keys.Where(k => !live.Contains(k)).ToList())
                _scrollOffsets.Remove(stale);
        }

        var selIdx = IndexOf(active, _selectedOrderId);
        if (selIdx < 0 && active.Count > 0)
        {
            selIdx             = 0;
            _selectedOrderId   = active[0].Id;
            _selectedItemIndex = -1;
        }
        else if (active.Count == 0)
        {
            _selectedOrderId   = null;
            _selectedItemIndex = -1;
        }

        var s = _settingsService.Current;

        // Stable numbering by arrival (CreatedAt). MARKING an order in-progress keeps it
        // in the active set, so its number — and every other card's number — is unchanged;
        // the card just moves to the frozen pane. Only BUMPING removes an order, which
        // compacts the numbers (the queue refactors). This is the "marking is an override"
        // behaviour the user asked for.
        var byArrival = active.OrderBy(o => o.CreatedAt).ToList();
        var number = new Dictionary<Guid, int>(byArrival.Count);
        for (var i = 0; i < byArrival.Count; i++)
            number[byArrival[i].Id] = i + 1;
        int total = byArrival.Count;

        // Reconcile the frozen pane first: a card marked in-progress is CREATED there and then
        // dropped from the queue, so it's never a member of both collections at once. Each pane's
        // cards come from PlanPanes: one card per ticket, or - LONG TICKETS: CARRY OVER - one card
        // per PART of a ticket too tall for the pane, plus page spacers.
        long tPlan0 = _rebuildSw.ElapsedMilliseconds;
        var (pinnedPlans, queuePlans, hidden) = PlanPanes(active);
        long tPlan = _rebuildSw.ElapsedMilliseconds - tPlan0;
        var pinNow = pinnedPlans;
        var admitNow = queuePlans;
        if (RenderBudget.AdmitPerPass > 0)
        {
            // Low-end heads: build at most N new cards per pane in this pass; the rest arrive on
            // idle passes (a ticket marked in-progress moves panes, i.e. is a new card over there).
            bool deferQ, deferP;
            (pinNow, deferP) = CarryOverPlanner.StaggerAdmissions(pinnedPlans,
                new HashSet<string>(PinnedOrders.Select(c => c.CardKey)), RenderBudget.AdmitPerPass,
                MustBuildKeys(pinnedPlans, _selectedOrderId, _selectedItemIndex));
            (admitNow, deferQ) = CarryOverPlanner.StaggerAdmissions(queuePlans,
                new HashSet<string>(Orders.Select(c => c.CardKey)), RenderBudget.AdmitPerPass,
                MustBuildKeys(queuePlans, _selectedOrderId, _selectedItemIndex));
            if ((deferQ || deferP) && !_admitPending)
            {
                _admitPending = true;
                Dispatcher.UIThread.Post(() => { _admitPending = false; RefreshOrders(); }, DispatcherPriority.Background);
            }
        }
        long tRec0 = _rebuildSw.ElapsedMilliseconds;
        CardReconciler.ResetTicks();
        CardReconciler.ReconcileCards(PinnedOrders, pinNow, _selectedOrderId, _selectedItemIndex,
            _scrollOffsets, number, total, s);
        CardReconciler.ReconcileCards(Orders, admitNow, _selectedOrderId, _selectedItemIndex,
            _scrollOffsets, number, total, s);
        long tRec = _rebuildSw.ElapsedMilliseconds - tRec0;
        if (RenderBudget.DeferTeardown && !_purgePending
            && (Orders.Any(c => c.IsRetired) || PinnedOrders.Any(c => c.IsRetired)))
        {
            _purgePending = true;
            Dispatcher.UIThread.Post(PurgeRetired, DispatcherPriority.Background);
        }
        HiddenOrderCount = hidden;
        _carryPlanSignature = PlanSignature(pinnedPlans, queuePlans);

        // Measurements of tickets that left the board are dead weight.
        if (_carryMeasures.Count > active.Count)
        {
            var liveIds = new HashSet<Guid>(active.Select(o => o.Id));
            foreach (var gone in _carryMeasures.Keys.Where(k => !liveIds.Contains(k)).ToList())
                _carryMeasures.Remove(gone);
        }

        if (ShowTrash)
        {
            var deleted = _orderService.GetDeletedOrders();
            DeletedOrders.Clear();
            foreach (var o in deleted.OrderByDescending(o => o.CreatedAt))
                DeletedOrders.Add(new OrderCardViewModel(o,
                    warningMinutes: s.WarningMinutes, overdueMinutes: s.OverdueMinutes));
        }

        // The compact bottom rail always displays All Day counts. Keeping this collection
        // live is cheap and avoids a decorative control that depends on keyboard-only state.
        long tDay0 = _rebuildSw.ElapsedMilliseconds;
        RefreshAllDay();
        long tDay = _rebuildSw.ElapsedMilliseconds - tDay0;

        OnPropertyChanged(nameof(OpenOrderCount));
        OnPropertyChanged(nameof(IsBoardEmpty));
        if (IsBoardEmpty)
        {
            OnPropertyChanged(nameof(WallClockDisplay));
            OnPropertyChanged(nameof(WallDateDisplay));
        }

        _lastSignature = Signature(active);

        _rebuildSw.Stop();
        if (_rebuildSw.ElapsedMilliseconds > 50)
            DiagnosticsLog.Info("perf", $"RebuildFrom {_rebuildSw.ElapsedMilliseconds}ms rendered={Orders.Count + PinnedOrders.Count} active={active.Count} managedMB={GC.GetTotalMemory(false) / 1048576} plan={tPlan} reconcile={tRec} (insert={CardReconciler.Ms(CardReconciler.InsertTicks):0} move={CardReconciler.Ms(CardReconciler.MoveTicks):0} sync={CardReconciler.Ms(CardReconciler.SyncTicks):0}) allday={tDay}");
            BoardRebuilt?.Invoke();
    }

    /// <summary>
    /// Which tickets each pane shows, as cards. Sticky split ON: active is In-Progress-first, then
    /// arrival (see OrderService), so the Where()s preserve arrival order within each pane; nav
    /// order == display order. OFF: ONE scrolling list (Rush-first, then arrival — same as
    /// DisplayOrder so nav stays in sync); marking a card only highlights it in place. Each pane is
    /// capped (see MaxQueueCards / MaxPinnedCards); the overflow is reported as hidden.
    /// </summary>
    private (IReadOnlyList<CardPlan> Pinned, IReadOnlyList<CardPlan> Queue, int Hidden) PlanPanes(IReadOnlyList<KdsOrder> active)
    {
        List<KdsOrder> pinned, queue;
        if (SplitOn && IsCompactNarrow)
        {
            // Phone portrait has no room for a side pane: in-progress tickets lead the one column.
            pinned = [];
            queue  = active.Where(o => o.Status == OrderStatus.InProgress)
                           .Concat(active.Where(o => o.Status == OrderStatus.New)).ToList();
        }
        else if (SplitOn)
        {
            pinned = active.Where(o => o.Status == OrderStatus.InProgress).ToList();
            queue  = active.Where(o => o.Status == OrderStatus.New).ToList();
        }
        else
        {
            pinned = [];
            queue  = DisplayOrder(active);
        }
        int hidden = Math.Max(0, pinned.Count - MaxPinnedCards) + Math.Max(0, queue.Count - MaxQueueCards);
        if (pinned.Count > MaxPinnedCards) pinned = pinned.Take(MaxPinnedCards).ToList();
        if (queue.Count > MaxQueueCards)   queue  = queue.Take(MaxQueueCards).ToList();
        // The pinned pane is one horizontal strip with no pages, so it never needs spacers.
        var queuePlans = PlanCards(queue, _queueGeometry, keepTogether: CarryOverPlanner.KeepSplitTicketsTogether);
        if (LineBoard.Core.Layout.RenderBudget.Pages is { } pages && _queueGeometry is { IsKnown: true, SlotsPerPage: > 0 and < int.MaxValue } g)
        {
            int maxCards = Math.Max(4, (int)Math.Ceiling(g.SlotsPerPage * pages * 2));
            var (capped, dropped) = CarryOverPlanner.CapCards(queuePlans, maxCards, _selectedOrderId);
            queuePlans = capped;
            hidden += dropped;
        }
        return (PlanCards(pinned, _pinnedGeometry, keepTogether: false), queuePlans, hidden);
    }

    /// <summary>
    /// LEVER C: the view's TextLayout pre-measure for a ticket no card has rendered yet (lean cards
    /// only; null = not available). The result enters the cache like a reading and is merged over
    /// by the real walk later.
    /// </summary>
    public Func<KdsOrder, TicketMeasure?>? PreMeasure { get; set; }
    public string CarryEpoch => _carryEpoch;
    public int PreMeasured { get; private set; }

    private IReadOnlyList<CardPlan> PlanCards(IReadOnlyList<KdsOrder> orders, BoardGeometry geometry, bool keepTogether)
    {
        if (!IsCarryOver) return orders.Select(CardPlan.Whole).ToList();
        if (PreMeasure is { } pre && geometry.IsKnown)
            foreach (var o in orders)
                if (!_carryMeasures.ContainsKey(o.Id) && pre(o) is { } m)
                {
                    _carryMeasures[o.Id] = m; PreMeasured++;
                    DiagnosticsLog.Info("perf", $"premeasure {o.Id.ToString("N")[..6]} lines={m.Items.Count} blocks={m.Items.Sum(i => i.Block):0}");
                }
        return CarryOverPlanner.Plan(orders, _carryMeasures, geometry, keepTogether);
    }

    private static string PlanSignature(IReadOnlyList<CardPlan> pinned, IReadOnlyList<CardPlan> queue)
        => CarryOverPlanner.Signature(pinned) + "||" + CarryOverPlanner.Signature(queue);

    // ── Long tickets carry over: the measure -> plan loop ───────────────────────────────────
    // The view measures what it actually rendered (MainView.MeasureCarryOver) and reports it here.
    // The plan is a pure function of these numbers (CarryOverPlanner), so the board re-plans only
    // when the plan's signature moves - a new ticket measured, a width / text-size change - and a
    // second report of the same numbers is free.
    private readonly Dictionary<Guid, TicketMeasure> _carryMeasures = new();
    private string _carryEpoch = "";
    private BoardGeometry _queueGeometry;
    private BoardGeometry _pinnedGeometry;
    private string _carryPlanSignature = "";
    private bool _admitPending;
    private bool _purgePending;

    // LEVER B: one retired card's teardown per idle pass, re-posted while any remain.
    private void PurgeRetired()
    {
        _purgePending = false;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool more = CardReconciler.PurgeRetired(Orders) | CardReconciler.PurgeRetired(PinnedOrders);
        if (sw.ElapsedMilliseconds >= 20) DiagnosticsLog.Info("perf", $"purge retired {sw.ElapsedMilliseconds}ms");
        if (more && !_purgePending)
        {
            _purgePending = true;
            Dispatcher.UIThread.Post(PurgeRetired, DispatcherPriority.Background);
        }
    }

    /// <summary>The cards a staggered pass may never defer: the selection's first part (it carries
    /// the highlight the operator just moved) and the part showing the selected item.</summary>
    private static HashSet<string>? MustBuildKeys(IReadOnlyList<CardPlan> plans, Guid? selectedId, int selectedItem)
    {
        if (selectedId is not { } id) return null;
        var keys = new HashSet<string> { CardPlan.KeyFor(id, 0) };
        if (selectedItem >= 0)
            foreach (var plan in plans)
                if (!plan.IsSpacer && plan.Order!.Id == id && plan.Part is { } part
                    && part.Segments.Any(seg => seg.ItemIndex == selectedItem))
                    keys.Add(plan.Key);
        return keys;
    }

    /// <summary>The plan the board currently renders (for the render harness's settle loop).</summary>
    public string CarryPlanSignature => _carryPlanSignature;

    /// <summary>How many times a measurement changed the carry-over plan (diagnostics / render harness).</summary>
    public int CarryReplans { get; private set; }

    /// <summary>
    /// Fresh measurements from the view. <paramref name="epoch"/> names everything a measurement
    /// depends on (skin, card width, text sizes, zoom, flow); a new epoch discards the cache.
    /// Returns true when the plan changed and the board was re-reconciled.
    /// </summary>
    public bool ReportCarryMeasurements(string epoch, BoardGeometry queue, BoardGeometry pinned,
        IReadOnlyDictionary<Guid, TicketMeasure> readings)
    {
        if (!IsCarryOver) return false;
        if (epoch != _carryEpoch)
        {
            _carryMeasures.Clear();
            _carryEpoch = epoch;
        }
        foreach (var (id, reading) in readings)
        {
            if (_carryMeasures.TryGetValue(id, out var old))
            {
                double ob = old.Items.Sum(i => i.Block), nb = reading.Items.Sum(i => i.Block);
                if (Math.Abs(ob - nb) >= 1)
                    DiagnosticsLog.Info("perf", $"remeasure {id.ToString("N")[..6]} blocks {ob:0} -> {nb:0}");
                _carryMeasures[id] = TicketMeasure.Merge(old, reading);
            }
            else _carryMeasures[id] = reading;
        }
        _queueGeometry = queue;
        _pinnedGeometry = pinned;

        var (pinnedPlans, queuePlans, _) = PlanPanes(_orderService.GetActiveOrders());
        if (PlanSignature(pinnedPlans, queuePlans) == _carryPlanSignature) return false;
        CarryReplans++;
        RefreshOrders();
        return true;
    }

    private void RefreshAllDay()
    {
        var items = _orderService.GetAllDayItems();
        AllDayItems.Clear();
        foreach (var (name, count) in items)
            AllDayItems.Add(new AllDayItemViewModel(name, count));
        OnPropertyChanged(nameof(AllDaySummaryItems));
    }

    private static int IndexOf(IReadOnlyList<KdsOrder> orders, Guid? id)
    {
        if (id is null) return -1;
        for (var i = 0; i < orders.Count; i++)
            if (orders[i].Id == id) return i;
        return -1;
    }

    // The rendered card VM for an order (scrolling queue or frozen pane), or null if it isn't
    // currently rendered. Used for in-place updates so a single-card interaction doesn't rebuild all.
    private OrderCardViewModel? FindCard(Guid id) => FindCards(id).FirstOrDefault();

    // Every card an order renders as: one, or each part of a carried-over ticket.
    private IEnumerable<OrderCardViewModel> FindCards(Guid id)
        => CardReconciler.PartsOf(Orders, id).Concat(CardReconciler.PartsOf(PinnedOrders, id));
}
