using LineBoard.Core.Enums;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), $"lineboard-test-{Guid.NewGuid()}.json");

    public void Dispose()
    {
        if (File.Exists(_tempPath))
            File.Delete(_tempPath);
    }

    [Fact]
    public void DefaultMappings_ContainsAllActions()
    {
        var mappings = KdsSettings.DefaultMappings();
        var allActions = Enum.GetValues<KdsAction>();

        foreach (var action in allActions)
            Assert.True(mappings.ContainsKey(action), $"Missing default mapping for {action}");
    }

    [Fact]
    public void DefaultSettings_HasExpectedValues()
    {
        var settings = new KdsSettings();

        Assert.Equal(CounterMode.AllDay, settings.Counter1Mode);
        Assert.Equal(CounterMode.AllItems, settings.Counter2Mode);
        Assert.Equal(5, settings.WarningMinutes);
        Assert.Equal(10, settings.OverdueMinutes);
        Assert.Equal(9100, settings.PrinterPort);
        Assert.Equal("0.0.0.0", settings.PrinterListenAddress);
        Assert.Null(settings.ShiftResetTime);
        Assert.Equal("Fleet", settings.ThemePreset);
        Assert.True(settings.TouchMode);
        Assert.Equal("Kitchen", settings.StationRole);
        Assert.Equal("OldestLeft", settings.OrderDirection);
    }

    [Fact]
    public void SettingsService_ReturnsDefaults_WhenFileAbsent()
    {
        var svc = new SettingsService(_tempPath);

        Assert.Equal(9100, svc.Current.PrinterPort);
        Assert.Equal(CounterMode.AllDay, svc.Current.Counter1Mode);
    }

    [Fact]
    public void SettingsService_RoundTrips_Settings()
    {
        var svc = new SettingsService(_tempPath);
        svc.Current.PrinterPort = 9200;
        svc.Current.Counter1Mode = CounterMode.Completed;
        svc.Current.ButtonMappings[KdsAction.Bump] = "F1";
        svc.Current.ThemePreset = "DarkKitchen";
        svc.Current.TouchMode = false;
        svc.Current.StationRole = "Expo";
        svc.Current.OrderDirection = "OldestRight";
        svc.Save();

        svc.Reload();

        Assert.Equal(9200, svc.Current.PrinterPort);
        Assert.Equal(CounterMode.Completed, svc.Current.Counter1Mode);
        Assert.Equal("F1", svc.Current.ButtonMappings[KdsAction.Bump]);
        Assert.Equal("DarkKitchen", svc.Current.ThemePreset);
        Assert.False(svc.Current.TouchMode);
        Assert.Equal("Expo", svc.Current.StationRole);
        Assert.Equal("OldestRight", svc.Current.OrderDirection);
    }

    [Fact]
    public void SettingsService_ReturnsDefaults_OnCorruptFile()
    {
        File.WriteAllText(_tempPath, "not valid json {{{");
        var svc = new SettingsService(_tempPath);

        Assert.Equal(9100, svc.Current.PrinterPort);
    }
}
