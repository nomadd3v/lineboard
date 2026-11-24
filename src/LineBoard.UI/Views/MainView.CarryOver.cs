using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Services;
using LineBoard.Core.ViewModels;
using LineBoard.UI.Input;
using LineBoard.UI.ViewModels;

namespace LineBoard.UI.Views;

// Long-ticket carry-over: measures what the skin actually rendered and feeds it back to the page planner.
public partial class MainView
{
    // ══════════════════════════════════════════════════════════════════════════════════
    // LONG TICKETS: CARRY OVER - measure what was actually rendered, hand it to the plan.
    //
    // The split is decided in Core (TicketSplitter / BoardPagePlanner) from REAL rendered heights:
    // each dish block (qty + wrapped name + modifier rows + gap), the band above the list, the
    // list padding, the footer and the card's bottom inset - read straight off the skin's own
    // template, so a skin's fonts, wrapping width and paddings are what decide, never an
    // estimate. A new ticket renders whole for one layout pass, is measured, and the board
    // re-plans; the next measurement reproduces the same numbers, so it settles.
    //
    // Cost per pass (it runs after layout passes, coalesced, at Background priority): a direct
    // walk card Border -> Grid rows -> realised line containers; modifier rows are descended into
    // only for a dish that is already cut or taller than 40% of the pane. No visual-tree search.
    // ══════════════════════════════════════════════════════════════════════════════════
    private bool _carryMeasurePending;

