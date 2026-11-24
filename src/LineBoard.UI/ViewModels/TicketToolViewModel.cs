using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;

namespace LineBoard.UI.ViewModels;

/// <summary>One decoded ticket line in the tool's list.</summary>
public sealed class TicketLineRow
{
    public required int Index { get; init; }
    /// <summary>The line as printed, leading spaces kept (they are the modifier signal).</summary>
    public required string RawText { get; init; }
    public required string Kind { get; init; }
    public required IBrush KindBrush { get; init; }
    public required string StripText { get; init; }
}

/// <summary>
/// The built-in Ticket Format Tool (moved here from the old LineBoard.TicketTool exe, 2026-10-05).
/// Pick a captured ticket, see each decoded line labelled with what the parser did with it and
/// the order the board would get, tune the rules, SAVE. Labels and preview come from
/// <see cref="EscPosParser.Trace"/>, i.e. the listener's own parser with the edited rules, so
/// the preview is what the board will really show.
///
/// Editing starts from the site's CURRENT rules (or the built-in defaults when there is no
/// rules.json); fields the tool has no control for carry over untouched. SAVE goes through
/// <see cref="IRulesService.Save"/>, which the listener reads per ticket: live, no restart.
/// </summary>
public partial class TicketToolViewModel : ObservableObject
{
    /// <summary>Where captures are read from. The render harness points it at a scratch folder.</summary>
    public static string CaptureDir { get; set; } = PrinterListenerService.CaptureDir;

    private readonly IRulesService _rules;
    private readonly ISettingsService _settings;
    private readonly string _captureDir;
    private readonly Action _close;
    private RuleSet _base;           // what the knobs started from (fields the tool cannot edit live here)
    private string _savedJson;       // the rules in force, to tell "unsaved" from "saved"
    private byte[]? _currentBytes;
    private bool _loading;

    public TicketToolViewModel(IRulesService rules, ISettingsService settings, string captureDir, Action close)
    {
        _rules = rules;
        _settings = settings;
        _captureDir = captureDir;
        _close = close;
        _base = TicketRules.Clone(rules.Current);
        _savedJson = TicketRules.ToJson(_base);
        LoadKnobs(_base);
        RefreshFiles();
    }

    public string CaptureDirDisplay => _captureDir;
    public string RulesPathDisplay => _rules.RulesPath;
    public string RulesInUse => _rules.Current is null ? "Built-in rules (no rules.json yet)" : "This station's rules.json";

    // ── Captures ─────────────────────────────────────────────────────────────
    public ObservableCollection<CaptureInfo> CaptureFiles { get; } = new();
    [ObservableProperty] private CaptureInfo? _selectedFile;
    public bool HasNoCaptures => CaptureFiles.Count == 0;

    partial void OnSelectedFileChanged(CaptureInfo? value)
    {
        _currentBytes = value is null ? null : TicketCaptures.Read(_captureDir, value.Name);
        if (value is not null && _currentBytes is null) Status = "Could not read " + value.Name;
        if (value is not null) Pane = "LINES";   // narrow layout: picking a ticket shows its lines
        Reparse();
    }

    [RelayCommand]
    private void RefreshFiles()
    {
        var keep = SelectedFile?.Name;
        CaptureFiles.Clear();
        foreach (var c in TicketCaptures.List(_captureDir)) CaptureFiles.Add(c);
        OnPropertyChanged(nameof(HasNoCaptures));
        SelectedFile = CaptureFiles.FirstOrDefault(c => c.Name == keep) ?? CaptureFiles.FirstOrDefault();
        if (CaptureFiles.Count == 0) Status = "No captured tickets yet. Every ticket the POS prints to this KDS is kept here.";
    }

    // ── Narrow layout (kiosk, 1024 wide): one of TICKETS / LINES / PREVIEW at a time ──
    [ObservableProperty] private string _pane = "TICKETS";
    public bool IsTicketsPane => Pane == "TICKETS";
    public bool IsLinesPane => Pane == "LINES";
    public bool IsPreviewPane => Pane == "PREVIEW";
    partial void OnPaneChanged(string value)
    {
        OnPropertyChanged(nameof(IsTicketsPane));
        OnPropertyChanged(nameof(IsLinesPane));
        OnPropertyChanged(nameof(IsPreviewPane));
    }
    [RelayCommand] private void SelectPane(string? pane) { if (pane is "TICKETS" or "LINES" or "PREVIEW") Pane = pane; }

    // ── Rule knobs (every change reparses at once) ───────────────────────────
    [ObservableProperty] private int _modifierIndent;
    [ObservableProperty] private bool _stripPrices;
    [ObservableProperty] private bool _keepSectionHeaders;
    [ObservableProperty] private bool _skipEqualsLines;
    [ObservableProperty] private bool _skipSeparatorDashes;
    public ObservableCollection<string> CustomStrips { get; } = new();
    public bool HasNoStrips => CustomStrips.Count == 0;

