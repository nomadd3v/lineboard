using System.Collections.ObjectModel;
using Avalonia.Controls.Primitives;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Licensing;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;
using LineBoard.UI.Converters;
using LineBoard.UI.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// LONG TICKETS: CARRY OVER (the owner, 2026-10-05). A ticket taller than the board continues on the
/// next card(s) instead of scrolling inside its own. These pin the pure split / page rules and the
/// "parts are ONE ticket" behaviour (bump, taps, recall, selection) end to end through the real
/// view-model and its commands.
/// </summary>
public class CarryOverTests
{
    // ── Measurement fixtures ────────────────────────────────────────────────────────────────
    // Chrome: band 60 (outer margin included) + list padding 10 + footer 50 + bottom inset 5.
    private const double Head = 60, List = 10, Foot = 50, Bottom = 5;

    private static ItemMeasure Dish(double head, params double[] mods) => new()
    {
        Head = head,
        Modifiers = mods.Length > 0 ? mods : null,
        ModifierCount = mods.Length,
    };

    private static TicketMeasure Ticket(params ItemMeasure[] items) => new()
    {
        HeadChrome = Head, ListChrome = List, Footer = Foot, BottomChrome = Bottom, Items = items,
    };

    private static void AssertEveryPartFits(TicketMeasure m, IReadOnlyList<TicketPart> parts, double available)
    {
        for (int k = 0; k < parts.Count; k++)
        {
            var p = parts[k];
            Assert.True(TicketSplitter.PartHeight(m, p, k) <= available + TicketSplitter.Epsilon,
                $"part {p.Signature} is {TicketSplitter.PartHeight(m, p, k)}px on a {available}px pane");
        }
        Assert.True(parts[^1].IsLast);
        Assert.All(parts.Take(parts.Count - 1), p => Assert.False(p.IsLast));
        Assert.All(parts, p => Assert.NotEmpty(p.Segments));
    }

    // ── Splitting ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Split_TicketThatFits_IsOnePartWithTheFooter()
    {
        var m = Ticket(Dish(40, 26, 26), Dish(40), Dish(40, 26));
        var parts = TicketSplitter.Split(m, available: 400);   // 125 chrome + 198 blocks = 323
        var only = Assert.Single(parts);
        Assert.True(only.IsLast);
        Assert.Equal(new[] { 0, 1, 2 }, only.Segments.Select(s => s.ItemIndex));
        Assert.All(only.Segments, s => Assert.False(s.IsContinuation));
        Assert.Equal(2, only.Segments[0].ModifierCount);
    }

    [Fact]
    public void Split_CutsOnlyBetweenDishBlocks_ModifiersStayWithTheirDish()
    {
        // Five dishes of 40 + 4x26 = 144 each (720 of blocks) on a 400px pane.
        var dishes = Enumerable.Range(0, 5).Select(_ => Dish(40, 26, 26, 26, 26)).ToArray();
        var m = Ticket(dishes);
        var parts = TicketSplitter.Split(m, available: 400);

        Assert.True(parts.Count >= 2);
        AssertEveryPartFits(m, parts, 400);
        // Every segment is a WHOLE dish: no modifier is separated from its dish.
        Assert.All(parts.SelectMany(p => p.Segments), s =>
        {
            Assert.Equal(0, s.ModifierStart);
            Assert.Equal(4, s.ModifierCount);
            Assert.False(s.IsContinuation);
        });
        // Every dish appears exactly once, in order.
        Assert.Equal(Enumerable.Range(0, 5), parts.SelectMany(p => p.Segments).Select(s => s.ItemIndex));
        // A mid part ends flush (no footer), so it holds as much as the pane allows without one:
        // 400 - 75 = 325 -> two 144px dishes.
        Assert.Equal(2, parts[0].Segments.Count);
    }

