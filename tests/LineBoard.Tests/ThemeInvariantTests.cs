using System.Collections.ObjectModel;
using System.Reflection;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Services;
using LineBoard.Core.Settings;
using LineBoard.Core.ViewModels;

namespace LineBoard.Tests;

/// <summary>
/// BURN-IN: the order lifecycle predates every visual theme and must behave IDENTICALLY under all
/// of them. A theme is a XAML skin — it may change how a card looks, never what the board does.
///
/// Each test runs the real OrderService + CardReconciler once per shipping preset and asserts the
/// same outcome, so a future skin (or a settings-driven shortcut added for one skin) cannot quietly
/// take a capability away on one theme only. <see cref="CardStateIsIdenticalAcrossEveryTheme"/> is
/// the strongest of these: it reflects over EVERY public property of the rendered card and requires
/// the values to match across presets.
/// </summary>
public class ThemeInvariantTests
{
    /// <summary>The presets the installer offers (deploy/kds-install.ps1 ValidateSet).</summary>
    public static readonly string[] Presets =
        ["HybridExpo", "ClassicContrast", "ModernMonochrome", "LiveOps", "CleanSquare", "Charcoal", "Fleet", "HighContrast"];

    public static TheoryData<string> ShippingThemes
    {
        get { var d = new TheoryData<string>(); foreach (var p in Presets) d.Add(p); return d; }
    }

    private static KdsOrder MakeOrder(string number = "500") => new()
    {
        OrderNumber = number,
        ServerName  = "Sam U.",
        Destination = "Table A2",
        CreatedAt   = DateTime.UtcNow,
        Items =
        [
            new OrderItem { Name = "Burger", Quantity = 1, Modifiers = "Med Well\nNo Pickles" },
            new OrderItem { Name = "Fries",  Quantity = 2 },
        ],
    };

    /// <summary>Board harness: the real services, driven exactly as KdsViewModel drives them.</summary>
    private sealed class Board
    {
        private sealed class BoardSettings : ISettingsService
        {
            public KdsSettings Current { get; } = new();
            public void Save() { }
            public void Reload() { }
        }

        public readonly ISettingsService Settings = new BoardSettings();
        public readonly OrderService Orders;
        public readonly ObservableCollection<OrderCardViewModel> Cards = [];

        public Board(string theme)
        {
            Settings.Current.ThemePreset = theme;
            Orders = new OrderService(Settings);
        }

        public int Render(Guid? selected = null, int selectedItemIndex = -1)
        {
            var active = Orders.GetActiveOrders();
            var number = active.Select((o, i) => (o.Id, i)).ToDictionary(x => x.Id, x => x.i + 1);
            return CardReconciler.Reconcile(Cards, active, selected, selectedItemIndex,
                new Dictionary<Guid, int>(), number, active.Count, Settings.Current);
        }
    }

    // ── Lifecycle: arrive -> bump -> recall ──────────────────────────────────────────────

    [Theory, MemberData(nameof(ShippingThemes))]
    public void OrderArrivesAndRendersOneCard(string theme)
    {
        var b = new Board(theme);
        b.Orders.AddOrder(MakeOrder());
        b.Render();

        var card = Assert.Single(b.Cards);
        Assert.Equal("500", card.OrderNumber);
        Assert.Equal(2, card.AllItems.Count);
        Assert.Equal(2, card.AllItems[0].Modifiers.Count);   // modifiers survive on every skin
    }

    [Theory, MemberData(nameof(ShippingThemes))]
    public void BumpClearsTheCard_RecallBringsItBack(string theme)
    {
        var b = new Board(theme);
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();

        b.Orders.BumpOrder(order.Id);
        b.Render();
        Assert.Empty(b.Cards);

        b.Orders.RecallLastBumped();
        b.Render();
        Assert.Equal(order.Id, Assert.Single(b.Cards).Id);
    }

    [Theory, MemberData(nameof(ShippingThemes))]
    public void DeleteMovesToTrash_RestoreBringsItBack(string theme)
    {
        var b = new Board(theme);
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();

        b.Orders.DeleteOrder(order.Id);
        b.Render();
        Assert.Empty(b.Cards);
        Assert.Equal(order.Id, Assert.Single(b.Orders.GetDeletedOrders()).Id);

        b.Orders.RestoreDeleted(order.Id);
        b.Render();
        Assert.Equal(order.Id, Assert.Single(b.Cards).Id);
    }

