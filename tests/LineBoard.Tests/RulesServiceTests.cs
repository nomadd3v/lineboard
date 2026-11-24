using LineBoard.Core.Services;

namespace LineBoard.Tests;

/// <summary>
/// RulesService loads the RuleSet the Ticket Format Tool saves (built into the KDS since
/// 2026-10-05; its Save() is covered in TicketFormatTests).
///
/// The one behaviour that matters most here: a missing or malformed rules.json must NEVER brick
/// ticket parsing. Current simply comes back null in both cases, which EscPosParser.Parse
/// already treats as "use the hardcoded rules" — see RuleSetParityTests for the parser side of
/// that guarantee.
/// </summary>
public class RulesServiceTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), $"lineboard-rules-test-{Guid.NewGuid()}.json");

    public void Dispose()
    {
        if (File.Exists(_tempPath))
            File.Delete(_tempPath);
    }

    [Fact]
    public void CurrentIsNull_WhenFileAbsent()
    {
        var svc = new RulesService(_tempPath);
        Assert.Null(svc.Current);
    }

    [Fact]
    public void CurrentIsNull_OnMalformedJson_NeverThrows()
    {
        File.WriteAllText(_tempPath, "not valid json {{{");
        var svc = new RulesService(_tempPath);   // must not throw
        Assert.Null(svc.Current);
    }

    [Fact]
    public void CurrentIsNull_OnJsonNullLiteral()
    {
        File.WriteAllText(_tempPath, "null");
        var svc = new RulesService(_tempPath);
        Assert.Null(svc.Current);
    }

    [Fact]
    public void CurrentIsNull_OnEmptyFile()
    {
        File.WriteAllText(_tempPath, "");
        var svc = new RulesService(_tempPath);
        Assert.Null(svc.Current);
    }

    [Fact]
    public void LoadsExportedRuleSet_ExactlyAsTheToolWritesIt()
    {
        // The six fields the Ticket Format Tool lets a technician edit (TicketToolViewModel.BuildRules).
        File.WriteAllText(_tempPath, """
            {
              "ModifierIndent": 5,
              "StripPrices": false,
              "KeepSectionHeaders": false,
              "SkipEqualsLines": false,
              "SkipSeparatorDashes": false,
              "CustomStripPatterns": ["Table Ready", "VOID"]
            }
            """);

        var svc = new RulesService(_tempPath);

        Assert.NotNull(svc.Current);
        Assert.Equal(5, svc.Current!.ModifierIndent);
        Assert.False(svc.Current.StripPrices);
        Assert.False(svc.Current.KeepSectionHeaders);
        Assert.False(svc.Current.SkipEqualsLines);
        Assert.False(svc.Current.SkipSeparatorDashes);
        Assert.Equal(["Table Ready", "VOID"], svc.Current.CustomStripPatterns);

        // Fields the JSON didn't mention keep RuleSet's own class defaults — which mirror
        // EscPosParser's hardcoded behaviour exactly (see RuleSet.cs remarks + RuleSetParityTests).
        Assert.Equal("KDS", svc.Current.HeaderSkipKeywords[0]);
        Assert.Contains("Enviado:", svc.Current.FooterStartKeywords);
    }

    [Fact]
    public void Reload_PicksUpAFileThatAppearedAfterConstruction()
    {
        var svc = new RulesService(_tempPath);
        Assert.Null(svc.Current);

        File.WriteAllText(_tempPath, """{ "ModifierIndent": 7 }""");
        svc.Reload();

        Assert.NotNull(svc.Current);
        Assert.Equal(7, svc.Current!.ModifierIndent);
    }

    [Fact]
    public void NullListFields_AreNormalizedToDefaults_NotLeftNull()
    {
        // A hand-edited rules.json can null out a list explicitly; System.Text.Json REPLACES the
        // collection in that case (same class of bug SettingsService.Normalize guards against
        // for ButtonMappings) — this must not leave a decision point unguarded.
        File.WriteAllText(_tempPath, """
            {
              "HeaderSkipKeywords": null,
              "FooterStartKeywords": null,
              "CustomStripPatterns": null,
              "OrderLineRegex": "",
              "ItemLineRegex": null
            }
            """);

        var svc = new RulesService(_tempPath);

        Assert.NotNull(svc.Current);
        Assert.NotNull(svc.Current!.HeaderSkipKeywords);
        Assert.NotNull(svc.Current.FooterStartKeywords);
        Assert.NotNull(svc.Current.CustomStripPatterns);
        Assert.False(string.IsNullOrWhiteSpace(svc.Current.OrderLineRegex));
        Assert.False(string.IsNullOrWhiteSpace(svc.Current.ItemLineRegex));
    }
}
