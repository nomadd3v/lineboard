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
    /// Only Clean Square and Charcoal are offered. A box already saved on a retired skin keeps it and keeps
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
    // Attention prods: one-shot cues, never a strobe.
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
    // Five sections, each a whole screen. Timers sit with the board layout (BOARD) and the station
    // role with the other "how staff work a ticket" switches (WORKFLOW). The retired TIMING and
    // STATION names still resolve (LegacySections) so a stale caller lands on the right screen
    // instead of the DISPLAY fallback.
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

    /// <summary>Legacy section names, mapped to where their content lives now.</summary>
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
}