    // Only re-measure when something that decides the plan may have moved: the cards (plan
    // signature), the board size, or the text/skin settings - plus a 10 s backstop for changes
    // none of those see (e.g. an order's lines edited in place). Every per-second timer tick
    // re-laid the board and re-ran the walk over every card; on a low-end tablet that was a steady
    // ~19% UI-thread CPU on an idle board.
    // PERF INSTRUMENTATION: where does a board change spend its time on a low-end TV box?
    //  • RebuildFrom (VM) = collection work; the new cards' trees are built in the layout pass.
    //  • "layout after rebuild" = rebuild end -> the Loaded-priority job after the next layout pass,
    //    i.e. template materialisation + styling + measure of the new cards (logged when >= 50 ms).
    //  • "carry walk" = the carry-over measure walk when it runs.
    //  • latency ... rendered= (above) = everything up to the compositor.
    // Found with these: a skin card costs ~800 ms to first-measure on a low-end TV box (~300 controls at
    // ~2 ms each), a LeanItemBlock card ~60 ms - hence RenderBudget.LeanCards.
    private void OnBoardRebuilt()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Dispatcher.UIThread.Post(() =>
        {
            if (sw.ElapsedMilliseconds >= 50)
                DiagnosticsLog.Info("perf", $"layout after rebuild {sw.ElapsedMilliseconds}ms");
        }, DispatcherPriority.Loaded);
    }

    private string _lastMeasureKey = "";
    private long _lastMeasureAt;

    private void OnBoardLayoutUpdated(object? sender, EventArgs e)
    {
        if (_carryMeasurePending) return;
        if (DataContext is not KdsViewModel { IsCarryOver: true } vm) return;
        var key = string.Join("|", vm.CarryPlanSignature, Math.Round(Bounds.Width), Math.Round(Bounds.Height),
            vm.ThemePreset, vm.ItemFontSize, vm.ModifierFontSize, vm.UiScale, vm.IsColumnFlow);
        long now = Environment.TickCount64;
        if (key == _lastMeasureKey && now - _lastMeasureAt < 10_000) return;
        _lastMeasureKey = key;
        _lastMeasureAt = now;
        _carryMeasurePending = true;
        Dispatcher.UIThread.Post(() =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            MeasureCarryOver();
            DiagnosticsLog.Info("perf", $"carry walk {sw.ElapsedMilliseconds}ms");
        }, DispatcherPriority.Background);
    }

    /// <summary>Measure the board and report it. Returns true when the plan changed (the render harness loops on it).</summary>
    public bool MeasureCarryOver()
    {
        _carryMeasurePending = false;
        if (DataContext is not KdsViewModel vm || !vm.IsCarryOver) return false;

        bool columnFlow = vm.IsColumnFlow;
        var queue  = this.FindControl<ItemsControl>(columnFlow ? "OrdersColumnItems" : "OrdersItems");
        var scroll = this.FindControl<ScrollViewer>(columnFlow ? "OrdersColumnScroll" : "OrdersScroll");
        var pinned = this.FindControl<ItemsControl>("PinnedItems");
        if (queue is null || scroll is null || !scroll.IsVisible) return false;

        // The height a card may take: the column pane is pinned to the board height; the rows
        // pane scrolls, so a card must fit its viewport.
        double paneHeight = columnFlow ? queue.Bounds.Height : scroll.Viewport.Height;
        if (paneHeight <= 0) return false;
        double pinnedHeight = pinned is { Bounds.Height: > 0 } ? pinned.Bounds.Height : paneHeight;

        var readings = new Dictionary<Guid, TicketReading>();
        double slotWidth = 0;
        var probe = RenderBudget.LeanCards ? _leanProbe : null;
        ReadPane(queue, paneHeight, readings, ref slotWidth, probe);
        if (pinned is not null) ReadPane(pinned, pinnedHeight, readings, ref slotWidth, probe);
        if (slotWidth <= 0) return false;

        double viewWidth = scroll.Viewport.Width > 0 ? scroll.Viewport.Width : scroll.Bounds.Width;
        int perPage = Math.Max(1, (int)Math.Floor((viewWidth + 1) / slotWidth));
        var epoch = string.Join("|", vm.ThemePreset, Math.Round(slotWidth), vm.ItemFontSize,
            vm.ModifierFontSize, vm.UiScale.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), columnFlow);

        var measures = new Dictionary<Guid, TicketMeasure>(readings.Count);
        foreach (var (id, reading) in readings)
            if (reading.Build() is { } m) measures[id] = m;
        if (probe is not null)
        {
            // The probe's line geometry was observed above; pair it with real chrome from this epoch.
            _leanProbe.Commit(epoch, measures.Values.FirstOrDefault());
            vm.PreMeasure ??= PreMeasureLean;
        }

        return vm.ReportCarryMeasurements(epoch,
            new BoardGeometry(paneHeight, slotWidth, perPage, columnFlow),
            new BoardGeometry(pinnedHeight, slotWidth, int.MaxValue, ColumnFlow: false),
            measures);
    }

    // LEVER C: TextLayout pre-measure for new lean tickets (see Layout/LeanPreMeasure).
    private readonly LineBoard.UI.Layout.LeanPreMeasure _leanProbe = new();
    private TicketMeasure? PreMeasureLean(LineBoard.Core.Models.KdsOrder order)
    {
        if (!RenderBudget.LeanCards || DataContext is not KdsViewModel vm) return null;
        if (_leanProbe.Epoch != vm.CarryEpoch) return null;     // text size / skin / width moved: wait for the walk
        return _leanProbe.Measure(order);
    }

    /// <summary>Diagnostics (Shots harness): every realized lean line, real height vs the TextLayout pre-measure.</summary>
    public IEnumerable<(double Real, double Synth, double Width, string Text)> PreMeasureSelfCheck()
    {
        if (!_leanProbe.Ready) yield break;
        foreach (var blk in this.GetVisualDescendants().OfType<LineBoard.UI.Controls.LeanItemBlock>())
            if (blk.DataContext is ItemLineViewModel line && blk.Bounds.Width > 0)
                yield return _leanProbe.Compare(blk, line);
    }

    private static void ReadPane(ItemsControl pane, double paneHeight, Dictionary<Guid, TicketReading> readings, ref double slotWidth,
        LineBoard.UI.Layout.LeanPreMeasure? probe = null)
    {
        foreach (var container in pane.GetRealizedContainers())
        {
            if (container.DataContext is not OrderCardViewModel card || card.IsSpacer || card.IsRetired) continue;
            if (container is not ContentPresenter { Child: Border root } || root.Child is not Grid grid) continue;

            // The item list is the grid child that is (or scrolls) an ItemsControl; the footer is the
            // row under it. Most skins put the list in row 1, Fleet in row 2 (its accent bar is row 0) -
            // a hard-coded row 1 meant Fleet was never measured, so it never carried over.
            Control? host = null, foot = null;
            foreach (var child in grid.Children)
                if (child is ItemsControl or ScrollViewer { Content: ItemsControl }) { host = child; break; }
            if (host is not null)
            {
                int footRow = Grid.GetRow(host) + 1;
                foreach (var child in grid.Children)
                    if (Grid.GetRow(child) == footRow) { foot = child; break; }
            }
            var list = host as ItemsControl ?? (host as ScrollViewer)?.Content as ItemsControl;
            if (host is null || list is null) continue;
            if (host.TranslatePoint(new Point(0, 0), root) is not { } origin) continue;

            slotWidth = Math.Max(slotWidth, container.Bounds.Width);

            if (!readings.TryGetValue(card.Id, out var reading))
                readings[card.Id] = reading = new TicketReading(card.OrderItems);

            double rows = 0;
            foreach (var lineContainer in list.GetRealizedContainers())
            {
                if (lineContainer.DataContext is not ItemLineViewModel line) continue;
                double h = lineContainer.DesiredSize.Height;
                rows += h;
                if (probe is not null && lineContainer is ContentPresenter { Child: Border { Child: LineBoard.UI.Controls.LeanItemBlock blk } })
                    probe.ObserveLine(blk, lineContainer);
                bool cut = line.IsContinuation || line.ModifierStart > 0
                           || line.Modifiers.Count < line.Item.ModifierList.Length;
                if ((cut || h > 0.4 * paneHeight) && line.Modifiers.Count > 0
                    && FindModifierList(lineContainer, line) is { } mods)
                {
                    double modRows = 0;
                    foreach (var modContainer in mods.GetRealizedContainers())
                    {
                        if (modContainer.DataContext is not ModifierLineViewModel ml) continue;
                        reading.SetModifier(line.Index, ml.ModifierIndex, modContainer.DesiredSize.Height);
                        modRows += modContainer.DesiredSize.Height;
                    }
                    reading.SetHead(line.Index, h - modRows, line.IsContinuation);
                }
                else
                {
                    reading.SetWhole(line.Index, h, line.IsContinuation);
                }
            }

            // Chrome. Above the list: the card's outer margin + everything above row 1 (the band);
            // the list's own padding; the footer if this part shows it (NaN = not on screen here);
            // below: grid margin, card border / padding, outer margin.
            double head = root.Margin.Top + origin.Y - host.Margin.Top;
            // The first part carries the band; a continuation part carries whatever the skin puts
            // there instead (Clean Square / Charcoal: a slim strip), measured separately so the
            // plan fills the space the dropped band frees up.
            if (card.IsContinuationPart)
                reading.ContHeadChrome = double.IsNaN(reading.ContHeadChrome) ? head : Math.Max(reading.ContHeadChrome, head);
            else
                reading.HeadChrome = double.IsNaN(reading.HeadChrome) ? head : Math.Max(reading.HeadChrome, head);
            reading.ListChrome = Math.Max(double.IsNaN(reading.ListChrome) ? 0 : reading.ListChrome, host.DesiredSize.Height - rows);
            if (foot is not null && foot.IsVisible) reading.Footer = foot.DesiredSize.Height;
            else if (card.ShowFooter) reading.Footer = 0;      // a skin without a ticket footer (Modern Monochrome)
            reading.BottomChrome = root.Margin.Bottom + root.BorderThickness.Bottom + root.Padding.Bottom + grid.Margin.Bottom;
        }
    }

    /// <summary>The modifier rows' ItemsControl inside one dish block (bound to that line's Modifiers).</summary>
    private static ItemsControl? FindModifierList(Control block, ItemLineViewModel line)
    {
        foreach (var v in block.GetVisualDescendants())
            if (v is ItemsControl ic && ReferenceEquals(ic.ItemsSource, line.Modifiers)) return ic;
        return null;
    }

    /// <summary>One pass's measurements of one ticket, gathered across all of its part cards.</summary>
    private sealed class TicketReading
    {
        private readonly IReadOnlyList<LineBoard.Core.Models.OrderItem> _items;
        private readonly double[] _whole;
        private readonly double[] _head;
        private readonly double[] _contHead;
        private readonly double[][] _mods;
        public double HeadChrome = double.NaN;
        public double ContHeadChrome = double.NaN;
        public double ListChrome = double.NaN;
        public double Footer = double.NaN;
        public double BottomChrome = double.NaN;

        public TicketReading(IReadOnlyList<LineBoard.Core.Models.OrderItem> items)
        {
            _items = items;
            _whole = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _head = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _contHead = Enumerable.Repeat(double.NaN, items.Count).ToArray();
            _mods = items.Select(i => Enumerable.Repeat(double.NaN, i.ModifierList.Length).ToArray()).ToArray();
        }

        public void SetWhole(int item, double h, bool continuation)
        {
            if ((uint)item >= (uint)_whole.Length) return;
            if (continuation) _contHead[item] = h;   // a "(cont.)" piece with no rows of its own
            else _whole[item] = h;
        }

        public void SetHead(int item, double h, bool continuation)
        {
            if ((uint)item >= (uint)_head.Length) return;
            if (continuation) _contHead[item] = Math.Max(double.IsNaN(_contHead[item]) ? 0 : _contHead[item], h);
            else _head[item] = h;
        }

        public void SetModifier(int item, int modifier, double h)
        {
            if ((uint)item >= (uint)_mods.Length || (uint)modifier >= (uint)_mods[item].Length) return;
            _mods[item][modifier] = h;
        }

        public TicketMeasure? Build()
        {
            var items = new List<ItemMeasure>(_items.Count);
            for (int i = 0; i < _items.Count; i++)
            {
                var count = _items[i].ModifierList.Length;
                var cont = double.IsNaN(_contHead[i]) ? (double?)null : _contHead[i];
                if (!double.IsNaN(_head[i]) && _mods[i].All(m => !double.IsNaN(m)))
                    items.Add(new ItemMeasure { Head = _head[i], Modifiers = _mods[i], ModifierCount = count, ContinuationHead = cont });
                else if (!double.IsNaN(_whole[i]))
                    items.Add(new ItemMeasure { Head = _whole[i], ModifierCount = count, ContinuationHead = cont });
                else
                    return null;     // a line not on screen this pass: keep the last full reading
            }
            if (double.IsNaN(HeadChrome) || double.IsNaN(ListChrome)) return null;
            return new TicketMeasure
            {
                HeadChrome = HeadChrome,
                ContHeadChrome = ContHeadChrome,
                ListChrome = ListChrome,
                Footer = Footer,
                BottomChrome = BottomChrome,
                Items = items,
            };
        }
    }

    /// <summary>
    /// The pane's item template: the active skin's ticket for a ticket (or a ticket PART), and an
    /// invisible, untappable slot-sized box for a page spacer. Forwards recycling to the skin
    /// template so ticket containers keep being reused; a spacer is never recycled into a ticket.
    /// </summary>
    private sealed class CarryOverTemplate : IRecyclingDataTemplate
    {
        private const string SpacerTag = "carry-spacer";
        private readonly IDataTemplate _inner;
        public CarryOverTemplate(IDataTemplate inner) => _inner = inner;

        public bool Match(object? data) => true;

        public Control? Build(object? param) => Build(param, null);

        public Control? Build(object? data, Control? existing)
        {
            if (data is OrderCardViewModel { IsSpacer: true })
            {
                var spacer = new Border { Tag = SpacerTag, IsHitTestVisible = false, Background = null };
                spacer.Bind(Layoutable.WidthProperty, new Avalonia.Data.Binding(nameof(OrderCardViewModel.SpacerWidth)));
                spacer.Bind(Layoutable.HeightProperty, new Avalonia.Data.Binding(nameof(OrderCardViewModel.SpacerHeight)));
                return spacer;
            }
            if (existing is { Tag: SpacerTag }) existing = null;
            var built = _inner is IRecyclingDataTemplate recycling ? recycling.Build(data, existing) : _inner.Build(data);
            if (built is Border card && card.Classes.Contains("card"))
                AttachSelectionRing(card);
            // LEVER B: a retired card collapses out of layout this frame; its teardown comes later.
            if (RenderBudget.DeferTeardown && built is not null && existing is null)
                built.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding("!" + nameof(OrderCardViewModel.IsRetired)));
            return built;
        }

        // The selection ring is an OVERLAY inside the card, so selecting a card never changes its
        // layout. It used to thicken the card's own border to 4px, which narrowed the text column:
        // lines re-wrapped, and with LONG TICKETS: CARRY OVER, tapping a ticket could move where it
        // splits. The ring is the card Grid's last child, spanning every row, pulled out over the
        // card's border + padding by a negative margin (it measures 0, so no row grows), drawn on
        // top, and clipped by the card. Not an adorner: the adorner layer paints above EVERY
        // overlay, so the ring showed through Settings and the Trash.
        private const string RingTag = "selection-ring";

        private static void AttachSelectionRing(Border card)
        {
            if (card.Child is not Grid grid) return;
            if (grid.Children.OfType<Border>().Any(b => Equals(b.Tag, RingTag))) return;
            var ring = new Border
            {
                Tag = RingTag,
                BorderThickness = new Thickness(4),
                IsHitTestVisible = false,
                IsVisible = card.Classes.Contains("selected"),
            };
            Grid.SetRowSpan(ring, Math.Max(1, grid.RowDefinitions.Count));
            Grid.SetColumnSpan(ring, Math.Max(1, grid.ColumnDefinitions.Count));
            void Fit()
            {
                var b = card.BorderThickness; var p = card.Padding; var g = grid.Margin;
                ring.Margin = new Thickness(-(b.Left + p.Left + g.Left), -(b.Top + p.Top + g.Top),
                                            -(b.Right + p.Right + g.Right), -(b.Bottom + p.Bottom + g.Bottom));
            }
            Fit();
            card.PropertyChanged += (_, e) =>
            {
                if (e.Property == Border.BorderThicknessProperty || e.Property == Decorator.PaddingProperty) Fit();
            };
            ring.Bind(Border.BorderBrushProperty, card.GetResourceObservable("KdsSelected"));
            ring.Bind(Border.CornerRadiusProperty, card.GetObservable(Border.CornerRadiusProperty));
            // Two-tone (a11y 1.4.11): a 2px inner line in KdsSelectedInner, so the ring still shows
            // where the outer colour matches what it crosses (blue ring on a blue header band).
            var inner = new Border { BorderThickness = new Thickness(2), IsHitTestVisible = false };
            inner.Bind(Border.BorderBrushProperty, card.GetResourceObservable("KdsSelectedInner"));
            void Round()
            {
                var r = card.CornerRadius;
                inner.CornerRadius = new CornerRadius(Math.Max(0, r.TopLeft - 4), Math.Max(0, r.TopRight - 4),
                                                      Math.Max(0, r.BottomRight - 4), Math.Max(0, r.BottomLeft - 4));
            }
            Round();
            card.PropertyChanged += (_, e) => { if (e.Property == Border.CornerRadiusProperty) Round(); };
            ring.Child = inner;
            card.Classes.CollectionChanged += (_, _) => ring.IsVisible = card.Classes.Contains("selected");
            grid.Children.Add(ring);
        }
    }
}
