using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using LineBoard.Core.ViewModels;

namespace LineBoard.UI.Controls;

/// <summary>
/// One ticket line (item + its modifiers) as a single TextBlock of inline runs, for the lean card
/// used on low-end heads (low-end Android TV box / low-end tablet). The skin template renders the same line as ~5 controls
/// per modifier (Button, Grid, TextBlock, two tick Paths); on a low-end TV box each control costs ~2 ms to
/// create and style, so a 6-item ticket took ~800 ms to appear. This block costs ~5 ms. Colours
/// follow the Clean Square rules: item bold in ItemBrush, done lines slate + strikethrough + tick,
/// modifiers in ModifierBrush (section dividers "--- x ---" in HeaderBrush), allergens bold on the
/// allergen highlight until touched. Modifier taps are not separate here: a tap hits the item.
/// </summary>
public class LeanItemBlock : TextBlock
{
    public static readonly StyledProperty<IBrush?> ItemBrushProperty     = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(ItemBrush));
    public static readonly StyledProperty<IBrush?> ModifierBrushProperty = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(ModifierBrush));
    public static readonly StyledProperty<IBrush?> DoneBrushProperty     = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(DoneBrush));
    public static readonly StyledProperty<IBrush?> HeaderBrushProperty   = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(HeaderBrush));
    public static readonly StyledProperty<IBrush?> AllergenBrushProperty = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(AllergenBrush));
    public static readonly StyledProperty<IBrush?> SeatBrushProperty     = AvaloniaProperty.Register<LeanItemBlock, IBrush?>(nameof(SeatBrush));
    public static readonly StyledProperty<double>  ModifierFontSizeProperty = AvaloniaProperty.Register<LeanItemBlock, double>(nameof(ModifierFontSize), 17);

    public IBrush? ItemBrush     { get => GetValue(ItemBrushProperty);     set => SetValue(ItemBrushProperty, value); }
    public IBrush? ModifierBrush { get => GetValue(ModifierBrushProperty); set => SetValue(ModifierBrushProperty, value); }
    public IBrush? DoneBrush     { get => GetValue(DoneBrushProperty);     set => SetValue(DoneBrushProperty, value); }
    public IBrush? HeaderBrush   { get => GetValue(HeaderBrushProperty);   set => SetValue(HeaderBrushProperty, value); }
    public IBrush? AllergenBrush { get => GetValue(AllergenBrushProperty); set => SetValue(AllergenBrushProperty, value); }
    public IBrush? SeatBrush     { get => GetValue(SeatBrushProperty);     set => SetValue(SeatBrushProperty, value); }
    public double  ModifierFontSize { get => GetValue(ModifierFontSizeProperty); set => SetValue(ModifierFontSizeProperty, value); }

    private ItemLineViewModel? _line;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Unhook();
        _line = DataContext as ItemLineViewModel;
        if (_line is not null)
        {
            _line.PropertyChanged += OnLineChanged;
            foreach (var m in _line.Modifiers) m.PropertyChanged += OnLineChanged;
        }
        MarkDirty();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemBrushProperty || change.Property == ModifierBrushProperty || change.Property == DoneBrushProperty
            || change.Property == HeaderBrushProperty || change.Property == AllergenBrushProperty || change.Property == SeatBrushProperty
            || change.Property == ModifierFontSizeProperty || change.Property == FontSizeProperty)
            MarkDirty();
    }

    // Rebuilds are coalesced into the next measure: a line's Refresh() raises 5 events plus 4 per
    // modifier, and the template sets 8 properties while a card is built - rebuilding the runs on
    // each one made a D-pad press cost 0.5-1.4 s on a low-end TV box (one ticket, every part, every line).
    private bool _dirty = true;

    private void MarkDirty()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_dirty) Rebuild();
        return base.MeasureOverride(availableSize);
    }

    private void Unhook()
    {
        if (_line is null) return;
        _line.PropertyChanged -= OnLineChanged;
        foreach (var m in _line.Modifiers) m.PropertyChanged -= OnLineChanged;
    }

    private void OnLineChanged(object? sender, PropertyChangedEventArgs e) => MarkDirty();

    private void Rebuild()
    {
        _dirty = false;
        var inlines = Inlines ??= new InlineCollection();
        inlines.Clear();
        if (_line is null) return;
        var line = _line;

        if (line.ShowSeatHeader)
            inlines.Add(new Run(line.SeatHeader + "\n") { Foreground = SeatBrush, FontSize = 12, FontWeight = FontWeight.Bold });

        bool itemDone = line.IsKitchenDone || line.IsExpoVerified;
        var itemBrush = itemDone ? DoneBrush ?? ItemBrush : ItemBrush;
        inlines.Add(new Run(line.Item.Quantity + "  ") { Foreground = itemBrush, FontWeight = FontWeight.Bold });
        inlines.Add(new Run(line.NameDisplay)
        {
            Foreground = itemBrush, FontWeight = FontWeight.Bold,
            TextDecorations = itemDone ? Avalonia.Media.TextDecorations.Strikethrough : null,
        });
        if (itemDone) inlines.Add(new Run("  ✓") { Foreground = itemBrush, FontWeight = FontWeight.Bold });

        // Consecutive modifiers with the same look share ONE Run.
        // Text shaping is per run, and a run costs ~3-5 ms on a low-end TV box; a 10-modifier item was 10+
        // runs, so a long ticket's first measure was ~0.4 s. Most modifiers are plain, so this is
        // usually one run per item block.
        IBrush? runBrush = null; double runSize = 0; FontWeight runWeight = FontWeight.Normal; IBrush? runBg = null; bool runStrike = false;
        var pending = new System.Text.StringBuilder();
        void Flush()
        {
            if (pending.Length == 0) return;
            inlines.Add(new Run(pending.ToString())
            {
                Foreground = runBrush, FontSize = runSize, FontWeight = runWeight, Background = runBg,
                TextDecorations = runStrike ? Avalonia.Media.TextDecorations.Strikethrough : null,
            });
            pending.Clear();
        }
        foreach (var m in line.Modifiers)
        {
            bool done = m.IsKitchenDone || m.IsExpoVerified;
            var t = m.Text?.Trim() ?? "";
            bool divider = t.Length > 2 && t[0] == '-' && t[^1] == '-';
            var brush = divider ? HeaderBrush ?? ModifierBrush : done ? DoneBrush ?? ModifierBrush : ModifierBrush;
            var weight = m.IsAllergen ? FontWeight.Bold : FontWeight.Normal;
            var bg = m.IsAllergen && !done ? AllergenBrush : null;
            if (pending.Length > 0 && !(ReferenceEquals(brush, runBrush) && weight == runWeight && ReferenceEquals(bg, runBg) && done == runStrike))
                Flush();
            runBrush = brush; runSize = ModifierFontSize; runWeight = weight; runBg = bg; runStrike = done;
            pending.Append("\n      ").Append(m.Text);
            if (done) pending.Append(" \u2713");
        }
        Flush();
    }
}