    partial void OnModifierIndentChanged(int value) => Reparse();
    partial void OnStripPricesChanged(bool value) => Reparse();
    partial void OnKeepSectionHeadersChanged(bool value) => Reparse();
    partial void OnSkipEqualsLinesChanged(bool value) => Reparse();
    partial void OnSkipSeparatorDashesChanged(bool value) => Reparse();

    private void LoadKnobs(RuleSet r)
    {
        _loading = true;
        ModifierIndent = Math.Clamp(r.ModifierIndent, TicketRules.MinModifierIndent, TicketRules.MaxModifierIndent);
        StripPrices = r.StripPrices;
        KeepSectionHeaders = r.KeepSectionHeaders;
        SkipEqualsLines = r.SkipEqualsLines;
        SkipSeparatorDashes = r.SkipSeparatorDashes;
        CustomStrips.Clear();
        foreach (var p in r.CustomStripPatterns ?? []) CustomStrips.Add(p);
        _loading = false;
        Reparse();
    }

    /// <summary>The rules as edited: the starting rules with the tool's knobs applied.</summary>
    public RuleSet BuildRules()
    {
        var r = TicketRules.Clone(_base);
        r.ModifierIndent = ModifierIndent;
        r.StripPrices = StripPrices;
        r.KeepSectionHeaders = KeepSectionHeaders;
        r.SkipEqualsLines = SkipEqualsLines;
        r.SkipSeparatorDashes = SkipSeparatorDashes;
        r.CustomStripPatterns = CustomStrips.ToList();
        return r;
    }

    /// <summary>True when the edited rules differ from the ones in force.</summary>
    public bool HasUnsavedRules => TicketRules.ToJson(BuildRules()) != _savedJson;

    // ── Output ───────────────────────────────────────────────────────────────
    public ObservableCollection<TicketLineRow> Lines { get; } = new();
    [ObservableProperty] private TicketLineRow? _selectedLine;

    /// <summary>True when the selected line is hidden by one of the custom strip lines, so the
    /// button undoes it (the owner, 2026-10-06: "click again to undo").</summary>
    public bool SelectedLineIsStripped => FindCustomStrip(SelectedLine?.StripText) is not null;
    public string StripButtonText => SelectedLineIsStripped ? "UNSTRIP LINE" : "STRIP LINE";

    partial void OnSelectedLineChanged(TicketLineRow? value)
    {
        OnPropertyChanged(nameof(SelectedLineIsStripped));
        OnPropertyChanged(nameof(StripButtonText));
    }

