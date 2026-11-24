using Avalonia;
using LineBoard.UI.Views;

namespace LineBoard.Tests;

/// <summary>
/// Settings as a panel on wide screens (the owner, 2026-10-05: "do they have to take the whole
/// screen? hard for mouse users"). These pin which screens get the panel, and the close rule:
/// X / Esc never throw edits away silently, and the backdrop does nothing.
/// </summary>
public class SettingsPanelTests
{
    [Theory]
    [InlineData(1920, 1080, true)]
    [InlineData(2560, 1440, true)]
    [InlineData(1366, 900, true)]
    [InlineData(1280, 800, false)]    // tablet landscape
    [InlineData(1024, 768, false)]    // kiosk
    [InlineData(800, 1280, false)]    // tablet portrait
    [InlineData(1366, 768, false)]    // laptop: wide but too short for a panel
    public void Panel_only_where_there_is_room(double w, double h, bool panel)
        => Assert.Equal(panel, MainView.UsesSettingsPanel(new Size(w, h)));

    [Fact]
    public void Fresh_settings_have_no_unsaved_changes_and_view_state_does_not_count()
    {
        var (vm, _, _) = CarryOverTests.NewBoard();
        vm.OpenSettingsCommand.Execute(null);
        var s = vm.Settings!;
        Assert.False(s.HasUnsavedChanges);
        s.SelectSectionCommand.Execute("PRINTER");   // switching tabs is not an edit
        s.ShowColourTuning = !s.ShowColourTuning;
        Assert.False(s.HasUnsavedChanges);
        s.WarningMinutes++;
        Assert.True(s.HasUnsavedChanges);
        s.WarningMinutes--;
        Assert.False(s.HasUnsavedChanges);
    }

    [Fact]
    public void Close_without_changes_closes_straight_away()
    {
        var (vm, _, _) = CarryOverTests.NewBoard();
        vm.OpenSettingsCommand.Execute(null);
        vm.RequestCloseSettingsCommand.Execute(null);
        Assert.False(vm.IsSettingsOpen);
    }

    [Fact]
    public void Close_with_changes_asks_first_and_Esc_again_keeps_editing()
    {
        var (vm, _, _) = CarryOverTests.NewBoard();
        vm.OpenSettingsCommand.Execute(null);
        vm.Settings!.OverdueMinutes++;

        vm.HandleSettingsEscape();                       // Esc #1: ask, don't close
        Assert.True(vm.IsSettingsOpen);
        Assert.True(vm.Settings!.ConfirmingDiscard);
        Assert.False(vm.Settings.ShowNormalFooter);

        vm.HandleSettingsEscape();                       // Esc #2: keep editing
        Assert.True(vm.IsSettingsOpen);
        Assert.False(vm.Settings!.ConfirmingDiscard);
        Assert.True(vm.Settings.HasUnsavedChanges);      // the edit survived
    }

    [Fact]
    public void Discard_closes_and_drops_the_edit()
    {
        var (vm, _, settings) = CarryOverTests.NewBoard();
        var before = settings.Current.OverdueMinutes;
        vm.OpenSettingsCommand.Execute(null);
        vm.Settings!.OverdueMinutes++;
        vm.RequestCloseSettingsCommand.Execute(null);
        Assert.True(vm.IsSettingsOpen);
        vm.CancelSettingsCommand.Execute(null);          // DISCARD
        Assert.False(vm.IsSettingsOpen);
        Assert.Equal(before, settings.Current.OverdueMinutes);
    }

    [Fact]
    public void Save_from_the_discard_strip_keeps_the_edit()
    {
        var (vm, _, settings) = CarryOverTests.NewBoard();
        vm.OpenSettingsCommand.Execute(null);
        var want = vm.Settings!.OverdueMinutes + 1;
        vm.Settings.OverdueMinutes = want;
        vm.RequestCloseSettingsCommand.Execute(null);
        vm.SaveSettingsCommand.Execute(null);
        Assert.False(vm.IsSettingsOpen);
        Assert.Equal(want, settings.Current.OverdueMinutes);
    }

    [Fact]
    public void Esc_first_dismisses_an_armed_reset()
    {
        var (vm, _, _) = CarryOverTests.NewBoard();
        vm.OpenSettingsCommand.Execute(null);
        vm.Settings!.AskResetCommand.Execute(null);
        vm.HandleSettingsEscape();
        Assert.True(vm.IsSettingsOpen);
        Assert.False(vm.Settings!.ConfirmingReset);
    }
}