    [Fact]
    public void Split_DishTallerThanACard_IsCutBetweenModifierRows_WithNameRepeated()
    {
        // One dish: head 40 + 20 modifier rows of 26 = 560 on a 300px pane.
        var m = Ticket(Dish(40, Enumerable.Repeat(26.0, 20).ToArray()));
        var parts = TicketSplitter.Split(m, available: 300);

        Assert.True(parts.Count >= 3);
        AssertEveryPartFits(m, parts, 300);
        var segments = parts.Select(p => Assert.Single(p.Segments)).ToList();
        Assert.False(segments[0].IsContinuation);                  // first piece: the normal dish line
        Assert.All(segments.Skip(1), s => Assert.True(s.IsContinuation));   // later pieces: "(cont.)"
        // The rows are contiguous and complete: 0..19, each exactly once.
        var rows = segments.SelectMany(s => Enumerable.Range(s.ModifierStart, s.ModifierCount)).ToList();
        Assert.Equal(Enumerable.Range(0, 20), rows);
    }

    [Fact]
    public void Split_OversizedDishBetweenOrdinaryDishes_StaysInOrder()
    {
        var m = Ticket(Dish(40, 26), Dish(40, Enumerable.Repeat(26.0, 16).ToArray()), Dish(40, 26));
        var parts = TicketSplitter.Split(m, available: 300);
        AssertEveryPartFits(m, parts, 300);
        var order = parts.SelectMany(p => p.Segments).Select(s => s.ItemIndex).ToList();
        Assert.Equal(order.OrderBy(i => i), order);                // never reordered
        Assert.Equal(new[] { 0, 1, 2 }, order.Distinct());
        Assert.Contains(parts.SelectMany(p => p.Segments), s => s.ItemIndex == 1 && s.IsContinuation);
    }

    [Fact]
    public void Split_LastPartPaysForTheFooter_AndIsNeverEmpty()
    {
        // Two dishes that fit one footer-less part (75 + 2x120 = 315 <= 320) but NOT with the
        // footer (365 > 320): the second dish must move to a last part that carries the footer.
        var m = Ticket(Dish(40, 40, 40), Dish(40, 40, 40));
        var parts = TicketSplitter.Split(m, available: 320);
        Assert.Equal(2, parts.Count);
        AssertEveryPartFits(m, parts, 320);
        Assert.Equal(1, Assert.Single(parts[1].Segments).ItemIndex);
    }

    [Fact]
    public void Split_UnmeasuredRows_NeverCutsTheDish()
    {
        // A dish measured only whole (no per-row heights) cannot be cut: it gets a part of its own.
        var big = new ItemMeasure { Head = 500, ModifierCount = 10 };
        var m = Ticket(Dish(40), big, Dish(40));
        var parts = TicketSplitter.Split(m, available: 300);
        var bigSegment = parts.SelectMany(p => p.Segments).Single(s => s.ItemIndex == 1);
        Assert.Equal(0, bigSegment.ModifierStart);
        Assert.Equal(10, bigSegment.ModifierCount);
    }

    [Fact]
    public void Split_RandomTickets_EveryPartFitsAndEveryRowAppearsOnce()
    {
        var rng = new Random(20261005);
        for (int run = 0; run < 300; run++)
        {
            var dishes = Enumerable.Range(0, rng.Next(1, 10)).Select(_ =>
                Dish(30 + rng.Next(0, 40), Enumerable.Range(0, rng.Next(0, 17)).Select(__ => 20.0 + rng.Next(0, 30)).ToArray())).ToArray();
            var m = Ticket(dishes);
            var available = 250 + rng.Next(0, 800);
            var parts = TicketSplitter.Split(m, available);
            AssertEveryPartFits(m, parts, available);
            for (int i = 0; i < dishes.Length; i++)
            {
                var rows = parts.SelectMany(p => p.Segments).Where(s => s.ItemIndex == i)
                    .SelectMany(s => Enumerable.Range(s.ModifierStart, s.ModifierCount)).ToList();
                Assert.Equal(Enumerable.Range(0, dishes[i].ModifierCount), rows);
            }
        }
    }

