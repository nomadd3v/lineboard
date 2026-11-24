using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// ALLOW MINIMIZE (the owner, 2026-10-06). OFF must stay the default - an upgrade or a reset must
/// never quietly turn a locked kitchen kiosk into a window staff can Alt-Tab away from.
/// </summary>
public class AllowMinimizeTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"lineboard-minimize-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        try { File.Delete(_path); } catch { /* scratch */ }
    }

    [Fact]
    public void DefaultsOff()
    {
        Assert.False(new KdsSettings().AllowMinimize);
        Assert.False(new SettingsViewModel(new SettingsService(_path)).AllowMinimize);
    }

    [Fact]
    public void OldSettingsFile_WithoutTheKey_LoadsOff()
    {
        File.WriteAllText(_path, """{ "WarningMinutes": 6, "TouchMode": true }""");
        var service = new SettingsService(_path);
        Assert.Equal(6, service.Current.WarningMinutes);
        Assert.False(service.Current.AllowMinimize);
    }

    [Fact]
    public void On_SurvivesSaveAndReload()
    {
        var vm = new SettingsViewModel(new SettingsService(_path)) { AllowMinimize = true };
        Assert.True(vm.HasUnsavedChanges);
        Assert.True(vm.Validate());
        vm.Save();

        // A brand-new service reads the file from scratch: the restart path.
        var reloaded = new SettingsService(_path);
        Assert.True(reloaded.Current.AllowMinimize);
        Assert.True(new SettingsViewModel(reloaded).AllowMinimize);
    }

    [Fact]
    public void Off_SurvivesSaveAndReload()
    {
        var service = new SettingsService(_path);
        service.Current.AllowMinimize = true;
        service.Save();

        var vm = new SettingsViewModel(new SettingsService(_path));
        Assert.True(vm.AllowMinimize);
        vm.AllowMinimize = false;
        vm.Save();

        Assert.False(new SettingsService(_path).Current.AllowMinimize);
    }

    [Fact]
    public void ResetToDefaults_TurnsItOff()
    {
        var vm = new SettingsViewModel(new SettingsService(_path)) { AllowMinimize = true };
        vm.ResetDefaults();
        Assert.False(vm.AllowMinimize);
    }

    [Fact]
    public void Row_ShowsOnDesktop()
        // The test host is a desktop OS; Android and the browser board hide the row.
        => Assert.True(new SettingsViewModel(new SettingsService(_path)).ShowAllowMinimize);

    [Fact]
    public void Board_Button_FollowsTheSettingLive()
    {
        var (vm, _, settings) = CarryOverTests.NewBoard();
        int minimizes = 0;
        vm.MinimizeRequested += () => minimizes++;

        // OFF (kiosk): no button, and the command does nothing.
        Assert.False(vm.ShowMinimizeButton);
        vm.MinimizeWindowCommand.Execute(null);
        Assert.Equal(0, minimizes);

        // SAVE (or a LAN save) ends in NotifySettingsChanged: the button appears with no restart.
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        settings.Current.AllowMinimize = true;
        vm.NotifySettingsChanged();
        Assert.Contains(nameof(vm.ShowMinimizeButton), raised);
        Assert.True(vm.ShowMinimizeButton);
        vm.MinimizeWindowCommand.Execute(null);
        Assert.Equal(1, minimizes);

        settings.Current.AllowMinimize = false;
        vm.NotifySettingsChanged();
        Assert.False(vm.ShowMinimizeButton);
    }
}
