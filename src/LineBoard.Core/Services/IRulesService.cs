using LineBoard.Core.Settings;

namespace LineBoard.Core.Services;

public interface IRulesService
{
    /// <summary>
    /// The active per-site parsing RuleSet, or null when no rules.json is present (or it could
    /// not be parsed). Null means "use EscPosParser's hardcoded defaults" — callers pass this
    /// straight through to <see cref="EscPosParser.Parse"/>, which already treats a null RuleSet
    /// as the zero-regression fallback.
    /// </summary>
    RuleSet? Current { get; }

    /// <summary>Where this site's rules.json lives (shown by the Ticket Format Tool).</summary>
    string RulesPath { get; }

    void Reload();

    /// <summary>
    /// Write <paramref name="rules"/> to rules.json and make them <see cref="Current"/> at once.
    /// The printer listener reads Current for every ticket, so the next ticket parses with them;
    /// no restart. Throws on an I/O failure (the caller shows it); Current is unchanged then.
    /// </summary>
    void Save(RuleSet rules);

    /// <summary>Delete rules.json: back to the built-in parsing, live.</summary>
    void ResetToBuiltIn();
}
