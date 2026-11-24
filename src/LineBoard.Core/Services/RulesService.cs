using System.Text.Json;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

/// <summary>
/// Loads and saves the per-site ticket-parsing RuleSet. Since 2026-10-05 the Ticket Format Tool
/// is built into the KDS (Settings > PRINTER, and the LAN admin page's /tickets), and both save
/// through <see cref="Save"/>: an atomic write, then <see cref="Current"/> swaps to a private
/// copy, so the printer listener (which reads Current per ticket) applies the new rules from the
/// next ticket with no restart.
///
/// Per-site selection is implicit, the same way KdsSettings is: each site's KDS install has its
/// own %APPDATA%/LineBoard/ folder, so "the rules.json for this site" is just "the file on this
/// machine".
///
/// A missing file is the overwhelmingly common case (no site has needed a custom RuleSet yet)
/// and must never be treated as an error: <see cref="Current"/> is simply null, and
/// EscPosParser.Parse(data, ..., rules: null) reproduces its exact hardcoded behaviour. A
/// present-but-malformed file must equally never brick ticket parsing — same fallback, logged
/// instead of silent, so a bad hand-edit shows up in kds.log rather than an unexplained board.
/// </summary>
public class RulesService : IRulesService
{
    private static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LineBoard", "rules.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _rulesPath;

    public RulesService(string? rulesPath = null)
    {
        _rulesPath = rulesPath ?? DefaultPath;
        Current = Load();
    }

    private readonly object _writeLock = new();
    private volatile RuleSet? _current;

    public RuleSet? Current { get => _current; private set => _current = value; }

    public string RulesPath => _rulesPath;

    public void Reload() => Current = Load();

    public void Save(RuleSet rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var copy = Normalize(TicketRules.Clone(rules));
        var json = JsonSerializer.Serialize(copy, JsonOptions);
        lock (_writeLock)
        {
            var dir = Path.GetDirectoryName(_rulesPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // Temp file + move: a crash or power cut mid-write leaves the old file, never half a file.
            var tmp = _rulesPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _rulesPath, overwrite: true);
            Current = copy;
        }
        DiagnosticsLog.Info("rules", $"saved {_rulesPath} (indent={copy.ModifierIndent} strips={copy.CustomStripPatterns.Count}); live from the next ticket");
    }

    public void ResetToBuiltIn()
    {
        lock (_writeLock)
        {
            if (File.Exists(_rulesPath)) File.Delete(_rulesPath);
            Current = null;
        }
        DiagnosticsLog.Info("rules", $"removed {_rulesPath}; built-in parsing from the next ticket");
    }

    private RuleSet? Load()
    {
        if (!File.Exists(_rulesPath))
            return null;   // no rules.json for this site — hardcoded defaults apply

        try
        {
            var json = File.ReadAllText(_rulesPath);
            var rules = JsonSerializer.Deserialize<RuleSet>(json, JsonOptions);
            if (rules == null)
            {
                DiagnosticsLog.Info("rules", $"{_rulesPath} deserialized to null — falling back to hardcoded parsing");
                return null;
            }
            return Normalize(rules);
        }
        catch (Exception ex)
        {
            // Malformed/partial JSON (a bad hand-edit, a half-written copy) must never brick
            // ticket parsing — log it and fall back to EscPosParser's hardcoded rules exactly
            // as if no rules.json existed.
            DiagnosticsLog.Info("rules", $"Load failed ({ex.Message}); falling back to hardcoded parsing");
            return null;
        }
    }

    // System.Text.Json REPLACES a settable field/collection when the JSON key is present, so a
    // hand-edited rules.json with e.g. "HeaderSkipKeywords": null would otherwise leave that one
    // decision point unguarded rather than falling back to the built-in default (same class of
    // bug SettingsService.Normalize guards against for ButtonMappings). EscPosParser is also
    // independently defensive against a null field here (see effHeaderSkipKeywords etc. in
    // ParseLines) — this is belt-and-suspenders so RulesService.Current is never surprising to
    // inspect directly.
    private static RuleSet Normalize(RuleSet r)
    {
        var d = new RuleSet();
        r.HeaderSkipKeywords  ??= d.HeaderSkipKeywords;
        r.FooterStartKeywords ??= d.FooterStartKeywords;
        r.CustomStripPatterns ??= d.CustomStripPatterns;
        if (string.IsNullOrWhiteSpace(r.OrderLineRegex)) r.OrderLineRegex = d.OrderLineRegex;
        if (string.IsNullOrWhiteSpace(r.ItemLineRegex))  r.ItemLineRegex  = d.ItemLineRegex;
        if (string.IsNullOrWhiteSpace(r.PriceRegex))     r.PriceRegex     = d.PriceRegex;
        return r;
    }
}
