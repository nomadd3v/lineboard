using System.Text.Json;
using System.Text.Json.Serialization;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

public class SettingsService : ISettingsService
{
    private static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LineBoard", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;

    public SettingsService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? DefaultPath;
        Current = Load();
    }

    public KdsSettings Current { get; private set; }

    private readonly object _ioLock = new();

    public void Save()
    {
        lock (_ioLock)   // UI thread and the LAN web-settings thread can both save; serialize them
        {
            try
            {
                var dir = Path.GetDirectoryName(_settingsPath)!;
                Directory.CreateDirectory(dir);
                // Atomic write: serialize to a temp file, then replace. A power-loss/kill mid-write
                // would otherwise truncate settings.json and the next start would silently reset ALL
                // customer config to defaults. Keep the prior good file as .bak for recovery.
                var tmp = _settingsPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOptions));
                if (File.Exists(_settingsPath))
                    File.Replace(tmp, _settingsPath, _settingsPath + ".bak");
                else
                    File.Move(tmp, _settingsPath);
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Info("settings", $"Save failed: {ex.Message}");   // never throw into the UI
            }
        }
    }

    public void Reload() => Current = Load();

    private KdsSettings Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(_settingsPath))
                return Normalize(new KdsSettings());

            try
            {
                var json = File.ReadAllText(_settingsPath);
                return Normalize(JsonSerializer.Deserialize<KdsSettings>(json, JsonOptions) ?? new KdsSettings());
            }
            catch (Exception ex)
            {
                // Corrupt/partial JSON must not brick startup, but the silent reset-to-defaults was
                // undiagnosable in the field — log it, and try the atomic-write backup before defaults.
                DiagnosticsLog.Info("settings", $"Load failed ({ex.Message}); trying backup then defaults");
                try
                {
                    var bak = _settingsPath + ".bak";
                    if (File.Exists(bak))
                        return Normalize(JsonSerializer.Deserialize<KdsSettings>(File.ReadAllText(bak), JsonOptions) ?? new KdsSettings());
                }
                catch { /* fall through to defaults */ }
                return Normalize(new KdsSettings());
            }
        }
    }

    // Repair a loaded settings object so it can never leave the kiosk in an unusable state.
    // System.Text.Json REPLACES a settable collection when the JSON key is present, so a
    // partial or empty "ButtonMappings" would leave actions with NO key binding (an empty map
    // = a dead keyboard/bump-bar on a kiosk driven entirely by keys). Merge in the default
    // binding for any action the file didn't specify.
    // Repair anything a hand-edited or corrupted settings.json could carry. Only ButtonMappings was
    // guarded before, so a bad PrinterListenAddress killed the listener silently and out-of-range
    // numbers reached the view models raw. A kiosk must boot to a working board from ANY file.
    private static KdsSettings Normalize(KdsSettings s)
    {
        s.ButtonMappings ??= new();
        foreach (var (action, key) in KdsSettings.DefaultMappings())
            s.ButtonMappings.TryAdd(action, key);

        var d = new KdsSettings();   // shipping defaults, used to replace anything unusable

        if (string.IsNullOrWhiteSpace(s.PrinterListenAddress)
            || !System.Net.IPAddress.TryParse(s.PrinterListenAddress, out _))
        {
            DiagnosticsLog.Info("settings", $"PrinterListenAddress '{s.PrinterListenAddress}' invalid; using {d.PrinterListenAddress}");
            s.PrinterListenAddress = d.PrinterListenAddress;
        }
        if (s.PrinterPort is < 1 or > 65535)
        {
            DiagnosticsLog.Info("settings", $"PrinterPort {s.PrinterPort} out of range; using {d.PrinterPort}");
            s.PrinterPort = d.PrinterPort;
        }
        if (s.WebSettingsPort is < 1 or > 65535) s.WebSettingsPort = d.WebSettingsPort;

        s.ColumnCount    = Math.Clamp(s.ColumnCount,    1, 12);
        s.ItemFontSize   = Math.Clamp(s.ItemFontSize,   8, 96);
        s.WarningMinutes = Math.Clamp(s.WarningMinutes, 0, 24 * 60);
        s.OverdueMinutes = Math.Clamp(s.OverdueMinutes, 0, 24 * 60);
        s.DuplicateWindowSeconds = Math.Clamp(s.DuplicateWindowSeconds, 0, 60 * 60);
        if (s.AutoBumpSeconds < 0) s.AutoBumpSeconds = 0;
        if (s.PosFeed is null) s.PosFeed = d.PosFeed;
        else if (s.PosFeed.PollSeconds < 1) s.PosFeed.PollSeconds = d.PosFeed.PollSeconds;

        return s;
    }
}
