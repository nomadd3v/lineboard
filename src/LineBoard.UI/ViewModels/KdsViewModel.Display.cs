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

// Display settings, skin colours and per-device layout (phone / TV) state of the board.
public partial class KdsViewModel
{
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
    // columns without enlarging a single word. They now follow it, offset so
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
    // hybrid expo uses purple modifiers on black. The skin never
    // OVERRIDES the setting afterwards: a hard-coded pair would leave the colour pickers as dead
    // controls on most themes, so the setting is always read - the per-theme defaults live in ApplyTheme where they belong.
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
    // A done modifier on Clean Square / Charcoal slate on the white card,
    // 5.8:1. Same value as each theme's KdsDoneLine key; the converter needs a brush, not a resource.
    public IBrush DoneLineBrush { get; } = new SolidColorBrush(Color.Parse("#5F6670"));
    // The white-card skins get a dark teal: the cyan default is 1.7:1 on white.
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
    /// next card instead of scrolling inside its own. SCROLL keeps the card at board height and scrolls inside it.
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
    /// <summary>Fleet: the corporate skin; its own card template, top rail and bottom rail.</summary>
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

    // ── PHONE: functional portrait and landscape layouts for small devices. Driven by the live window size, never by platform or a setting, and
    // re-evaluated on every resize because rotation does not restart the activity. Thresholds are in
    // logical px: a phone is 411x918 / 918x411; a TV box (960x540), tablet portrait (800 wide)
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
}
