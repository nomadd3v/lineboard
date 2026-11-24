using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using LineBoard.Core.Layout;
using LineBoard.Core.Models;
using LineBoard.Core.ViewModels;
using LineBoard.UI.Controls;

namespace LineBoard.UI.Layout;

/// <summary>
/// Measure a NEW lean ticket with a TextLayout before any card
/// exists for it, so the carry-over planner can split it on its first appearance instead of
/// rendering the whole ticket once (a 60-line ticket = ~240 controls = 0.4-0.6 s on a low-end TV box) just
/// so the measure walk could read it. Everything the layout depends on is OBSERVED from a real
/// lean line of the current epoch - typeface, the line's wrap width, the per-line chrome - and the
/// card chrome comes from a real full reading, so a synthesized measure matches the rendered one
/// to the pixel for the same text; the walk still merges the real reading over it later.
/// </summary>
public sealed class LeanPreMeasure
{
    private Typeface _typeface;
    private double _lineWidth, _itemSize, _modSize, _lineChrome;
    private double _pendingWidth;          // widest line seen in the walk now in progress
    private bool _lineSeen, _pendingSeen;
    private TicketMeasure? _chrome;
    public string Epoch { get; private set; } = "";
    public bool Ready => _lineSeen && _chrome is not null;
    public int Synthesized { get; private set; }

    /// <summary>
    /// A realized lean line and its container (the Border with the line's margin + padding).
    /// Line widths differ across cards: a whole ticket that overflows shows a scrollbar (11 px
    /// narrower) until the plan splits it, and a part never does. The width that matters is the
    /// WIDEST - what a part gets - otherwise every long ticket measured 2 rows tall and the real
    /// walk re-planned it a frame later (a 0.48 s burst this pre-measure avoids).
    /// </summary>
    public void ObserveLine(LeanItemBlock block, Control container)
    {
        if (block.Bounds.Width <= 0) return;
        if (!_pendingSeen || block.Bounds.Width > _pendingWidth)
        {
            _pendingWidth = block.Bounds.Width;
            _typeface = new Typeface(block.FontFamily, block.FontStyle, FontWeight.Bold);
            _itemSize = block.FontSize;
            _modSize = block.ModifierFontSize;
            _lineChrome = Math.Max(0, container.DesiredSize.Height - block.DesiredSize.Height);
        }
        _pendingSeen = true;
    }

    /// <summary>End of a walk: adopt what it saw. A new epoch replaces the geometry; the same epoch keeps the widest line.</summary>
    public void Commit(string epoch, TicketMeasure? chrome)
    {
        if (epoch != Epoch) { Epoch = epoch; _lineSeen = false; _chrome = null; _lineWidth = 0; }
        if (_pendingSeen && (!_lineSeen || _pendingWidth > _lineWidth)) { _lineWidth = _pendingWidth; _lineSeen = true; }
        if (chrome is not null) _chrome = chrome;
        _pendingSeen = false;
    }

    /// <summary>The text height of one lean line as the block would lay it out (no line chrome).</summary>
    public double LineTextHeight(ItemLineViewModel line) => LineTextHeight(line, _lineWidth);
    /// <summary>Lays out the line's text (seat header, quantity + name, tick, modifiers) with a TextLayout wrapped at <paramref name="maxWidth"/>, mirroring LeanItemBlock's runs, and returns its height.</summary>
    public double LineTextHeight(ItemLineViewModel line, double maxWidth)
    {
        var overrides = new List<ValueSpan<TextRunProperties>>();
        var sb = new System.Text.StringBuilder();
        var seatProps = new GenericTextRunProperties(_typeface, 12);
        var modProps = new GenericTextRunProperties(new Typeface(_typeface.FontFamily, _typeface.Style, FontWeight.Normal), _modSize);
        var modBoldProps = new GenericTextRunProperties(_typeface, _modSize);
        // Mirror LeanItemBlock.Rebuild: seat header line, "qty  name", then one "\n      modifier" per row.
        if (line.ShowSeatHeader)
        {
            var seat = line.SeatHeader + "\n";
            overrides.Add(new ValueSpan<TextRunProperties>(0, seat.Length, seatProps));
            sb.Append(seat);
        }
        sb.Append(line.Item.Quantity).Append("  ").Append(line.NameDisplay);
        if (line.IsKitchenDone || line.IsExpoVerified) sb.Append("  \u2713");
        // Same run coalescing as LeanItemBlock.Rebuild (see LeanItemBlock): one span per stretch of equal-looking modifiers.
        int spanStart = -1; bool spanBold = false;
        foreach (var m in line.Modifiers)
        {
            bool bold = m.IsAllergen;
            if (spanStart >= 0 && bold != spanBold)
            {
                overrides.Add(new ValueSpan<TextRunProperties>(spanStart, sb.Length - spanStart, spanBold ? modBoldProps : modProps));
                spanStart = -1;
            }
            if (spanStart < 0) { spanStart = sb.Length; spanBold = bold; }
            sb.Append("\n      ").Append(m.Text);
            if (m.IsKitchenDone || m.IsExpoVerified) sb.Append(" \u2713");
        }
        if (spanStart >= 0) overrides.Add(new ValueSpan<TextRunProperties>(spanStart, sb.Length - spanStart, spanBold ? modBoldProps : modProps));
        using var layout = new TextLayout(sb.ToString(), _typeface, _itemSize, null,
            textWrapping: TextWrapping.Wrap, maxWidth: maxWidth, textStyleOverrides: overrides.ToArray());
        return layout.Height;
    }

    /// <summary>Diagnostics: a realized line's real block height against the synthesized one.</summary>
    public (double Real, double Synth, double Width, string Text) Compare(LeanItemBlock block, ItemLineViewModel line)
    {
        // Compared at the block's OWN width: this validates the text model; the width policy (widest
        // line of the epoch) is a separate, deliberate choice.
        double real = block.DesiredSize.Height, synth = LineTextHeight(line, block.Bounds.Width);
        string text = line.Item.Quantity + "  " + line.NameDisplay;
        if (Math.Abs(real - Math.Ceiling(synth)) > 0.5)
            for (double w = block.Bounds.Width; w < block.Bounds.Width + 80; w += 1)
                if (Math.Abs(real - Math.Ceiling(LineTextHeight(line, w))) <= 0.5) { text += $" [fits at w={w:0}, probe w={_lineWidth:0}, block desired w={block.DesiredSize.Width:0}]"; break; }
        return (real, synth, block.Bounds.Width, text);
    }

    /// <summary>
    /// Synthesizes a card measurement for an order that has no realized card yet: each line's text
    /// height plus the observed per-line chrome, with the card chrome copied from the last real
    /// reading. Returns null until a lean line and a full reading have been observed.
    /// </summary>
    public TicketMeasure? Measure(KdsOrder order)
    {
        if (!Ready) return null;
        var card = new OrderCardViewModel(order);
        var items = new List<ItemMeasure>(card.AllItems.Count);
        foreach (var line in card.AllItems)
            items.Add(new ItemMeasure
            {
                Head = Math.Ceiling(LineTextHeight(line)) + _lineChrome,
                ModifierCount = line.Item.ModifierList.Length,
            });
        Synthesized++;
        return new TicketMeasure
        {
            HeadChrome = _chrome!.HeadChrome,
            ContHeadChrome = _chrome.ContHeadChrome,
            ListChrome = _chrome.ListChrome,
            Footer = _chrome.Footer,
            BottomChrome = _chrome.BottomChrome,
            Items = items,
        };
    }
}