    // ── Page placement (a part counts as a slot) ─────────────────────────────────────────────

    [Fact]
    public void Columns_SplitTicketThatWouldStraddleAPage_StartsOnTheNextPage()
    {
        // 3 columns a page, pane 600. Two short tickets share column 0, a full one takes column 1;
        // a 2-part ticket would land in columns 2 and 3 - across the page edge - so one spacer
        // closes column 2 and the ticket starts the next page.
        var tickets = new List<IReadOnlyList<double>> { new[] { 250.0 }, new[] { 250.0 }, new[] { 590.0 }, new[] { 590.0, 300.0 } };
        var slots = BoardPagePlanner.Place(tickets, paneHeight: 600, slotsPerPage: 3, columnFlow: true);
        var columns = BoardPagePlanner.Positions(slots, 600, columnFlow: true);

        Assert.Equal(1, slots.Count(s => s.IsSpacer));
        var partCols = slots.Select((s, i) => (s, c: columns[i])).Where(x => x.s.Ticket == 3).Select(x => x.c).ToList();
        Assert.Equal(new[] { 3, 4 }, partCols);                    // both parts on page 2
        Assert.Equal(new[] { 0, 0, 1 }, columns.Take(3));          // the short tickets still stack
    }

    [Fact]
    public void Columns_SplitTicketAlreadyOnOnePage_GetsNoSpacer()
    {
        var tickets = new List<IReadOnlyList<double>> { new[] { 590.0, 590.0, 200.0 } };
        var slots = BoardPagePlanner.Place(tickets, 600, slotsPerPage: 3, columnFlow: true);
        Assert.DoesNotContain(slots, s => s.IsSpacer);
        Assert.Equal(new[] { 0, 1, 2 }, BoardPagePlanner.Positions(slots, 600, true));
    }

    [Fact]
    public void Columns_TicketLongerThanAPage_IsNotPushed()
    {
        // 4 parts on a 3-column page can never fit one page: no spacers, it just flows on.
        var tickets = new List<IReadOnlyList<double>> { new[] { 590.0 }, new[] { 590.0, 590.0, 590.0, 100.0 } };
        var slots = BoardPagePlanner.Place(tickets, 600, slotsPerPage: 3, columnFlow: true);
        Assert.DoesNotContain(slots, s => s.IsSpacer);
        Assert.Equal(5, slots.Count);
    }

    [Fact]
    public void Rows_SplitTicketThatWouldWrapARow_StartsTheNextRow()
    {
        // 4 slots a row: three whole tickets, then a 2-part ticket would be slots 3 and 4.
        var tickets = new List<IReadOnlyList<double>> { new[] { 300.0 }, new[] { 300.0 }, new[] { 300.0 }, new[] { 590.0, 200.0 } };
        var slots = BoardPagePlanner.Place(tickets, 600, slotsPerPage: 4, columnFlow: false);
        var positions = BoardPagePlanner.Positions(slots, 600, false);
        Assert.Single(slots, s => s.IsSpacer);
        Assert.Equal(0, slots.Single(s => s.IsSpacer).Height);     // an empty slot, not a column
        Assert.Equal(new[] { 4, 5 }, slots.Select((s, i) => (s, i)).Where(x => x.s.Ticket == 3).Select(x => positions[x.i]));
    }