    [Theory, MemberData(nameof(ShippingThemes))]
    public void MarkInProgress_KeepsTheCardAndItsStatus(string theme)
    {
        var b = new Board(theme);
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();

        b.Orders.UpdateStatus(order.Id, OrderStatus.InProgress);
        b.Render();

        var card = Assert.Single(b.Cards);
        Assert.Equal(OrderStatus.InProgress, card.Status);
        Assert.True(card.IsInProgress);
    }

    // ── Touch semantics: item and modifier tap-to-advance ────────────────────────────────

    [Theory, MemberData(nameof(ShippingThemes))]
    public void ItemTapAdvancesKitchenThenExpo(string theme)
    {
        var b = new Board(theme);
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();

        b.Orders.AdvanceItemCompletion(order.Id, 0, isExpoStation: false);
        b.Render();
        Assert.True(b.Cards[0].AllItems[0].IsKitchenDone);

        b.Orders.AdvanceItemCompletion(order.Id, 0, isExpoStation: true);
        b.Render();
        Assert.True(b.Cards[0].AllItems[0].IsExpoVerified);
    }

    [Theory, MemberData(nameof(ShippingThemes))]
    public void ModifierTapAdvancesIndependentlyOfItsItem(string theme)
    {
        var b = new Board(theme);
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();

        b.Orders.AdvanceModifierCompletion(order.Id, 0, 1, isExpoStation: false);
        b.Render();

        var item = b.Cards[0].AllItems[0];
        Assert.False(item.Modifiers[0].IsKitchenDone);
        Assert.True(item.Modifiers[1].IsKitchenDone);
        Assert.False(item.IsKitchenDone);       // the parent item is untouched
    }

    // ── Bump gating is a SETTING, never a theme ──────────────────────────────────────────

    [Theory, MemberData(nameof(ShippingThemes))]
    public void BumpIsAlwaysAvailableByDefault(string theme)
    {
        var b = new Board(theme);
        b.Orders.AddOrder(MakeOrder());
        b.Render();

        Assert.True(b.Cards[0].CanBumpOrder);   // nothing checked off yet
        Assert.Equal("READY TO BUMP", b.Cards[0].BumpHelperDisplay);
    }

    [Theory, MemberData(nameof(ShippingThemes))]
    public void RequireAllItemsToBump_GatesIdenticallyOnEveryTheme(string theme)
    {
        var b = new Board(theme);
        b.Settings.Current.RequireAllItemsToBump = true;
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();
        Assert.False(b.Cards[0].CanBumpOrder);

        // Every line and every modifier checked -> bumpable.
        for (int i = 0; i < order.Items.Count; i++)
        {
            b.Orders.AdvanceItemCompletion(order.Id, i, isExpoStation: false);
            for (int m = 0; m < order.Items[i].ModifierList.Length; m++)
                b.Orders.AdvanceModifierCompletion(order.Id, i, m, isExpoStation: false);
        }
        b.Render();
        Assert.True(b.Cards[0].CanBumpOrder);
    }

    // ── Reconcile identity: switching skins must not disturb the board ───────────────────

    [Theory, MemberData(nameof(ShippingThemes))]
    public void ChangingThemeKeepsCardsAndSelection(string theme)
    {
        var b = new Board("HybridExpo");
        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render(selected: order.Id, selectedItemIndex: 1);
        var before = b.Cards[0];

        b.Settings.Current.ThemePreset = theme;      // the operator picks another skin
        b.Render(selected: order.Id, selectedItemIndex: 1);

        Assert.Same(before, b.Cards[0]);             // same card instance: no rebuild churn
        Assert.True(b.Cards[0].IsSelected);
        Assert.Equal(1, b.Cards[0].SelectedItemIndex);
    }

    /// <summary>
    /// The strongest invariant: a rendered card exposes exactly the same values under every skin.
    /// Themes are XAML; nothing theme-shaped may reach the view model. Any future property that
    /// varies by preset fails here with its own name.
    /// </summary>
    [Fact]
    public void CardStateIsIdenticalAcrossEveryTheme()
    {
        // Per-run identity and time-derived values legitimately differ between runs (each board
        // builds its own order); they are not theme-derived, so they are excluded here.
        // CardKey is "<order id>#<part>", so it carries the per-run id too.
        string[] volatileProps = ["ElapsedDisplay", "Elapsed", "Id", "CardKey"];

        var props = typeof(OrderCardViewModel).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Where(p => p.PropertyType.IsPrimitive || p.PropertyType == typeof(string)
                        || p.PropertyType.IsEnum)
            .Where(p => !volatileProps.Contains(p.Name))
            .ToList();
        Assert.NotEmpty(props);

        Dictionary<string, object?>? baseline = null;
        string? baselineTheme = null;

        foreach (var theme in Presets)
        {
            var b = new Board(theme);
            var order = MakeOrder();
            b.Orders.AddOrder(order);
            // Exercise a mixed state so more than the default values are compared.
            b.Orders.AdvanceItemCompletion(order.Id, 0, isExpoStation: false);
            b.Orders.UpdateStatus(order.Id, OrderStatus.InProgress);
            b.Render(selected: order.Id, selectedItemIndex: 0);

            var snapshot = props.ToDictionary(p => p.Name, p => p.GetValue(b.Cards[0]));
            if (baseline is null) { baseline = snapshot; baselineTheme = theme; continue; }

            foreach (var (name, value) in snapshot)
                Assert.True(Equals(baseline[name], value),
                    $"{name} differs between {baselineTheme} ({baseline[name] ?? "null"}) and {theme} ({value ?? "null"}) - " +
                    "a theme must not change board behaviour.");
        }
    }

