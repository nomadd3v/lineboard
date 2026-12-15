using System.ComponentModel;
using LineBoard.Core.Enums;
using LineBoard.Core.Layout;
using LineBoard.Core.Models;
using LineBoard.Core.Services;

namespace LineBoard.Core.ViewModels;

/// <summary>
/// One item line in a card's ListBox, held in a STABLE per-card collection. Bumping an item or
/// moving item focus mutates the line in place — <see cref="Refresh"/> raises PropertyChanged so the
/// strike-through/opacity re-evaluate — instead of rebinding the whole ItemsSource. Rebinding tore
/// down and rebuilt every row on each keypress, which wedged the GPU-less kiosk. OrderItem is a plain
/// POCO (no change notification), so this line VM owns the notification the item template needs.
/// </summary>
public class ItemLineViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public int Index { get; }
    public Guid OrderId { get; }
    public OrderItem Item { get; }
    public ItemLineViewModel(Guid orderId, int index, OrderItem item)
        : this(orderId, index, item, 0, int.MaxValue, false) { }
    public ItemLineViewModel(int index, OrderItem item) : this(Guid.Empty, index, item) { }

    /// <summary>
    /// A SEGMENT of a dish for a carried-over ticket: modifiers [modifierStart, +modifierCount)
    /// only. The modifier rows keep their ORIGINAL indices, so a tap on a continuation card
    /// advances the same modifier on the shared order. A continuation segment repeats the dish
    /// name with "(cont.)" (<see cref="NameDisplay"/>).
    /// </summary>
    public ItemLineViewModel(Guid orderId, int index, OrderItem item, int modifierStart, int modifierCount, bool isContinuation)
    {
        OrderId = orderId; Index = index; Item = item;
        IsContinuation = isContinuation;
        var all = item.ModifierList;
        ModifierStart = Math.Clamp(modifierStart, 0, all.Length);
        var count = Math.Clamp(modifierCount, 0, all.Length - ModifierStart);
        Modifiers = Enumerable.Range(ModifierStart, count).Select(modifierIndex =>
            new ModifierLineViewModel(orderId, index, modifierIndex, all[modifierIndex], item)).ToList();
    }

    /// <summary>First modifier index this line shows (0 for a whole dish).</summary>
    public int ModifierStart { get; }
    /// <summary>True for the second and later pieces of a dish cut across cards.</summary>
    public bool IsContinuation { get; }
    /// <summary>The dish name as printed on this line: "(cont.)" on a continuation piece.</summary>
    public string NameDisplay => IsContinuation ? $"{Item.Name} (cont.)" : Item.Name;
    /// <summary>
    /// Seat header shown ABOVE this line. Set once by the card when it builds the list: only the
    /// FIRST item of each seat run carries it, so the header renders once per group rather than
    /// on every line of the group.
    /// </summary>
    public string? SeatHeader { get; internal set; }
    public bool ShowSeatHeader => !string.IsNullOrEmpty(SeatHeader);
    public bool IsBumped => Item.IsBumped;
    public bool IsKitchenDone => Item.CompletionStage == 1;
    public bool IsExpoVerified => Item.CompletionStage == 2;
    // DB back-channel: a voided line is struck + dimmed; combine with expo-verified for the strike.
    public bool IsVoided => Item.IsVoided;
    public bool IsStruck => IsExpoVerified || IsVoided;
    /// <summary>This line is the card's item cursor (SelectedItemIndex). Kept in sync by the card so a lean card can style it without a ListBox.</summary>
    public bool IsSelected { get => _isSelected; internal set { if (_isSelected == value) return; _isSelected = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected))); } }
    private bool _isSelected;
    public string StageDisplay => IsVoided ? "VOID" : IsExpoVerified ? "EXPO VERIFIED" : IsKitchenDone ? "KITCHEN DONE" : "NEW";
    public string CheckDisplay => IsExpoVerified ? "✓✓" : IsKitchenDone ? "✓" : "□";
    public IReadOnlyList<ModifierLineViewModel> Modifiers { get; }
    /// <summary>Re-read bump state from the model without recreating the row / its containers.</summary>
    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsBumped)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsKitchenDone)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpoVerified)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StageDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckDisplay)));
        foreach (var modifier in Modifiers) modifier.Refresh();
    }
}

public class ModifierLineViewModel : INotifyPropertyChanged
{
    private readonly OrderItem _item;
    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid OrderId { get; }
    public int ItemIndex { get; }
    public int ModifierIndex { get; }
    public string Text { get; }
    public ModifierLineViewModel(Guid orderId, int itemIndex, int modifierIndex, string text, OrderItem item)
    { OrderId = orderId; ItemIndex = itemIndex; ModifierIndex = modifierIndex; Text = text; _item = item; }
    /// <summary>
    /// What this modifier actually instructs, or null for a plain build component. Each skin
    /// supplies its own neutral glyph for the null case, so the phosphor board keeps its ">"
    /// gutter while the card boards keep "+".
    /// </summary>
    public string? SemanticMark => ModifierSemantics.MarkFor(Text);
    /// <summary>Gutter mark for skins whose neutral glyph is "+" (amber terminal, dark cards).</summary>
    public string PlusMark => SemanticMark ?? ModifierSemantics.Add;
    /// <summary>Gutter mark for green phosphor, whose neutral glyph is ">".</summary>
    public string ChevronMark => SemanticMark ?? ">";
    /// <summary>True for a removal / allergy line — the two a cook must not misread.</summary>
    public bool IsCritical => SemanticMark is ModifierSemantics.Remove or ModifierSemantics.Allergen;
    /// <summary>An allergy line: Clean Square / Charcoal highlight it until it is done.</summary>
    public bool IsAllergen => SemanticMark == ModifierSemantics.Allergen;

    private int Stage => ModifierIndex < _item.ModifierCompletionStages.Count
        ? _item.ModifierCompletionStages[ModifierIndex] : 0;
    public bool IsKitchenDone => Stage == 1;
    public bool IsExpoVerified => Stage == 2;
    public string StageDisplay => IsExpoVerified ? "EXPO VERIFIED" : IsKitchenDone ? "KITCHEN DONE" : "NEW";
    public string CheckDisplay => IsExpoVerified ? "✓✓" : IsKitchenDone ? "✓" : "□";
    public void Refresh()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsKitchenDone)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpoVerified)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StageDisplay)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckDisplay)));
    }
}
