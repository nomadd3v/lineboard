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

    // ── Empty board ───────────────────────────────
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
}