    [Fact]
    public void Planner_CountsOneSlotPerPart_AndKeysEachPart()
    {
        var shortOrder = OrderWith(1, 1);
        var longOrder = OrderWith(6, 4);
        var measures = new Dictionary<Guid, TicketMeasure>
        {
            [shortOrder.Id] = MeasureFor(shortOrder),
            [longOrder.Id] = MeasureFor(longOrder),
        };
        // Pane 400: the long order (6 x 144 = 864 of blocks) needs 3+ parts; 10 slots a page.
        var plans = CarryOverPlanner.Plan([shortOrder, longOrder], measures, new BoardGeometry(400, 260, 10, true));

        Assert.Equal(CardPlan.KeyFor(shortOrder.Id, 0), plans[0].Key);
        var parts = plans.Where(p => p.Order == longOrder).ToList();
        Assert.True(parts.Count >= 3);
        Assert.Equal(Enumerable.Range(0, parts.Count), parts.Select(p => p.PartIndex));
        Assert.All(parts, p => Assert.Equal(parts.Count, p.PartCount));
        Assert.Equal(parts.Count, parts.Select(p => p.Key).Distinct().Count());
        Assert.Equal(1 + parts.Count, plans.Count);                // one slot per part, no spacer needed
    }

    [Fact]
    public void Planner_StaleMeasurement_FallsBackToOneCard()
    {
        var order = OrderWith(6, 4);
        var m = MeasureFor(order);
        order.Items.Add(new OrderItem { Name = "Late add" });       // DB feed added a line
        var plans = CarryOverPlanner.Plan([order], new Dictionary<Guid, TicketMeasure> { [order.Id] = m },
            new BoardGeometry(400, 260, 4, true));
        var only = Assert.Single(plans);
        Assert.Equal(1, only.PartCount);
    }

    // ── ALLOW CROSSING (the owner, 2026-10-05): a split ticket may cross a page boundary ──────────

    [Fact]
    public void Planner_Default_AllowsCrossing_NoEmptySlots()
    {
        Assert.False(CarryOverPlanner.KeepSplitTicketsTogether);
        var (other, order, measures) = CrossingBoard();
        var geometry = new BoardGeometry(400, 260, SlotsPerPage: 3, ColumnFlow: true);

        var crossing = CarryOverPlanner.Plan([other, order], measures, geometry);
        Assert.DoesNotContain(crossing, p => p.IsSpacer);
        Assert.Equal(4, crossing.Count);                           // other + 3 parts, back to back

        // The same board under keep-together WOULD have pushed it (proves this one crosses a page).
        var pushed = CarryOverPlanner.Plan([other, order], measures, geometry, keepTogether: true);
        Assert.Contains(pushed, p => p.IsSpacer);
    }

    [Fact]
    public void ViewModel_PartOnTheNextPage_ReadsContd_AndActsOnTheWholeTicket()
    {
        var (vm, orders, _) = NewBoard();
        var (other, order, measures) = CrossingBoard();
        orders.AddOrder(other);
        orders.AddOrder(order);
        vm.RefreshBoard();
        vm.ReportCarryMeasurements("cross", new BoardGeometry(400, 260, 3, true),
            new BoardGeometry(400, 260, int.MaxValue, false), measures);

        // Columns: other = 0, parts = 1, 2 | 3 - the page edge (3 a page) falls inside the ticket.
        Assert.DoesNotContain(vm.Orders, c => c.IsSpacer);
        Assert.Equal(new[] { other.Id, order.Id, order.Id, order.Id }, vm.Orders.Select(c => c.Id));
        var nextPage = vm.Orders[3];
        Assert.Equal("CONT'D 3/3", nextPage.ContinuedTagDisplay);
        Assert.True(nextPage.IsContinuationPart);
        Assert.True(nextPage.ShowFooter);                          // BUMP rides the last part
        Assert.False(nextPage.ShowOrderNumber);

        // Tap a line on the next-page part: it's the order's own line.
        var line = nextPage.AllItems.First(l => !l.IsContinuation);
        vm.TouchItemCommand.Execute(line);
        Assert.Equal(1, order.Items[line.Index].CompletionStage);

        // Select from the next-page part: every part highlights.
        vm.SelectOrderCommand.Execute(nextPage.Id);
        Assert.All(vm.Orders.Where(c => c.Id == order.Id), c => Assert.True(c.IsSelected));

        // Timer pop + age flash: the ticket ages past a pop boundary and into overdue - every part,
        // on both pages, pops and flashes together.
        var parts = vm.Orders.Where(c => c.Id == order.Id).ToList();
        var pops = parts.Select(p => p.TimerPopToken).ToList();
        var flashes = parts.Select(p => p.AgeFlashToken).ToList();
        order.CreatedAt = DateTime.UtcNow.AddMinutes(-11);
        foreach (var p in parts) p.RefreshElapsed();
        Assert.All(parts.Zip(pops), x => Assert.True(x.First.TimerPopToken > x.Second));
        Assert.All(parts.Zip(flashes), x => Assert.True(x.First.AgeFlashToken > x.Second));
        Assert.All(parts, p => Assert.True(p.IsOverdue));

        // Bump from the next-page part clears the whole ticket from both pages.
        vm.BumpOrderCommand.Execute(nextPage.Id);
        Assert.DoesNotContain(vm.Orders, c => c.Id == order.Id);
        Assert.Contains(vm.Orders, c => c.Id == other.Id);
    }

