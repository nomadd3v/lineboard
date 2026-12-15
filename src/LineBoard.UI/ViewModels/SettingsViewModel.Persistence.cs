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

/// <summary>Load, save, reset and unsaved-change tracking for the settings panel.</summary>
public partial class SettingsViewModel
{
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
        // Open the colour pickers when this site has overridden the skin's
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
    // RESET TO DEFAULTS cannot be hit by accident and confirms by touch. The first tap only arms it (ConfirmingReset swaps the footer's
    // left side for a confirm strip); the second tap, on a different button, does the reset.
    // Any section change or CANCEL/SAVE path leaves the armed state behind, and the reset
    // itself touches this view-model only - SAVE is still what persists it.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNormalFooter))]
    private bool _confirmingReset;

    // ── Unsaved changes (panel mode) ─────────────────────────────
    // Full-screen settings are awkward for mouse users. On a wide screen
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
        try { return Color.Parse(hex); } catch { return Color.Parse(fallback); } // unparseable hex: use the fallback colour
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
            // Modifier #A30000 is 8.2:1 on white.
            "Charcoal"      => ("#101010", "#A30000", "#FFFFFF", "#D9D9D9"),
            // Clean Square has its own row, identical to the "_" row below but with a deeper purple (#4B2A8C, 10.5:1 on white).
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
    /// The previous factory modifier colour of each skin. A box that saved it is NOT customised
    /// - it just predates the current default - so it renders the current default (read-time
    /// upgrade, see <see cref="UpgradeModifierDefault"/>; the settings file is never rewritten).
    /// </summary>
    private static string? RetiredModifierDefault(string? preset) => preset switch
    {
        "CleanSquare" => "#6038A0",
        "Charcoal"  => "#CC0000",
        // Fleet is the default skin while the factory modifier is red: a fresh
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
