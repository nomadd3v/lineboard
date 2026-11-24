using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// Settings must survive the round trip: screen -> KdsSettings -> disk -> screen.
///
/// This exists because settings HAVE been silently lost before - seven key/bump-bar assignments
/// and four colour pickers stopped being rendered while the view-model kept carrying them, so
/// nothing failed and nobody noticed until an operator went looking. A field that Load() reads
/// but Save() forgets (or vice versa) is the same class of bug and equally invisible. These
/// tests assert the pairing directly, so the next dropped field breaks a build instead of a
/// service call.
/// </summary>
public class SettingsRoundTripTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lineboard-test-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { /* scratch */ }
    }

    private SettingsService NewService() => new(_path);

    [Fact]
    public void EveryEditableField_SurvivesSaveAndReload()
    {
        var service = NewService();
        var vm = new SettingsViewModel(service);

        // Deliberately non-default values across every group the screen edits.
        vm.WarningMinutes      = 7;
        vm.OverdueMinutes      = 13;
        vm.PrinterPort         = 9123;
        vm.ItemFontSize        = 31;
        vm.ColumnCount         = 6;
        vm.ThemePreset         = "DarkKitchen";
        vm.TouchMode           = false;
        vm.StationRole         = "Expo";
        vm.OrderDirection      = "OldestRight";
        vm.TwoTouchBump        = true;
        vm.ArrivalSoundEnabled = false;
        vm.FrozenPaneEnabled   = false;
        vm.ShowQueueRail       = false;
        vm.TimerPopEnabled     = false;
        vm.TimerPopSeconds     = 45;
        vm.AgeFlashEnabled     = false;
        vm.BrowserBoardEnabled = true;     // default OFF, so ON is the non-default value
        vm.LongTicketMode      = "Scroll"; // default CarryOver

        // All eleven assignments — the exact set that went missing from the screen.
        vm.KeyPrevCard      = "A";
        vm.KeyNextCard      = "B";
        vm.KeyScrollUp      = "C";
        vm.KeyScrollDown    = "D";
        vm.KeyBump          = "E";
        vm.KeyRecall        = "F";
        vm.KeyInProgress    = "G";
        vm.KeyDelete        = "H";
        vm.KeyBumpItem      = "I";
        vm.KeyToggleTrash   = "J";
        vm.KeyToggleCounter = "K";

        Assert.True(vm.Validate());
        vm.Save();

        // A brand-new service reads the file from scratch — this is the restart path.
        var reloaded = new SettingsViewModel(NewService());

        Assert.Equal(7,   reloaded.WarningMinutes);
        Assert.Equal(13,  reloaded.OverdueMinutes);
        Assert.Equal(9123, reloaded.PrinterPort);
        Assert.Equal(31,  reloaded.ItemFontSize);
        Assert.Equal(6,   reloaded.ColumnCount);
        Assert.Equal("DarkKitchen", reloaded.ThemePreset);
        Assert.False(reloaded.TouchMode);
        Assert.Equal("Expo", reloaded.StationRole);
        Assert.Equal("OldestRight", reloaded.OrderDirection);
        Assert.True(reloaded.TwoTouchBump);
        Assert.False(reloaded.ArrivalSoundEnabled);
        Assert.False(reloaded.FrozenPaneEnabled);
        Assert.False(reloaded.ShowQueueRail);
        Assert.False(reloaded.TimerPopEnabled);
        Assert.Equal(45, reloaded.TimerPopSeconds);
        Assert.False(reloaded.AgeFlashEnabled);
        Assert.True(reloaded.BrowserBoardEnabled);
        Assert.Equal("Scroll", reloaded.LongTicketMode);

        Assert.Equal("A", reloaded.KeyPrevCard);
        Assert.Equal("B", reloaded.KeyNextCard);
        Assert.Equal("C", reloaded.KeyScrollUp);
        Assert.Equal("D", reloaded.KeyScrollDown);
        Assert.Equal("E", reloaded.KeyBump);
        Assert.Equal("F", reloaded.KeyRecall);
        Assert.Equal("G", reloaded.KeyInProgress);
        Assert.Equal("H", reloaded.KeyDelete);
        Assert.Equal("I", reloaded.KeyBumpItem);
        Assert.Equal("J", reloaded.KeyToggleTrash);
        Assert.Equal("K", reloaded.KeyToggleCounter);
    }

    /// <summary>
    /// Guards the specific failure that started this: a mapping the operator can no longer see
    /// but the input handler still honours. If a binding disappears from the view again, the
    /// view-model surface it dropped is at least still asserted here.
    /// </summary>
    [Fact]
    public void AllElevenActions_HaveAMapping()
    {
        var vm = new SettingsViewModel(NewService());
        vm.Save();

        var mappings = NewService().Current.ButtonMappings;
        foreach (var action in Enum.GetValues<LineBoard.Core.Enums.KdsAction>())
            Assert.True(mappings.ContainsKey(action), $"{action} has no key mapping after save");
    }

    [Fact]
    public void QueueRail_DefaultsOn()
        => Assert.True(new KdsSettings().ShowQueueRail);

    // ── Validation and clamping ──────────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    public void ColumnCount_OutOfRange_IsRejected(int columns)
    {
        var vm = new SettingsViewModel(NewService()) { ColumnCount = columns };
        Assert.False(vm.Validate());
        Assert.NotNull(vm.Error);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(81)]
    public void ItemFontSize_OutOfRange_IsRejected(int size)
    {
        var vm = new SettingsViewModel(NewService()) { ItemFontSize = size };
        Assert.False(vm.Validate());
    }

    [Fact]
    public void Steppers_ClampInsteadOfRunningAway()
    {
        var vm = new SettingsViewModel(NewService());

        // Press-and-hold is a RepeatButton: it fires as long as a finger rests on it, so the
        // clamp is the only thing between a leaning elbow and a one-column board.
        for (int i = 0; i < 60; i++) vm.AdjustCommand.Execute("Columns-");
        Assert.True(vm.ColumnCount >= 1);
        for (int i = 0; i < 60; i++) vm.AdjustCommand.Execute("Columns+");
        Assert.True(vm.ColumnCount <= 12);

        for (int i = 0; i < 200; i++) vm.AdjustCommand.Execute("Font-");
        Assert.True(vm.ItemFontSize >= 10);
        for (int i = 0; i < 200; i++) vm.AdjustCommand.Execute("Font+");
        Assert.True(vm.ItemFontSize <= 80);

        Assert.True(vm.Validate());   // whatever the clamps produced must still be valid
    }

    // ── Section navigation (the rebuilt screen) ──────────────────────────────

    [Fact]
    public void Sections_AreMutuallyExclusive_AndDisplayIsDefault()
    {
        var vm = new SettingsViewModel(NewService());
        Assert.True(vm.IsDisplaySection);

        foreach (var (section, check) in new (string, Func<SettingsViewModel, bool>)[]
        {
            ("DISPLAY",  v => v.IsDisplaySection),
            ("BOARD",    v => v.IsBoardSection),
            ("WORKFLOW", v => v.IsWorkflowSection),
            ("INPUT",    v => v.IsInputSection),
            ("PRINTER",  v => v.IsPrinterSection),
        })
        {
            vm.SelectSectionCommand.Execute(section);
            Assert.True(check(vm), $"{section} did not become active");

            var active = new[]
            {
                vm.IsDisplaySection, vm.IsBoardSection, vm.IsWorkflowSection,
                vm.IsInputSection, vm.IsPrinterSection,
            }.Count(x => x);
            Assert.Equal(1, active);   // exactly one section visible, never zero or two
        }
    }

    [Theory]
    [InlineData("TIMING",  "BOARD")]     // timers now live with the board layout
    [InlineData("STATION", "WORKFLOW")]  // station role now lives with the workflow switches
    public void LegacySectionNames_LandOnTheirNewScreen(string legacy, string expected)
    {
        var vm = new SettingsViewModel(NewService());
        vm.SelectSectionCommand.Execute(legacy);
        Assert.Equal(expected, vm.Section);
    }

    // ── Colour fold opens by itself when a site has overridden the skin (the owner, 2026-10-02) ──

    [Fact]
    public void ColourFold_StartsOpen_OnlyWhenSavedColoursAreCustom()
    {
        var service = NewService();
        // Fresh file: factory colours, HybridExpo - nothing overridden, fold stays shut.
        Assert.False(new SettingsViewModel(service).ShowColourTuning);

        // The skin's own palette, saved back verbatim: still not an override.
        var (item, modifier, card, screen) = SettingsViewModel.DefaultPalette("Charcoal");
        service.Current.ThemePreset = "Charcoal";
        service.Current.ItemColor = item; service.Current.ModifierColor = modifier;
        service.Current.CardNormalColor = card; service.Current.ScreenBackgroundColor = screen;
        service.Save();
        Assert.False(new SettingsViewModel(NewService()).ShowColourTuning);

        // One colour changed by hand: the pickers are open the next time Settings loads.
        service.Current.ModifierColor = "#00AAFF";
        service.Save();
        Assert.True(new SettingsViewModel(NewService()).ShowColourTuning);
    }

    [Fact]
    public void IsCustomPalette_IgnoresCaseAndFactoryValues()
    {
        Assert.False(SettingsViewModel.IsCustomPalette("HybridExpo", "#101820", "#6038a0", "#f7f2e8", "#071321"));
        Assert.False(SettingsViewModel.IsCustomPalette("GreenTerminal", "#000000", "#CC0000", "#FFFFFF", "#000000"));
        Assert.True(SettingsViewModel.IsCustomPalette("HybridExpo", "#FFFFFF", "#6038A0", "#F7F2E8", "#071321"));
    }

    // Polish pass (2026-10-15): deeper modifier defaults, upgraded at read time, never written back.
    [Fact]
    public void RetiredModifierDefault_RendersTheNewOne_AndIsNotCustom()
    {
        Assert.Equal("#4B2A8C", SettingsViewModel.UpgradeModifierDefault("CleanSquare", "#6038a0"));
        Assert.Equal("#A30000", SettingsViewModel.UpgradeModifierDefault("Charcoal", "#CC0000"));
        Assert.Equal("#6038A0", SettingsViewModel.UpgradeModifierDefault("HybridExpo", "#6038A0"));   // other skins untouched
        Assert.Equal("#00AA00", SettingsViewModel.UpgradeModifierDefault("CleanSquare", "#00AA00"));  // a real pick is kept
        Assert.Equal("#2B4C9B", SettingsViewModel.UpgradeModifierDefault("Fleet", "#CC0000"));        // default skin, factory red
        Assert.Equal("#8B0000", SettingsViewModel.UpgradeModifierDefault("HighContrast", "#CC0000"));

        Assert.False(SettingsViewModel.IsCustomPalette("CleanSquare", "#101820", "#6038A0", "#F7F2E8", "#071321"));
        Assert.False(SettingsViewModel.IsCustomPalette("CleanSquare", "#101820", "#4B2A8C", "#F7F2E8", "#071321"));
        Assert.False(SettingsViewModel.IsCustomPalette("Charcoal", "#101010", "#CC0000", "#FFFFFF", "#D9D9D9"));
        Assert.True(SettingsViewModel.IsCustomPalette("CleanSquare", "#101820", "#00AA00", "#F7F2E8", "#071321"));
    }

    // CUSTOM TICKET COLOURS now repaints the card and board (2026-10-18), so "is this custom?" must
    // never be true for an untouched box - factory or installer defaults included.
    [Fact]
    public void FactoryDefaults_AreNotCustom_OnAnySkin()
    {
        var f = new KdsSettings();
        foreach (var skin in new[] { "CleanSquare", "Charcoal", "Fleet", "HybridExpo" })
            Assert.False(SettingsViewModel.IsCustomPalette(skin, f.ItemColor, f.ModifierColor, f.CardNormalColor, f.ScreenBackgroundColor));
    }

    [Fact]
    public void CustomSurface_OnlyWhenNeitherSkinNorFactory()
    {
        Assert.False(SettingsViewModel.IsCustomSurface("#ffffff", "#F7F2E8", "#FFFFFF"));   // factory
        Assert.False(SettingsViewModel.IsCustomSurface("#F7F2E8", "#F7F2E8", "#FFFFFF"));   // skin's own
        Assert.True(SettingsViewModel.IsCustomSurface("#FFF8E1", "#F7F2E8", "#FFFFFF"));
    }

    // ── Reset to defaults: two taps, never one ──────────────────────────────

    [Fact]
    public void Reset_NeedsTheSecondTap_AndOnlyTouchesTheScreen()
    {
        var service = NewService();
        service.Current.WarningMinutes = 42;                // what is on disk
        var vm = new SettingsViewModel(service) { ColumnCount = 9 };

        vm.AskResetCommand.Execute(null);                 // first tap only arms it
        Assert.True(vm.ConfirmingReset);
        Assert.Equal(42, vm.WarningMinutes);

        vm.CancelResetCommand.Execute(null);              // KEEP MY SETTINGS
        Assert.False(vm.ConfirmingReset);
        Assert.Equal(42, vm.WarningMinutes);

        vm.AskResetCommand.Execute(null);
        vm.SelectSectionCommand.Execute("BOARD");         // moving on disarms too
        Assert.False(vm.ConfirmingReset);

        vm.AskResetCommand.Execute(null);
        vm.ConfirmResetCommand.Execute(null);             // YES, RESET
        Assert.False(vm.ConfirmingReset);
        Assert.Equal(5, vm.WarningMinutes);
        Assert.Equal(4, vm.ColumnCount);
        Assert.Equal("Fleet", vm.ThemePreset);
        Assert.True(vm.Validate());

        // Nothing persisted: SAVE is still the only thing that writes.
        Assert.Equal(42, service.Current.WarningMinutes);
    }

    [Fact]
    public void UnknownSection_FallsBackToDisplay_RatherThanBlank()
    {
        var vm = new SettingsViewModel(NewService());
        vm.SelectSectionCommand.Execute("NOPE");
        Assert.True(vm.IsDisplaySection);
    }

    [Fact]
    public void QueueRailToggle_OnlyOffersItselfOnSkinsThatDrawOne()
    {
        var vm = new SettingsViewModel(NewService());

        vm.ThemePreset = "HybridExpo";      Assert.True(vm.SupportsQueueRail);
        vm.ThemePreset = "TouchWorkflow";   Assert.True(vm.SupportsQueueRail);
        vm.ThemePreset = "ClassicContrast"; Assert.False(vm.SupportsQueueRail);
        vm.ThemePreset = "DenseTerminal";   Assert.False(vm.SupportsQueueRail);
        vm.ThemePreset = "GreenTerminal";   Assert.False(vm.SupportsQueueRail);
    }

    [Fact]
    public void TouchMode_GatesTheKeyAssignments()
    {
        var vm = new SettingsViewModel(NewService());
        vm.TouchMode = true;
        Assert.False(vm.ShowKeyMappings);
        vm.TouchMode = false;
        Assert.True(vm.ShowKeyMappings);
    }

    [Fact]
    public void CancellingDoesNotWriteToDisk()
    {
        var service = NewService();
        var original = service.Current.ColumnCount;

        var vm = new SettingsViewModel(service) { ColumnCount = original + 3 };
        // No Save() — the operator hit CANCEL.

        Assert.Equal(original, new SettingsViewModel(NewService()).ColumnCount);
    }
}