    // A full-height ticket in column 0, then a 3-part ticket (one dish a part at pane 400) in
    // columns 1-3: with 3 columns a page it crosses from page 1 into page 2.
    private static (KdsOrder Other, KdsOrder Order, Dictionary<Guid, TicketMeasure> Measures) CrossingBoard()
    {
        var other = OrderWith(1, 6);
        var order = OrderWith(3, 6);
        var measures = new Dictionary<Guid, TicketMeasure> { [other.Id] = MeasureFor(other), [order.Id] = MeasureFor(order) };
        return (other, order, measures);
    }

    // ── Parts are ONE ticket: bump, taps, recall, selection ──────────────────────────────────

    [Fact]
    public void Reconcile_SplittingKeepsPartZeroCard_AndBumpRemovesEveryPart()
    {
        var order = OrderWith(6, 4);
        var s = new KdsSettings();
        var pane = new ObservableCollection<OrderCardViewModel>();
        var number = new Dictionary<Guid, int> { [order.Id] = 1 };
        var scroll = new Dictionary<Guid, int>();

        CardReconciler.ReconcileCards(pane, [CardPlan.Whole(order)], null, -1, scroll, number, 1, s);
        var first = Assert.Single(pane);

        var plans = CarryOverPlanner.Plan([order], new Dictionary<Guid, TicketMeasure> { [order.Id] = MeasureFor(order) },
            new BoardGeometry(400, 260, 10, true));
        CardReconciler.ReconcileCards(pane, plans, order.Id, -1, scroll, number, 1, s);

        Assert.True(pane.Count >= 3);
        Assert.Same(first, pane[0]);                               // part 0 kept its card (and its prod gates)
        Assert.All(pane, c => Assert.True(c.IsSelected));          // the whole ticket highlights
        Assert.All(pane, c => Assert.Equal(order.Id, c.Id));
        Assert.Equal(new[] { false }, pane.Take(pane.Count - 1).Select(c => c.ShowFooter).Distinct());
        Assert.True(pane[^1].ShowFooter);                          // BUMP on the last part only
        Assert.Equal("CONT'D 2/" + pane.Count, pane[1].ContinuedTagDisplay);
        Assert.Equal("  1/" + pane.Count, pane[0].FirstPartSuffix);
        Assert.Equal(1, CardReconciler.TicketCount(pane));

        CardReconciler.ReconcileCards(pane, [], null, -1, scroll, number, 0, s);   // bumped
        Assert.Empty(pane);
    }