    // ── Feature switches hide UI; they must never change the order lifecycle ─────────────

    [Theory, MemberData(nameof(ShippingThemes))]
    public void FeatureSwitchesDoNotAlterTheLifecycle(string theme)
    {
        var b = new Board(theme);
        b.Settings.Current.EnableTrash = false;
        b.Settings.Current.EnableCounter = false;
        b.Settings.Current.EnableInProgress = false;
        b.Settings.Current.EnableStickySplit = false;

        var order = MakeOrder();
        b.Orders.AddOrder(order);
        b.Render();
        Assert.Single(b.Cards);

        // Turning the trash UI off must not stop a delete from working at the service level.
        b.Orders.DeleteOrder(order.Id);
        b.Render();
        Assert.Empty(b.Cards);
        Assert.Single(b.Orders.GetDeletedOrders());
    }

    // ── Hardening regressions found in the 2026-08-26 audit ──────────────────────────────

    private static KdsOrder FeedCopy(KdsOrder o) => new()
    {
        OrderNumber = o.OrderNumber,
        ServerName  = o.ServerName,
        Destination = o.Destination,
        CreatedAt   = o.CreatedAt,
        Items       = o.Items.Select(i => new OrderItem
        {
            Name = i.Name, Quantity = i.Quantity, Modifiers = i.Modifiers,
        }).ToList(),
    };

    [Fact]
    public void ReconcileFeed_DoesNotResurrectABumpedOrder()
    {
        // The POS check stays open upstream after a kitchen bump, so every poll re-offers it.
        var b = new Board("LiveOps");
        var order = MakeOrder("501");
        b.Orders.AddOrder(order);
        b.Orders.BumpOrder(order.Id);

        b.Orders.ReconcileFeed([FeedCopy(order)]);
        b.Render();

        Assert.Empty(b.Orders.GetActiveOrders());
        Assert.Empty(b.Cards);
    }

    [Fact]
    public void ReconcileFeed_DoesNotResurrectADeletedOrder()
    {
        var b = new Board("LiveOps");
        var order = MakeOrder("502");
        b.Orders.AddOrder(order);
        b.Orders.DeleteOrder(order.Id);

        b.Orders.ReconcileFeed([FeedCopy(order)]);
        b.Render();

        Assert.Empty(b.Orders.GetActiveOrders());
        Assert.Single(b.Orders.GetDeletedOrders());
    }

    [Fact]
    public void ReconcileFeed_KeepsPrinterLinesTheSnapshotOmits()
    {
        // A StationFilter narrows the DB rows; the printer ticket's other lines are still owed.
        var b = new Board("LiveOps");
        var order = MakeOrder("503");                 // Burger + Fries
        b.Orders.AddOrder(order);

        var partial = FeedCopy(order);
        partial.Items.RemoveAt(1);                    // snapshot only returns Burger
        b.Orders.ReconcileFeed([partial]);

        var live = Assert.Single(b.Orders.GetActiveOrders());
        Assert.Equal(2, live.Items.Count);
        Assert.Contains(live.Items, i => i.Name == "Fries");
    }

    [Fact]
    public void FeedAddingALine_UpdatesAnAlreadyRenderedCard()
    {
        var b = new Board("LiveOps");
        var order = MakeOrder("504");
        b.Orders.AddOrder(order);
        b.Render();
        Assert.Equal(2, b.Cards[0].AllItems.Count);

        var grown = FeedCopy(order);
        grown.Items.Add(new OrderItem { Name = "Shake", Quantity = 1 });
        b.Orders.ReconcileFeed([grown]);
        b.Render();

        Assert.Equal(3, b.Cards[0].AllItems.Count);   // card was reused, not rebuilt
        Assert.Contains(b.Cards[0].AllItems, i => i.Item.Name == "Shake");
    }
}
