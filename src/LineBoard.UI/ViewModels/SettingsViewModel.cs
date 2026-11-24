using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Enums;
using LineBoard.Core.Security;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.UI.ViewModels;

/// <summary>
/// Backs the in-app settings modal. Only exposes settings that are actually wired
/// to behaviour (colours, font, columns, timing, printer port, sound, two-touch,
/// and the key/button assignments). Load reads the shared KdsSettings; Save writes
/// them back and persists.
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settings;
    public event Action<string>? ThemePreviewRequested;

    public SettingsViewModel(ISettingsService settings, IRulesService? rules = null,
        LineBoard.Core.Licensing.ILicenseService? license = null)
    {
        _settings = settings;
        _rules = rules;
        LoadLicenseInfo(license);
        Load();
        MarkClean();
    }

    // Feature switches (deployment config) — the settings screen hides a toggle when its
    // feature is turned off for this customer.
    public bool StickySplitFeature => _settings.Current.EnableStickySplit;
    public bool TwoTouchFeature     => _settings.Current.EnableTwoTouchBump;
    public bool TrashFeature        => _settings.Current.EnableTrash;
    public bool CounterFeature      => _settings.Current.EnableCounter;
    public bool InProgressFeature   => _settings.Current.EnableInProgress;

    /// <summary>
    /// ALLOW MINIMIZE only means something where there is a window to minimize: the Windows
    /// desktop head. Android and the browser board hide the row. Gated on the OS rather than on
    /// the app lifetime so the headless Shots harness (no desktop lifetime) still renders it.
    /// </summary>
    public static bool WindowControlsSupported => !OperatingSystem.IsAndroid() && !OperatingSystem.IsBrowser();
    public bool ShowAllowMinimize => WindowControlsSupported;

    // ── Timing ───────────────────────────────────────────────────────────────
    [ObservableProperty] private int _warningMinutes;
    [ObservableProperty] private int _overdueMinutes;

    // ── Printer ──────────────────────────────────────────────────────────────
    [ObservableProperty] private int _printerPort;
    [ObservableProperty] private bool _posDbEnabled;
    [ObservableProperty] private string _posDbHost = "127.0.0.1";
    [ObservableProperty] private int _posDbPort = 3306;
    [ObservableProperty] private string _posDbDatabase = "posdb";
    [ObservableProperty] private string _posDbUser = "kds_reader";
    [ObservableProperty] private string _posDbStations = "";
    [ObservableProperty] private int _posDbPollSeconds = 3;

    // ── Display ──────────────────────────────────────────────────────────────
    [ObservableProperty] private int _itemFontSize;
    [ObservableProperty] private int _columnCount;
    [ObservableProperty] private double _uiScale;
    // The readout is a percentage - "70%" reads like a zoom control, "0.7" does not.
    public string UiScaleDisplay => $"{UiScale * 100:0}%";
    partial void OnUiScaleChanged(double value) => OnPropertyChanged(nameof(UiScaleDisplay));
    [ObservableProperty] private Color _itemColor;
    [ObservableProperty] private Color _modifierColor;
    [ObservableProperty] private Color _cardColor;
    [ObservableProperty] private Color _screenColor;
    [ObservableProperty] private string _themePreset = "Fleet";
    [ObservableProperty] private bool _touchMode = true;
    [ObservableProperty] private string _stationRole = "Kitchen";
    [ObservableProperty] private string _orderDirection = "OldestLeft";
    [ObservableProperty] private bool _allowMinimize;
    [ObservableProperty] private bool _bottomRailButtons;

    public bool IsClassicTheme => ThemePreset == "ClassicContrast";

    [ObservableProperty] private string _boardFlow = "Columns";
    public bool IsColumnFlow => BoardFlow != "Rows";
    public bool IsRowFlow    => BoardFlow == "Rows";

    partial void OnBoardFlowChanged(string value)
    {
        OnPropertyChanged(nameof(IsColumnFlow));
        OnPropertyChanged(nameof(IsRowFlow));
    }

    [RelayCommand]
    private void SelectBoardFlow(string? flow)
    {
        if (flow is "Rows" or "Columns") BoardFlow = flow;
    }

    // LONG TICKETS (BOARD tab): CARRY OVER (default) splits a ticket taller than the board into
    // continuation cards; SCROLL keeps the old in-card scrolling for sites that want it.
    [ObservableProperty] private string _longTicketMode = "CarryOver";
    public bool IsCarryOverTickets => LongTicketMode != "Scroll";
    public bool IsScrollTickets    => LongTicketMode == "Scroll";

    partial void OnLongTicketModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsCarryOverTickets));
        OnPropertyChanged(nameof(IsScrollTickets));
    }

    [RelayCommand]
    private void SelectLongTicketMode(string? mode)
    {
        if (mode is "CarryOver" or "Scroll") LongTicketMode = mode;
    }
    public bool IsDarkTheme => ThemePreset == "DarkKitchen";
    public bool IsTerminalTheme => ThemePreset == "DenseTerminal";
    public bool IsGreenTerminalTheme => ThemePreset == "GreenTerminal";
    public bool IsHybridTheme => ThemePreset == "HybridExpo";
    public bool IsMonochromeTheme => ThemePreset == "ModernMonochrome";
    public bool IsWorkflowTheme => ThemePreset == "TouchWorkflow";
    public bool IsLiveOpsTheme => ThemePreset == "LiveOps";
    public bool IsCleanSquareTheme => ThemePreset == "CleanSquare";
    public bool IsCharcoalTheme  => ThemePreset == "Charcoal";
    public bool IsFleetTheme       => ThemePreset == "Fleet";
    public bool IsHighContrastTheme => ThemePreset == "HighContrast";

    /// <summary>
    /// Only Clean Square and Charcoal are offered (the owner, 2026-10-15: "hide the themes except
    /// for charcoal and clean square"). A box already saved on a retired skin keeps it and keeps
    /// its tile, so it can still be seen as selected and picked again; nobody else sees it.
    /// </summary>
    [ObservableProperty] private string _loadedThemePreset = "";
    public bool ShowHybridTile     => LoadedThemePreset == "HybridExpo";
    public bool ShowClassicTile    => LoadedThemePreset == "ClassicContrast";
    public bool ShowMonochromeTile => LoadedThemePreset == "ModernMonochrome";
    public bool ShowLiveOpsTile    => LoadedThemePreset == "LiveOps";

    partial void OnLoadedThemePresetChanged(string value)
    {
        OnPropertyChanged(nameof(ShowHybridTile));
        OnPropertyChanged(nameof(ShowClassicTile));
        OnPropertyChanged(nameof(ShowMonochromeTile));
        OnPropertyChanged(nameof(ShowLiveOpsTile));
    }
    public bool IsKitchenRole => StationRole == "Kitchen";
    public bool IsExpoRole => StationRole == "Expo";
    public bool IsOldestLeft => OrderDirection == "OldestLeft";
    public bool IsOldestRight => OrderDirection == "OldestRight";

    partial void OnThemePresetChanged(string value)
    {
        OnPropertyChanged(nameof(IsClassicTheme));
        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(IsTerminalTheme));
        OnPropertyChanged(nameof(IsGreenTerminalTheme));
        OnPropertyChanged(nameof(IsHybridTheme));
        OnPropertyChanged(nameof(IsMonochromeTheme));
        OnPropertyChanged(nameof(IsWorkflowTheme));
        OnPropertyChanged(nameof(IsLiveOpsTheme));
        OnPropertyChanged(nameof(IsCleanSquareTheme));
        OnPropertyChanged(nameof(IsCharcoalTheme));
        OnPropertyChanged(nameof(IsFleetTheme));
        OnPropertyChanged(nameof(IsHighContrastTheme));
        OnPropertyChanged(nameof(SupportsQueueRail));
    }

    partial void OnStationRoleChanged(string value)
    {
        OnPropertyChanged(nameof(IsKitchenRole));
        OnPropertyChanged(nameof(IsExpoRole));
    }

    partial void OnOrderDirectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsOldestLeft));
        OnPropertyChanged(nameof(IsOldestRight));
    }

    public bool ShowKeyMappings => !TouchMode;
    partial void OnTouchModeChanged(bool value) => OnPropertyChanged(nameof(ShowKeyMappings));

    // ── Behaviour / sound ────────────────────────────────────────────────────
    [ObservableProperty] private bool _twoTouchBump;
    [ObservableProperty] private bool _requireAllItemsToBump;
    [ObservableProperty] private bool _itemByItemBump;
    [ObservableProperty] private bool _arrivalSoundEnabled;
    // Attention prods (the owner's spike): one-shot cues, never a strobe.
    [ObservableProperty] private bool _timerPopEnabled = true;
    [ObservableProperty] private int _timerPopSeconds = TicketProds.DefaultTimerPopSeconds;
    [ObservableProperty] private bool _ageFlashEnabled = true;
    [ObservableProperty] private bool _frozenPaneEnabled;
    [ObservableProperty] private bool _showQueueRail;

    // ── Browser board (opt-in LAN remote screen, served by the web settings server) ──
    [ObservableProperty] private bool _browserBoardEnabled;

    /// <summary>Where the board is served, from the port the web settings server binds.</summary>
    public string BrowserBoardHint =>
        $"Shows and works this board in any browser on the network, at port {_settings.Current.WebSettingsPort} /board/. A browser can bump tickets, so keep the BOARD PIN on.";

    // ── Section navigation ───────────────────────────────────────────────────
    // Five sections, each a whole screen. The 2026-10-02 design pass merged TIMING and STATION
    // away: TIMING was one card on an otherwise empty screen and STATION was a single two-way
    // choice. Timers now sit with the board layout (BOARD) and the station role with the other
    // "how staff work a ticket" switches (WORKFLOW). The old names still resolve so a stale
    // caller lands on the right screen instead of the DISPLAY fallback.
    [ObservableProperty] private string _section = "DISPLAY";

    public bool IsDisplaySection  => Section == "DISPLAY";
    public bool IsBoardSection    => Section == "BOARD";
    public bool IsWorkflowSection => Section == "WORKFLOW";
    public bool IsInputSection    => Section == "INPUT";
    public bool IsPrinterSection  => Section == "PRINTER";

    partial void OnSectionChanged(string value)
    {
        OnPropertyChanged(nameof(IsDisplaySection));
        OnPropertyChanged(nameof(IsBoardSection));
        OnPropertyChanged(nameof(IsWorkflowSection));
        OnPropertyChanged(nameof(IsInputSection));
        OnPropertyChanged(nameof(IsPrinterSection));
    }

    /// <summary>Every section name the screen can show. Anything else falls back to DISPLAY.</summary>
    public static readonly string[] KnownSections =
        ["DISPLAY", "BOARD", "WORKFLOW", "INPUT", "PRINTER"];

    /// <summary>Pre-2026-10-02 section names, mapped to where their content lives now.</summary>
    private static readonly Dictionary<string, string> LegacySections = new(StringComparer.Ordinal)
    {
        ["TIMING"]  = "BOARD",
        ["STATION"] = "WORKFLOW",
    };

    [RelayCommand]
    private void SelectSection(string? section)
    {
        // Fall back for ANY unrecognised value, not just null. Section visibility is a set of
        // equality checks, so an unknown name hid every panel at once and left the operator
        // staring at an empty settings screen with no way back except CANCEL.
        ConfirmingReset = false;   // moving on disarms a pending reset
        if (section is not null && LegacySections.TryGetValue(section, out var mapped)) section = mapped;
        Section = section is not null && KnownSections.Contains(section, StringComparer.Ordinal)
            ? section
            : "DISPLAY";
    }

    // The four ticket-colour pickers are a fine-tune, not a routine setting: picking a skin
    // already loads its palette. They stay folded until the operator asks, so DISPLAY fits on
    // one 1280x800 screen without scrolling. Not persisted - it is a screen state, not a setting.
    [ObservableProperty] private bool _showColourTuning;

    /// <summary>Only the hybrid-family skins draw a queue rail, so the toggle hides elsewhere.</summary>
    public bool SupportsQueueRail => IsHybridTheme || IsWorkflowTheme;   // matches KdsViewModel.IsHybridFamily

    // ── Button / key mappings ────────────────────────────────────────────────
    [ObservableProperty] private string _keyPrevCard      = "";
    [ObservableProperty] private string _keyNextCard      = "";
    [ObservableProperty] private string _keyScrollUp      = "";
    [ObservableProperty] private string _keyScrollDown    = "";
    [ObservableProperty] private string _keyBump          = "";
    [ObservableProperty] private string _keyRecall        = "";
    [ObservableProperty] private string _keyInProgress    = "";
    [ObservableProperty] private string _keyDelete        = "";
    [ObservableProperty] private string _keyBumpItem      = "";
    [ObservableProperty] private string _keyToggleTrash   = "";
    [ObservableProperty] private string _keyToggleCounter = "";

    [ObservableProperty] private string? _error;

    // ── Diagnostics: fire synthetic test tickets at the local listener ─────────
    // Sends real ESC/POS bytes to 127.0.0.1:<live printer port> so the whole
    // listener → parser → render chain is exercised, same as a real POS ticket.
    public IReadOnlyList<TestTickets.Scenario> TestScenarios => TestTickets.All;

    [ObservableProperty] private string? _testStatus;

    private async Task SendToListener(byte[] data)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", _settings.Current.PrinterPort);
        await client.GetStream().WriteAsync(data);
    }

    [RelayCommand]
    private async Task FireTest(TestTickets.Scenario? scenario)
    {
        if (scenario is null) return;
        try { await SendToListener(scenario.Data); TestStatus = $"✓ Fired: {scenario.Name}"; }
        catch (Exception ex) { TestStatus = $"✗ {scenario.Name}: {ex.Message}"; }
    }

    [RelayCommand]
    private async Task FireAllTests()
    {
        try
        {
            foreach (var s in TestTickets.All) { await SendToListener(s.Data); await Task.Delay(300); }
            TestStatus = $"✓ Fired all {TestTickets.All.Count} test tickets";
        }
        catch (Exception ex) { TestStatus = $"✗ Fire all failed: {ex.Message}"; }
    }

    // ── Load / Save / Reset ──────────────────────────────────────────────────

    public void Load()
    {
        _loading = true;
        try { LoadFields(); }
        finally { _loading = false; }
    }

    private void LoadFields()
    {
        var s = _settings.Current;
        LoadBugReportSettings(s);
        WarningMinutes      = s.WarningMinutes;
        OverdueMinutes      = s.OverdueMinutes;
        PrinterPort         = s.PrinterPort;
        PosDbEnabled        = s.PosFeed.Enabled;
        PosDbHost           = s.PosFeed.Host;
        PosDbPort           = s.PosFeed.Port;
        PosDbDatabase       = s.PosFeed.Database;
        PosDbUser           = s.PosFeed.User;
        PosDbStations       = string.Join(", ", s.PosFeed.StationFilter);
        PosDbPollSeconds    = s.PosFeed.PollSeconds;
        ItemFontSize        = s.ItemFontSize;
        ColumnCount         = s.ColumnCount;
        UiScale             = s.UiScale;
        BoardFlow           = s.BoardFlow == "Rows" ? "Rows" : "Columns";
        LongTicketMode      = KdsSettings.IsCarryOverMode(s.LongTicketMode) ? "CarryOver" : "Scroll";
        ItemColor           = ParseColor(s.ItemColor,             "#000000");
        ModifierColor       = ParseColor(s.ModifierColor,         "#CC0000");
        CardColor           = ParseColor(s.CardNormalColor,       "#FFFFFF");
        ScreenColor         = ParseColor(s.ScreenBackgroundColor, "#1E1E1E");
        ThemePreset         = s.ThemePreset;
        LoadedThemePreset   = s.ThemePreset;
        // the owner, 2026-10-02: open the colour pickers when this site has overridden the skin's
        // colours, so an override is never invisible. Factory values count as "not overridden".
        ShowColourTuning    = IsCustomPalette(s.ThemePreset, s.ItemColor, s.ModifierColor, s.CardNormalColor, s.ScreenBackgroundColor);
        TouchMode           = s.TouchMode;
        StationRole         = s.StationRole;
        OrderDirection      = s.OrderDirection;
        TwoTouchBump        = s.TwoTouchBump;
        RequireAllItemsToBump = s.RequireAllItemsToBump;
        ItemByItemBump      = s.ItemByItemBump;
        FrozenPaneEnabled   = s.FrozenPaneEnabled;
        ShowQueueRail       = s.ShowQueueRail;
        ArrivalSoundEnabled = s.ArrivalSoundEnabled;
        AllowMinimize       = s.AllowMinimize;
        BottomRailButtons   = s.BottomRailButtons;
        TimerPopEnabled     = s.TimerPopEnabled;
        TimerPopSeconds     = TicketProds.ClampTimerPopSeconds(s.TimerPopSeconds);
        AgeFlashEnabled     = s.AgeFlashEnabled;
        BrowserBoardEnabled = s.BrowserBoardEnabled;
        BoardPinRequired    = s.BoardPinRequired;

        var m = s.ButtonMappings;
        KeyPrevCard      = m.GetValueOrDefault(KdsAction.PrevCard,      "Left");
        KeyNextCard      = m.GetValueOrDefault(KdsAction.NextCard,      "Right");
        KeyScrollUp      = m.GetValueOrDefault(KdsAction.ScrollUp,      "Up");
        KeyScrollDown    = m.GetValueOrDefault(KdsAction.ScrollDown,    "Down");
        KeyBump          = m.GetValueOrDefault(KdsAction.Bump,          "Return");
        KeyRecall        = m.GetValueOrDefault(KdsAction.Recall,        "Back");
        KeyInProgress    = m.GetValueOrDefault(KdsAction.InProgress,    "Space");
        KeyDelete        = m.GetValueOrDefault(KdsAction.Delete,        "Delete");
        KeyBumpItem      = m.GetValueOrDefault(KdsAction.BumpItem,      "B");
        KeyToggleTrash   = m.GetValueOrDefault(KdsAction.ToggleTrash,   "T");
        KeyToggleCounter = m.GetValueOrDefault(KdsAction.ToggleCounter, "C");
    }

    /// <summary>Validate inputs; returns false and sets Error if anything is out of range.</summary>
    public bool Validate()
    {
        if (PrinterPort is < 1 or > 65535) { Error = "Printer port must be 1–65535."; return false; }
        if (PosDbPort is < 1 or > 65535) { Error = "Database port must be 1–65535."; return false; }
        if (PosDbPollSeconds is < 1 or > 300) { Error = "Database poll interval must be 1–300 seconds."; return false; }
        if (PosDbEnabled && (string.IsNullOrWhiteSpace(PosDbHost) || string.IsNullOrWhiteSpace(PosDbDatabase) ||
                             string.IsNullOrWhiteSpace(PosDbUser)))
        { Error = "Database host, name, and read-only user are required."; return false; }
        if (ItemFontSize is < 10 or > 80)  { Error = "Item font size must be 10–80."; return false; }
        if (ColumnCount is < 1 or > 12)    { Error = "Column count must be 1–12."; return false; }
        if (UiScale is < 0.5 or > 2.0)     { Error = "Board zoom must be 50–200%."; return false; }
        if (WarningMinutes < 0 || OverdueMinutes < 0) { Error = "Minutes can't be negative."; return false; }
        Error = null;
        return true;
    }

    public void Save()
    {
        var s = _settings.Current;
        SaveBugReportSettings(s);
        s.WarningMinutes        = WarningMinutes;
        s.OverdueMinutes        = OverdueMinutes;
        s.PrinterPort           = PrinterPort;
        s.PosFeed.Enabled     = PosDbEnabled;
        s.PosFeed.Host        = PosDbHost.Trim();
        s.PosFeed.Port        = PosDbPort;
        s.PosFeed.Database    = PosDbDatabase.Trim();
        s.PosFeed.User        = PosDbUser.Trim();
        s.PosFeed.PollSeconds = PosDbPollSeconds;
        s.PosFeed.StationFilter = PosDbStations.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        s.ItemFontSize          = ItemFontSize;
        s.ColumnCount           = ColumnCount;
        s.UiScale               = UiScale;
        s.BoardFlow             = BoardFlow;
        s.LongTicketMode        = LongTicketMode;
        s.ItemColor             = ToHex(ItemColor);
        s.ModifierColor         = ToHex(ModifierColor);
        s.CardNormalColor       = ToHex(CardColor);
        s.ScreenBackgroundColor = ToHex(ScreenColor);
        s.ThemePreset           = ThemePreset;
        s.TouchMode             = TouchMode;
        s.StationRole           = StationRole;
        s.OrderDirection        = OrderDirection;
        s.TwoTouchBump          = TwoTouchBump;
        s.RequireAllItemsToBump = RequireAllItemsToBump;
        s.ItemByItemBump        = ItemByItemBump;
        s.FrozenPaneEnabled     = FrozenPaneEnabled;
        s.ShowQueueRail         = ShowQueueRail;
        s.ArrivalSoundEnabled   = ArrivalSoundEnabled;
        s.AllowMinimize         = AllowMinimize;
        s.BottomRailButtons     = BottomRailButtons;
        s.TimerPopEnabled       = TimerPopEnabled;
        s.TimerPopSeconds       = TicketProds.ClampTimerPopSeconds(TimerPopSeconds);
        s.AgeFlashEnabled       = AgeFlashEnabled;
        KioskPins.OnBrowserBoardSaved(s, s.BrowserBoardEnabled, BrowserBoardEnabled);   // off = sign every browser out
        s.BrowserBoardEnabled   = BrowserBoardEnabled;
        s.BoardPinRequired      = BoardPinRequired;

        s.ButtonMappings[KdsAction.PrevCard]      = KeyPrevCard;
        s.ButtonMappings[KdsAction.NextCard]      = KeyNextCard;
        s.ButtonMappings[KdsAction.ScrollUp]      = KeyScrollUp;
        s.ButtonMappings[KdsAction.ScrollDown]    = KeyScrollDown;
        s.ButtonMappings[KdsAction.Bump]          = KeyBump;
        s.ButtonMappings[KdsAction.Recall]        = KeyRecall;
        s.ButtonMappings[KdsAction.InProgress]    = KeyInProgress;
        s.ButtonMappings[KdsAction.Delete]        = KeyDelete;
        s.ButtonMappings[KdsAction.BumpItem]      = KeyBumpItem;
        s.ButtonMappings[KdsAction.ToggleTrash]   = KeyToggleTrash;
        s.ButtonMappings[KdsAction.ToggleCounter] = KeyToggleCounter;

        _settings.Save();
        MarkClean();
    }

    // ── Reset to defaults: two taps, both on screen ───────────────────────────
    // the owner (2026-10-02) asked for a RESET TO DEFAULTS button that cannot be hit by accident
    // and confirms by touch. The first tap only arms it (ConfirmingReset swaps the footer's
    // left side for a confirm strip); the second tap, on a different button, does the reset.
    // Any section change or CANCEL/SAVE path leaves the armed state behind, and the reset
    // itself touches this view-model only - SAVE is still what persists it.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNormalFooter))]
    private bool _confirmingReset;

    // ── Unsaved changes (panel mode, 2026-10-05) ─────────────────────────────
    // the owner: "do they have to take the whole screen? hard for mouse users". On a wide screen
    // Settings is a panel over the dimmed board with an X and Esc to close. Neither of those
    // may silently throw edits away: with unsaved changes they ask first (this strip), and
    // clicking the dimmed backdrop does nothing at all. CANCEL stays an explicit discard.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNormalFooter))]
    private bool _confirmingDiscard;

    /// <summary>The ordinary SAVE / CANCEL row: hidden while either confirm strip is up.</summary>
    public bool ShowNormalFooter => !ConfirmingReset && !ConfirmingDiscard;

    // View/UI state, not settings: changing these is not an "unsaved change".
    private static readonly HashSet<string> NotSettings =
    [
        nameof(Section), nameof(ShowColourTuning), nameof(Error),
        nameof(TestStatus), nameof(ConfirmingReset), nameof(ConfirmingDiscard),
        // The PIN keypad and its messages (SettingsViewModel.Pins.cs). PINs save on OK, not on SAVE.
        nameof(PinPadOpen), nameof(PinPadTitle), nameof(PinPadPrompt), nameof(PinPadDisplay),
        nameof(PinPadMessage), nameof(PinPadIsCode), nameof(PinStatus),
    ];

    private Dictionary<string, object?> _baseline = new();

    private Dictionary<string, object?> SnapshotSettings()
        => typeof(SettingsViewModel)
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetSetMethod() is not null && p.GetIndexParameters().Length == 0
                        && !NotSettings.Contains(p.Name))
            .ToDictionary(p => p.Name, p => p.GetValue(this));

    /// <summary>Record the current values as "saved" (after Load and after Save).</summary>
    public void MarkClean() => _baseline = SnapshotSettings();

    /// <summary>True when any setting on this screen differs from what was loaded / last saved.</summary>
    public bool HasUnsavedChanges => UnsavedChangeNames().Count > 0;

    /// <summary>Which settings differ from the baseline (diagnostics; the render harness prints it).</summary>
    public IReadOnlyList<string> UnsavedChangeNames()
        => SnapshotSettings().Where(kv => !_baseline.TryGetValue(kv.Key, out var v) || !Equals(v, kv.Value))
                             .Select(kv => kv.Key).ToList();

    [RelayCommand] private void KeepEditing() => ConfirmingDiscard = false;

    [RelayCommand] private void AskReset()    => ConfirmingReset = true;
    [RelayCommand] private void CancelReset() => ConfirmingReset = false;

    [RelayCommand]
    private void ConfirmReset()
    {
        ResetDefaults();
        ConfirmingReset = false;
    }

    public void ResetDefaults()
    {
        WarningMinutes = 5; OverdueMinutes = 10; PrinterPort = 9100;
        PosDbEnabled = false; PosDbHost = "127.0.0.1"; PosDbPort = 3306;
        PosDbDatabase = "posdb"; PosDbUser = "kds_reader";
        PosDbStations = ""; PosDbPollSeconds = 3;
        ItemFontSize = 22; ColumnCount = 4; UiScale = 1.0;
        LongTicketMode = "CarryOver";
        ItemColor = ParseColor("#000000", "#000000");
        ModifierColor = ParseColor("#CC0000", "#CC0000");
        CardColor = ParseColor("#FFFFFF", "#FFFFFF");
        ScreenColor = ParseColor("#000000", "#000000");
        TwoTouchBump = false; ArrivalSoundEnabled = true; FrozenPaneEnabled = true;
        TimerPopEnabled = true; TimerPopSeconds = TicketProds.DefaultTimerPopSeconds; AgeFlashEnabled = true;
        RequireAllItemsToBump = false;
        ItemByItemBump = false;
        BrowserBoardEnabled = false;
        BoardPinRequired = true;   // the PIN hashes themselves are never reset from this screen
        TouchMode = true; StationRole = "Kitchen"; OrderDirection = "OldestLeft";
        AllowMinimize = false;
        BottomRailButtons = false;
        ApplyTheme("Fleet");

        var d = KdsSettings.DefaultMappings();
        KeyPrevCard = d[KdsAction.PrevCard]; KeyNextCard = d[KdsAction.NextCard];
        KeyScrollUp = d[KdsAction.ScrollUp]; KeyScrollDown = d[KdsAction.ScrollDown];
        KeyBump = d[KdsAction.Bump]; KeyRecall = d[KdsAction.Recall];
        KeyInProgress = d[KdsAction.InProgress]; KeyDelete = d[KdsAction.Delete];
        KeyBumpItem = d[KdsAction.BumpItem]; KeyToggleTrash = d[KdsAction.ToggleTrash];
        KeyToggleCounter = d[KdsAction.ToggleCounter];
    }

    private static Color ParseColor(string hex, string fallback)
    {
        try { return Color.Parse(hex); } catch { return Color.Parse(fallback); }
    }

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    [RelayCommand]
    private void Adjust(string? target)
    {
        switch (target)
        {
            case "Columns-": ColumnCount = Math.Max(1, ColumnCount - 1); break;
            case "Columns+": ColumnCount = Math.Min(12, ColumnCount + 1); break;
            case "Font-": ItemFontSize = Math.Max(10, ItemFontSize - 1); break;
            case "Font+": ItemFontSize = Math.Min(80, ItemFontSize + 1); break;
            case "Zoom-": UiScale = Math.Round(Math.Max(0.5, UiScale - 0.05), 2); break;
            case "Zoom+": UiScale = Math.Round(Math.Min(2.0, UiScale + 0.05), 2); break;
            case "Warning-": WarningMinutes = Math.Max(0, WarningMinutes - 1); break;
            case "Warning+": WarningMinutes = Math.Min(240, WarningMinutes + 1); break;
            case "Overdue-": OverdueMinutes = Math.Max(0, OverdueMinutes - 1); break;
            case "Overdue+": OverdueMinutes = Math.Min(480, OverdueMinutes + 1); break;
            case "Pop-": TimerPopSeconds = TicketProds.ClampTimerPopSeconds(TimerPopSeconds - TicketProds.TimerPopStep); break;
            case "Pop+": TimerPopSeconds = TicketProds.ClampTimerPopSeconds(TimerPopSeconds + TicketProds.TimerPopStep); break;
            case "Port-": PrinterPort = Math.Max(1, PrinterPort - 1); break;
            case "Port+": PrinterPort = Math.Min(65535, PrinterPort + 1); break;
            case "Port-100": PrinterPort = Math.Max(1, PrinterPort - 100); break;
            case "Port+100": PrinterPort = Math.Min(65535, PrinterPort + 100); break;
        }
    }

    /// <summary>The four colours a skin ships with; what "not customised" means for that skin.</summary>
    public static (string Item, string Modifier, string Card, string Screen) DefaultPalette(string? preset) =>
        preset switch
        {
            "ClassicContrast" => ("#101010", "#C2182B", "#FFFDF8", "#101318"),
            "DarkKitchen"     => ("#F7FAFC", "#FFD21F", "#20252B", "#05070A"),
            "DenseTerminal"   => ("#E8DDC7", "#E8DDC7", "#090909", "#050505"),
            "GreenTerminal"   => ("#78E89F", "#4FB477", "#0A1A11", "#06120B"),
            "ModernMonochrome"=> ("#F4F6F8", "#B8BEC5", "#050607", "#020304"),
            "TouchWorkflow"   => ("#111111", "#6038A0", "#F8F4EA", "#071321"),
            // The reference board is black-on-white with red modifiers, on a light grey screen.
            // It used to fall through to the hybrid purple pair, which is not this skin.
            // Polish pass (2026-10-15): modifier #CC0000 -> #A30000 (5.9 -> 8.2:1 on white).
            "Charcoal"      => ("#101010", "#A30000", "#FFFFFF", "#D9D9D9"),
            // Clean Square used to share the "_" row below with Hybrid Expo; its own row now, identical
            // but for a deeper purple (#6038A0 -> #4B2A8C, 8.2 -> 10.5:1 on white).
            "CleanSquare"     => ("#101820", "#4B2A8C", "#F7F2E8", "#071321"),
            "HighContrast"    => ("#000000", "#8B0000", "#FFFFFF", "#000000"),
            // Fleet: near-black item text, deep corporate blue modifiers, white card, charcoal board.
            "Fleet"           => ("#16181C", "#2B4C9B", "#FFFFFF", "#15171B"),
            _                 => ("#101820", "#6038A0", "#F7F2E8", "#071321"),
        };

    /// <summary>
    /// True when the saved colours are neither the skin's own palette nor the factory values a
    /// never-touched settings file carries - i.e. someone deliberately changed them.
    /// </summary>
    /// <summary>
    /// The modifier colour each polished skin shipped with before 2026-10-15. A box that saved it is
    /// NOT customised - it just predates the change - so it renders the new default (read-time
    /// upgrade, see <see cref="UpgradeModifierDefault"/>; the settings file is never rewritten, so
    /// reverting the polish commit reverts the colour too).
    /// </summary>
    private static string? RetiredModifierDefault(string? preset) => preset switch
    {
        "CleanSquare" => "#6038A0",
        "Charcoal"  => "#CC0000",
        // Fleet became the default skin (2026-10-18) while the factory modifier stayed red: a fresh
        // box or a kds-install.ps1 settings.json carries #CC0000, which on Fleet means "not chosen".
        "Fleet"       => "#CC0000",
        "HighContrast" => "#CC0000",
        _             => null,
    };

    /// <summary>The stored modifier colour, or the skin's current default if it is the retired one.</summary>
    public static string UpgradeModifierDefault(string? preset, string stored)
    {
        var retired = RetiredModifierDefault(preset);
        return retired is not null && string.Equals(stored?.Trim(), retired, StringComparison.OrdinalIgnoreCase)
            ? DefaultPalette(preset).Modifier
            : stored ?? "";
    }

    /// <summary>True when a saved colour is neither the skin's own nor the factory default - only then
    /// does CUSTOM TICKET COLOURS repaint that surface (a box that customised item text only keeps
    /// its skin's card and board).</summary>
    public static bool IsCustomSurface(string? saved, string skinDefault, string factoryDefault)
    {
        var v = ToHex(ParseColor(saved ?? "", "#000000"));
        return v != ToHex(ParseColor(skinDefault, "#000000")) && v != ToHex(ParseColor(factoryDefault, "#000000"));
    }

    public static bool IsCustomPalette(string? preset, string item, string modifier, string card, string screen)
    {
        modifier = UpgradeModifierDefault(preset, modifier);
        var saved = (Norm(item), Norm(modifier), Norm(card), Norm(screen));
        var (pi, pm, pc, ps) = DefaultPalette(preset);
        if (saved == (Norm(pi), Norm(pm), Norm(pc), Norm(ps))) return false;
        var f = new KdsSettings();
        // Factory defaults go through the same modifier upgrade, or Charcoal's factory #CC0000 counts as custom.
        if (saved == (Norm(f.ItemColor), Norm(UpgradeModifierDefault(preset, f.ModifierColor)), Norm(f.CardNormalColor), Norm(f.ScreenBackgroundColor))) return false;
        return true;

        static string Norm(string hex) => ToHex(ParseColor(hex, "#000000"));
    }

    [RelayCommand]
    private void ApplyTheme(string? preset)
    {
        if (string.IsNullOrWhiteSpace(preset)) return;
        ThemePreset = preset;
        var (item, modifier, card, screen) = DefaultPalette(preset);
        ItemColor = ParseColor(item, "#101010");
        ModifierColor = ParseColor(modifier, "#C2182B");
        CardColor = ParseColor(card, "#FFFFFF");
        ScreenColor = ParseColor(screen, "#000000");
        ThemePreviewRequested?.Invoke(ThemePreset);
    }

    [RelayCommand]
    private void SelectStationRole(string? role)
    {
        if (role is "Kitchen" or "Expo") StationRole = role;
    }

    [RelayCommand]
    private void SelectOrderDirection(string? direction)
    {
        if (direction is "OldestLeft" or "OldestRight") OrderDirection = direction;
    }
}