    [Fact]
    public void SegmentLines_KeepOriginalIndices_AndRepeatTheNameWithCont()
    {
        var item = new OrderItem { Name = "Burrito", Modifiers = "a\nb\nc\nd\ne" };
        var piece = new ItemLineViewModel(Guid.NewGuid(), 3, item, 2, 3, isContinuation: true);
        Assert.Equal("Burrito (cont.)", piece.NameDisplay);
        Assert.Equal(new[] { 2, 3, 4 }, piece.Modifiers.Select(m => m.ModifierIndex));
        Assert.Equal(new[] { "c", "d", "e" }, piece.Modifiers.Select(m => m.Text));
        Assert.All(piece.Modifiers, m => Assert.Equal(3, m.ItemIndex));
        Assert.Equal("Burrito", new ItemLineViewModel(Guid.NewGuid(), 0, item).NameDisplay);
    }

    [Fact]
    public void ViewModel_TapOnAnyPart_ActsOnTheWholeTicket_AndBumpFromLastPartClearsIt()
    {
        var (vm, orders, settings) = NewBoard();
        settings.Current.RequireAllItemsToBump = true;             // so CanBumpOrder tracks every line
        var order = OrderWith(3, 6);
        orders.AddOrder(order);
        vm.RefreshBoard();
        Split(vm, order, paneHeight: 400);

        var parts = vm.Orders.Where(c => c.Id == order.Id).ToList();
        Assert.True(parts.Count >= 2, $"expected a split, got {parts.Count} card(s)");
        Assert.All(parts, p => Assert.False(p.CanBumpOrder));

        // Tick every dish and every modifier FROM WHICHEVER PART SHOWS IT.
        foreach (var part in parts)
            foreach (var line in part.AllItems)
            {
                if (!line.IsContinuation) vm.TouchItemCommand.Execute(line);
                foreach (var mod in line.Modifiers) vm.TouchModifierCommand.Execute(mod);
            }

        Assert.True(order.Items.All(i => i.CompletionStage == 1));
        Assert.True(order.Items.All(i => i.ModifierCompletionStages.All(m => m == 1)));
        // Every part - including the last, which carries BUMP - sees the whole ticket as done.
        Assert.All(vm.Orders.Where(c => c.Id == order.Id), p => Assert.True(p.CanBumpOrder));

        vm.BumpOrderCommand.Execute(vm.Orders.Last(c => c.Id == order.Id).Id);
        Assert.DoesNotContain(vm.Orders, c => c.Id == order.Id);   // every part gone
        Assert.Null(orders.GetOrder(order.Id));

        vm.RecallOrderCommand.Execute(null);                        // recall brings the ticket back whole...
        Assert.Contains(vm.Orders, c => c.Id == order.Id);
        Split(vm, order, paneHeight: 400);                          // ...and the next measurement splits it again
        Assert.True(vm.Orders.Count(c => c.Id == order.Id) >= 2);
        Assert.Equal(1, vm.OpenOrderCount);                         // parts are not extra tickets
    }

    [Fact]
    public void ViewModel_BumpFromFirstPart_AlsoClearsTheTicket_AndSelectionHighlightsEveryPart()
    {
        var (vm, orders, _) = NewBoard();
        var other = OrderWith(1, 0);
        var order = OrderWith(3, 6);
        orders.AddOrder(other);
        orders.AddOrder(order);
        vm.RefreshBoard();
        Split(vm, order, paneHeight: 400, also: other);

        vm.SelectOrderCommand.Execute(order.Id);
        Assert.All(vm.Orders.Where(c => c.Id == order.Id), c => Assert.True(c.IsSelected));
        Assert.All(vm.Orders.Where(c => c.Id == other.Id), c => Assert.False(c.IsSelected));

        vm.BumpOrderCommand.Execute(vm.Orders.First(c => c.Id == order.Id).Id);
        Assert.DoesNotContain(vm.Orders, c => c.Id == order.Id);
        Assert.Contains(vm.Orders, c => c.Id == other.Id);
    }