    private string? FindCustomStrip(string? text) =>
        string.IsNullOrEmpty(text) ? null
            : CustomStrips.FirstOrDefault(p => p.Equals(text, StringComparison.OrdinalIgnoreCase));
    [ObservableProperty] private string _previewText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterMessage))]
    private string? _status;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FooterIsGood))]
    private bool _statusIsSaved;

    /// <summary>The footer line: the last action's result, else whether edits are unsaved.</summary>
    public string FooterMessage => Status
        ?? (HasUnsavedRules ? "Unsaved rule changes: the board still uses the saved rules until SAVE." : "");
    public bool FooterIsGood => StatusIsSaved && Status is not null;
    [ObservableProperty] private bool _confirmingClose;
    [ObservableProperty] private bool _confirmingDefaults;

    private void Reparse()
    {
        if (_loading) return;
        var keepIndex = SelectedLine?.Index;   // re-selected below so the line can be tapped again to undo
        Lines.Clear();
        if (StatusIsSaved && HasUnsavedRules) { Status = null; StatusIsSaved = false; }   // "Saved." no longer true
        OnPropertyChanged(nameof(HasUnsavedRules));
        OnPropertyChanged(nameof(FooterMessage));
        OnPropertyChanged(nameof(HasNoStrips));
        if (_currentBytes is null) { PreviewText = ""; return; }

        var trace = EscPosParser.Trace(_currentBytes, _settings.Current.TicketCompleteText, BuildRules());
        foreach (var l in trace.DisplayLines)
        {
            var raw = l.Raw.TrimEnd();
            Lines.Add(new TicketLineRow
            {
                Index = l.Index,
                RawText = raw.Length == 0 ? "·" : raw,
                Kind = l.Kind == TicketLineKind.Empty ? "" : l.Kind.ToString().ToUpperInvariant(),
                KindBrush = KindBrush(l.Kind),
                StripText = raw.Trim(),
            });
        }
        PreviewText = TicketPreview.Render(trace.Order);
        if (keepIndex is int k) SelectedLine = Lines.FirstOrDefault(l => l.Index == k);
    }

    // Fixed colours: the line list and preview sit in a dark "printout" well on every skin, so
    // these never have to be re-tuned per skin (light skins included).
    private static readonly Dictionary<TicketLineKind, IBrush> KindBrushes = new()
    {
        [TicketLineKind.Order]       = new ImmutableSolidColorBrush(Color.Parse("#7CC4FF")),
        [TicketLineKind.Item]        = new ImmutableSolidColorBrush(Color.Parse("#FFFDF5")),
        [TicketLineKind.ItemCont]    = new ImmutableSolidColorBrush(Color.Parse("#C9CDD2")),
        [TicketLineKind.Modifier]    = new ImmutableSolidColorBrush(Color.Parse("#F2A65A")),
        [TicketLineKind.Destination] = new ImmutableSolidColorBrush(Color.Parse("#8ED081")),
        [TicketLineKind.Seat]        = new ImmutableSolidColorBrush(Color.Parse("#54D6F0")),
        [TicketLineKind.Remake]      = new ImmutableSolidColorBrush(Color.Parse("#FF8A8A")),
        [TicketLineKind.Stripped]    = new ImmutableSolidColorBrush(Color.Parse("#C58AF9")),
        [TicketLineKind.Footer]      = new ImmutableSolidColorBrush(Color.Parse("#8A939C")),
    };
    private static readonly IBrush MutedBrush = new ImmutableSolidColorBrush(Color.Parse("#5F6973"));

    public static IBrush KindBrush(TicketLineKind k) => KindBrushes.TryGetValue(k, out var b) ? b : MutedBrush;

    // ── Commands ─────────────────────────────────────────────────────────────
    [RelayCommand]
    private void NudgeIndent(string? delta)
    {
        if (!int.TryParse(delta, out var d)) return;
        ModifierIndent = Math.Clamp(ModifierIndent + d, TicketRules.MinModifierIndent, TicketRules.MaxModifierIndent);
    }

    [RelayCommand]
    private void StripSelectedLine()
    {
        var t = SelectedLine?.StripText;
        if (string.IsNullOrEmpty(t)) { Status = "Tap a line in the list first, then STRIP LINE."; StatusIsSaved = false; return; }
        if (FindCustomStrip(t) is { } existing)
        {
            CustomStrips.Remove(existing);
            Status = null;
            Reparse();
            return;
        }
        var errors = new List<string>();
        var cleaned = TicketRules.CleanStripPatterns(CustomStrips.Append(t), errors);
        if (errors.Count > 0) { Status = errors[0]; StatusIsSaved = false; }
        if (cleaned.Count == CustomStrips.Count) return;   // already there (or refused)
        CustomStrips.Add(cleaned[^1]);
        Status = null;
        Reparse();
    }

    [RelayCommand]
    private void RemoveCustomStrip(string? pattern)
    {
        if (pattern is null) return;
        CustomStrips.Remove(pattern);
        Reparse();
    }

    /// <summary>SAVE: rules.json written and live from the next ticket.</summary>
    [RelayCommand]
    private void Save()
    {
        try
        {
            var rules = BuildRules();
            _rules.Save(rules);
            _base = TicketRules.Clone(rules);
            _savedJson = TicketRules.ToJson(_base);
            OnPropertyChanged(nameof(HasUnsavedRules));
            OnPropertyChanged(nameof(RulesInUse));
            ConfirmingClose = false;
            StatusIsSaved = true;
            Status = "Saved. The next ticket printed to this KDS uses these rules - no restart needed.";
        }
        catch (Exception ex)
        {
            StatusIsSaved = false;
            Status = "Could not save rules.json: " + ex.Message;
        }
    }

    /// <summary>Put the editor back to the rules in force (drops unsaved edits).</summary>
    [RelayCommand]
    private void Revert()
    {
        _base = TicketRules.Clone(_rules.Current);
        LoadKnobs(_base);
        Status = null;
    }

    [RelayCommand] private void AskDefaults() => ConfirmingDefaults = true;
    [RelayCommand] private void CancelDefaults() => ConfirmingDefaults = false;

    /// <summary>Load the built-in rules into the editor. Nothing is saved until SAVE.</summary>
    [RelayCommand]
    private void ConfirmDefaults()
    {
        ConfirmingDefaults = false;
        _base = new RuleSet();
        LoadKnobs(_base);
        StatusIsSaved = false;
        Status = "Built-in rules loaded. Check the preview, then SAVE to use them.";
    }

    // ── Close ────────────────────────────────────────────────────────────────
    [RelayCommand]
    public void RequestClose()
    {
        if (HasUnsavedRules && !ConfirmingClose) { ConfirmingClose = true; return; }
        ConfirmingClose = false;
        _close();
    }

    [RelayCommand]
    private void SaveAndClose()
    {
        Save();
        if (!HasUnsavedRules) _close();
    }

    [RelayCommand] private void KeepEditing() => ConfirmingClose = false;
    [RelayCommand] private void DiscardAndClose() { ConfirmingClose = false; _close(); }
}
