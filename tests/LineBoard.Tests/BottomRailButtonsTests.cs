using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// BOTTOM BUTTONS (the owner, 2026-10-16: "a toggle that swaps the top row for some big touch
/// target buttons on bottom rail"). OFF is the default so every skin keeps its own rails.
/// </summary>
public class BottomRailButtonsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lineboard-bottomrail-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { /* scratch */ }
    }

    [Fact]
    public void DefaultsOff()
    {
        Assert.False(new KdsSettings().BottomRailButtons);
        Assert.False(new SettingsViewModel(new SettingsService(_path)).BottomRailButtons);
    }

    [Fact]
    public void On_SurvivesSaveAndReload_AndResetClearsIt()
    {
        var vm = new SettingsViewModel(new SettingsService(_path)) { BottomRailButtons = true };
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.Validate());
        vm.Save();

        var reloaded = new SettingsService(_path);
        Assert.True(reloaded.Current.BottomRailButtons);
        var vm2 = new SettingsViewModel(reloaded);
        Assert.True(vm2.BottomRailButtons);
        vm2.ResetDefaults();
        Assert.False(vm2.BottomRailButtons);
    }

    [Fact]
    public void BoardFlags_FollowTheSetting()
    {
        var (board, _, service) = CarryOverTests.NewBoard();
        Assert.False(board.BottomRailButtons);
        Assert.True(board.SkinRailsVisible);
        service.Current.BottomRailButtons = true;
        service.Save();
        Assert.True(board.BottomRailButtons);
        Assert.False(board.SkinRailsVisible);
    }
}