    [Fact]
    public void ViewModel_ScrollMode_NeverSplits()
    {
        var (vm, orders, settings) = NewBoard();
        settings.Current.LongTicketMode = "Scroll";
        vm.NotifySettingsChanged();
        var order = OrderWith(3, 6);
        orders.AddOrder(order);
        vm.RefreshBoard();
        Assert.False(vm.ReportCarryMeasurements("e", new BoardGeometry(400, 260, 4, true), default,
            new Dictionary<Guid, TicketMeasure> { [order.Id] = MeasureFor(order) }));
        Assert.Single(vm.Orders);
        Assert.Equal(ScrollBarVisibility.Auto, vm.CardScrollBarVisibility);
    }

    // ── No scroll bar inside a card in carry mode ────────────────────────────────────────────

    [Fact]
    public void CarryMode_RemovesTheItemCap_AndTheScrollBar()
    {
        var conv = new CardItemsMaxHeightConverter();
        var inf = conv.Convert(new List<object?> { 800.0, true }, typeof(double), "125", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(double.PositiveInfinity, inf);
        var capped = conv.Convert(new List<object?> { 800.0, false }, typeof(double), "125", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(675.0, capped);

        var (vm, _, settings) = NewBoard();
        Assert.True(vm.IsCarryOver);                                 // the default
        Assert.Equal(ScrollBarVisibility.Disabled, vm.CardScrollBarVisibility);
        settings.Current.LongTicketMode = "Scroll";
        Assert.Equal(ScrollBarVisibility.Auto, vm.CardScrollBarVisibility);
    }

    // ── The setting ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Setting_DefaultsToCarryOver_RoundTrips_AndResets()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lineboard-carry-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Equal("CarryOver", new KdsSettings().LongTicketMode);
            var service = new SettingsService(path);
            var screen = new SettingsViewModel(service);
            Assert.True(screen.IsCarryOverTickets);

            screen.SelectLongTicketModeCommand.Execute("Scroll");
            Assert.True(screen.IsScrollTickets);
            screen.Save();

            var reloaded = new SettingsService(path);
            Assert.Equal("Scroll", reloaded.Current.LongTicketMode);
            Assert.True(new SettingsViewModel(reloaded).IsScrollTickets);

            screen.ResetDefaults();
            Assert.Equal("CarryOver", screen.LongTicketMode);

            // A value this build does not know reads as the default, never as SCROLL.
            Assert.True(KdsSettings.IsCarryOverMode("Paginate"));
            Assert.True(KdsSettings.IsCarryOverMode(null));
            Assert.False(KdsSettings.IsCarryOverMode("scroll"));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────

    private static KdsOrder OrderWith(int dishes, int modifiersEach)
    {
        var order = new KdsOrder
        {
            OrderNumber = Random.Shared.Next(1000, 9999).ToString(),
            Destination = "DINE IN - TABLE 1",
            CreatedAt = DateTime.UtcNow,
            Items = Enumerable.Range(0, dishes).Select(i => new OrderItem
            {
                Name = $"Dish {i}",
                Quantity = 1,
                Modifiers = string.Join("\n", Enumerable.Range(0, modifiersEach).Select(m => $"Mod {i}.{m}")),
            }).ToList(),
        };
        foreach (var item in order.Items)
            while (item.ModifierCompletionStages.Count < item.ModifierList.Length) item.ModifierCompletionStages.Add(0);
        return order;
    }

    /// <summary>What the view would report: 40px dish lines, 26px modifier rows.</summary>
    private static TicketMeasure MeasureFor(KdsOrder order) => Ticket(order.Items
        .Select(i => Dish(40, Enumerable.Repeat(26.0, i.ModifierList.Length).ToArray())).ToArray());

    private static void Split(KdsViewModel vm, KdsOrder order, double paneHeight, KdsOrder? also = null)
    {
        var readings = new Dictionary<Guid, TicketMeasure> { [order.Id] = MeasureFor(order) };
        if (also is not null) readings[also.Id] = MeasureFor(also);
        vm.ReportCarryMeasurements("test", new BoardGeometry(paneHeight, 260, 10, true),
            new BoardGeometry(paneHeight, 260, int.MaxValue, false), readings);
    }

    private sealed class Listener : IPrinterListenerService
    {
        public event Action? OnOrderArrived { add { } remove { } }
        public bool IsListening => true;
        public string? LastError => null;
        public bool IsStartRequested => false;
        public DateTime? LastTicketUtc => null;
        public int DroppedTickets => 0;
        public void Start() { }
        public void Stop() { }
        public void Restart() { }
    }

    /// <summary>The real OrderService, minus the crash-recovery snapshot (it lives in the user's profile).</summary>
    private sealed class NoSnapshotOrders(OrderService inner) : IOrderService
    {
        public IReadOnlyList<KdsOrder> GetActiveOrders() => inner.GetActiveOrders();
        public KdsOrder? GetOrder(Guid id) => inner.GetOrder(id);
        public void AddOrder(KdsOrder order) => inner.AddOrder(order);
        public void BumpOrder(Guid id) => inner.BumpOrder(id);
        public void RecallLastBumped() => inner.RecallLastBumped();
        public void UpdateStatus(Guid id, OrderStatus status) => inner.UpdateStatus(id, status);
        public void DeleteOrder(Guid id) => inner.DeleteOrder(id);
        public IReadOnlyList<KdsOrder> GetDeletedOrders() => inner.GetDeletedOrders();
        public void RestoreDeleted(Guid id) => inner.RestoreDeleted(id);
        public void ClearDeleted() => inner.ClearDeleted();
        public void BumpItem(Guid orderId, int itemIndex) => inner.BumpItem(orderId, itemIndex);
        public bool AdvanceItemCompletion(Guid orderId, int itemIndex, bool isExpoStation) => inner.AdvanceItemCompletion(orderId, itemIndex, isExpoStation);
        public bool AdvanceModifierCompletion(Guid orderId, int itemIndex, int modifierIndex, bool isExpoStation)
            => inner.AdvanceModifierCompletion(orderId, itemIndex, modifierIndex, isExpoStation);
        public IReadOnlyList<(string Name, int Count)> GetAllDayItems() => inner.GetAllDayItems();
        public void ReconcileFeed(IReadOnlyList<KdsOrder> feedOrders) => inner.ReconcileFeed(feedOrders);
        public void Checkpoint() { }
        public int RestoreSnapshot() => 0;
    }

    internal static (KdsViewModel Vm, IOrderService Orders, SettingsService Settings) NewBoard()
    {
        var settings = new SettingsService(Path.Combine(Path.GetTempPath(), $"lineboard-carry-{Guid.NewGuid():N}.json"));
        settings.Current.EnableStickySplit = false;
        var orders = new NoSnapshotOrders(new OrderService(settings));
        var vm = new KdsViewModel(orders, settings, new Listener(), new NullChimeService(), new LicenseService());
        return (vm, orders, settings);
    }

    [Fact]
    public void ContinuationParts_UseTheSlimStripBudget()
    {
        // 10 whole dishes of 40px; band 60 on part 1, strip 14 on parts 2..n; 200px pane, footer 30.
        var items = Enumerable.Range(0, 10).Select(_ => Dish(40)).ToArray();
        var m = new TicketMeasure { HeadChrome = 60, ContHeadChrome = 14, ListChrome = 0, Footer = 30, BottomChrome = 0, Items = items };
        var parts = TicketSplitter.Split(m, 200);
        AssertEveryPartFits(m, parts, 200);
        // Part 1: 200-60 = 140 -> 3 dishes. Continuation (not last): 200-14 = 186 -> 4 dishes.
        Assert.Equal(3, parts[0].Segments.Count);
        Assert.Equal(4, parts[1].Segments.Count);
        // Same ticket with the band on every part packs fewer per continuation card.
        var same = new TicketMeasure { HeadChrome = 60, ListChrome = 0, Footer = 30, BottomChrome = 0, Items = items };
        Assert.Equal(3, TicketSplitter.Split(same, 200)[1].Segments.Count);
    }
}
