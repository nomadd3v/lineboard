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

public class OrderCardViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Refresh only the time-driven display (elapsed timer + warning/overdue state) without
    /// recreating the card. The per-second tick calls this on the existing cards instead of
    /// rebuilding the whole collection, so the UI doesn't re-layout/re-render every card each
    /// second (which pegged the GPU-less kiosk).
    /// </summary>
    // LEVER A (2026-10-17, Fire TV): the clock tick used to raise five notifications per card per
    // second; four of them (band + status) only ever change at the 5 / 10 minute marks, yet every
    // tick re-ran their bindings and the style selectors behind them on every card. Now the tick
    // raises ElapsedDisplay alone unless the band actually moved. Cached here, not derived, so a
    // card built mid-band still notifies correctly on its first real change.
    private bool _tickWarning, _tickOverdue;
    private string _tickStatus = "";
    private bool _tickShowHeader;
    private bool _tickPrimed;

    public void RefreshElapsed()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ElapsedDisplay)));
        bool w = IsWarning, o = IsOverdue; string st = StatusDisplay; bool sh = ShowStatusHeader;
        if (!_tickPrimed || w != _tickWarning || o != _tickOverdue || st != _tickStatus || sh != _tickShowHeader)
        {
            _tickPrimed = true; _tickWarning = w; _tickOverdue = o; _tickStatus = st; _tickShowHeader = sh;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsWarning)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOverdue)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplay)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowStatusHeader)));
            NotifyCue();
        }
        ObserveProds();   // after the band bindings moved, so a flash eases into the NEW colour
    }

    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <summary>
    /// Update interaction state (selection / item focus / scroll / item-bump results) IN PLACE,
    /// without recreating the card. This lets the ViewModel change item focus or bump an item by
    /// touching only the one selected card, instead of rebuilding the whole board — which made every
    /// Down/bump-item keypress re-render ~60 cards and left the kiosk unresponsive at ~50 active.
    /// </summary>
    public void UpdateState(bool isSelected, int scrollOffset, int selectedItemIndex)
    {
        IsSelected        = isSelected;
        ScrollOffset      = scrollOffset;
        SetSelectedItem(selectedItemIndex);                    // OneWay → ListBox moves the highlight & scrolls it into view
        foreach (var line in AllItems) line.Refresh();          // re-read IsBumped IN PLACE — no ItemsSource rebind / container teardown
        _lastCompletionSignature = CompletionSignature();
        OnChanged(nameof(BumpedItemCount));
        OnChanged(nameof(AllItemsBumped));
        OnChanged(nameof(AllLinesKitchenDone));
        OnChanged(nameof(AllLinesExpoVerified));
        OnChanged(nameof(CanBumpOrder));
        OnChanged(nameof(BumpHelperDisplay));
        OnChanged(nameof(CanScrollUp));
        OnChanged(nameof(CanScrollDown));
    }

    /// <summary>
    /// Bring a CACHED card up to date with the current board state without recreating it.
    /// The incremental rebuild reuses one card VM per order for the order's whole life
    /// (the per-ticket-view model: a ticket owns its view from arrival to bump), so everything a
    /// rebuild used to bake into the constructor must be updatable here. Raises
    /// PropertyChanged only for values that actually changed — a no-op sync is free.
    /// </summary>
    public void SyncFrom(bool isSelected, int scrollOffset, int selectedItemIndex,
        int cardNumber, int totalCards,
        int warningMinutes, int overdueMinutes, bool isTwoTouchBump,
        string stationRole = "Kitchen", bool requireAllItemsToBump = false,
        int timerPopSeconds = 0, bool ageFlashEnabled = false)
    {
        _timerPopSeconds = timerPopSeconds;
        _ageFlashEnabled = ageFlashEnabled;
        if (_isSelected != isSelected)               IsSelected = isSelected;
        if (_scrollOffset != scrollOffset)           ScrollOffset = scrollOffset;
        if (_selectedItem != selectedItemIndex)      SetSelectedItem(selectedItemIndex);

        if (_cardNumber != cardNumber || _totalCards != totalCards)
        {
            _cardNumber = cardNumber;
            _totalCards = totalCards;
            OnChanged(nameof(CardNumber));
            OnChanged(nameof(TotalCards));
            OnChanged(nameof(CardPositionDisplay));
        }

        if (_warningMinutes != warningMinutes || _overdueMinutes != overdueMinutes)
        {
            _warningMinutes = warningMinutes;
            _overdueMinutes = overdueMinutes;
            OnChanged(nameof(IsWarning));
            OnChanged(nameof(IsOverdue));
            _ageFlash.Rebaseline(Band);   // a Settings change recolours the band; it is not "ageing into" it
        }

        // Status lives on the shared KdsOrder (mutated by OrderService), so the card can't
        // observe it directly — compare against what was last rendered and re-notify the
        // status-derived bindings when it moved (mark in-progress, two-touch, recall).
        if (_isTwoTouchBump != isTwoTouchBump || _lastStatus != _order.Status)
        {
            _isTwoTouchBump = isTwoTouchBump;
            _lastStatus     = _order.Status;
            OnChanged(nameof(Status));
            OnChanged(nameof(IsMarked));
            OnChanged(nameof(IsInProgress));
            OnChanged(nameof(StatusDisplay));
            OnChanged(nameof(ShowStatusHeader));
            NotifyCue();
        }

        if (_stationRole != StationRoleLabels.Name(stationRole))
        {
            _stationRole = StationRoleLabels.Name(stationRole);
            OnChanged(nameof(IsExpoStation));
            OnChanged(nameof(CanBumpOrder));
            OnChanged(nameof(BumpHelperDisplay));
        }

        if (_requireAllItemsToBump != requireAllItemsToBump)
        {
            _requireAllItemsToBump = requireAllItemsToBump;
            OnChanged(nameof(CanBumpOrder));
            OnChanged(nameof(BumpHelperDisplay));
        }

        // The DB feed can add or remove lines on an order whose card is already rendered. AllItems
        // is built once in the constructor, so without this the card keeps showing the old list
        // while CanBumpOrder reads the live one - with RequireAllItemsToBump on, a ticket could
        // become un-bumpable for a line the operator could not see.
        // A carried-over part shows a SUBSET of the lines, so compare against the order shape
        // the lines were built from, not against AllItems.Count. A changed shape drops back to
        // the whole ticket; the board re-plans the split from fresh measurements.
        if (ItemShape() != _builtShape)
        {
            if (_part is not null && !IsSpacer) _part = null;
            RebuildItemLines();
            SetSelectedItem(_selectedItem);
            OnChanged(nameof(AllItems));
            OnChanged(nameof(CanScrollDown));
            OnChanged(nameof(ShowFooter));
        }

        var completionSignature = CompletionSignature();
        if (_lastCompletionSignature != completionSignature)
        {
            _lastCompletionSignature = completionSignature;
            foreach (var line in AllItems) line.Refresh();
            OnChanged(nameof(BumpedItemCount));
            OnChanged(nameof(AllItemsBumped));
            OnChanged(nameof(AllLinesKitchenDone));
            OnChanged(nameof(AllLinesExpoVerified));
            OnChanged(nameof(CanBumpOrder));
            OnChanged(nameof(BumpHelperDisplay));
        }

        ObserveProds();
    }

    public const int MaxVisibleItems = 8;

    private readonly KdsOrder _order;
    private int _warningMinutes;
    private int _overdueMinutes;
    private bool _isTwoTouchBump;
    private bool _requireAllItemsToBump;
    private string _stationRole;
    private string _lastCompletionSignature;
    private OrderStatus _lastStatus;

    // One-shot prods (TicketProds): the gates remember where this card already is, so a prod
    // fires once per boundary and never on construction (restore / recall make a NEW card).
    private readonly TimerPopGate _timerPop = new();
    private readonly AgeFlashGate _ageFlash = new();
    private int _timerPopSeconds;      // 0 = off
    private bool _ageFlashEnabled;
    /// <summary>Moves (starts at 1) each time the timer pop should play. The view reacts to the change.</summary>
    public int TimerPopToken { get; private set; } = 1;
    /// <summary>Moves (starts at 1) each time the band should flash a colour change.</summary>
    public int AgeFlashToken { get; private set; } = 1;
    public UrgencyBand Band => TicketProds.Band(IsRush, IsWarning, IsOverdue);

    public OrderCardViewModel(KdsOrder order, bool isSelected = false, int scrollOffset = 0,
        int cardNumber = 0, int totalCards = 0,
        int warningMinutes = 5, int overdueMinutes = 10,
        int selectedItemIndex = -1, bool isTwoTouchBump = false,
        string stationRole = "Kitchen", bool requireAllItemsToBump = false,
        int timerPopSeconds = 0, bool ageFlashEnabled = false,
        TicketPart? part = null, int partIndex = 0, int partCount = 1)
    {
        _order = order;
        _timerPopSeconds = timerPopSeconds;
        _ageFlashEnabled = ageFlashEnabled;
        _warningMinutes = warningMinutes;
        _overdueMinutes = overdueMinutes;
        _isTwoTouchBump = isTwoTouchBump;
        _requireAllItemsToBump = requireAllItemsToBump;
        _lastStatus = order.Status;
        _stationRole = StationRoleLabels.Name(stationRole);
        IsSelected = isSelected;
        ScrollOffset = scrollOffset;
        _cardNumber = cardNumber;
        _totalCards = totalCards;
        _part = part;
        _partIndex = partIndex;
        _partCount = Math.Max(1, partCount);
        // Build the item lines ONCE. This list reference is stable for the life of the card, so the
        // ListBox keeps its containers across in-place updates; only a line's IsBumped notification
        // re-evaluates its strike/opacity. (The card itself is recreated on a full board rebuild.)
        RebuildItemLines();
        SetSelectedItem(selectedItemIndex);
        _lastCompletionSignature = CompletionSignature();
        ObserveProds();   // baseline only: a card never pops or flashes the moment it is built
    }

    /// <summary>
    /// Advance both prod gates against the card's current age / band and move the matching token
    /// when one fires. Called from every refresh path; the gates make a double call in one tick free.
    /// </summary>
    private void ObserveProds()
    {
        if (_timerPop.Observe(_order.Elapsed.TotalSeconds, _timerPopSeconds))
        {
            TimerPopToken++;
            OnChanged(nameof(TimerPopToken));
        }
        if (_ageFlash.Observe(Band, _ageFlashEnabled))
        {
            AgeFlashToken++;
            OnChanged(nameof(AgeFlashToken));
        }
    }

    public Guid Id => _order.Id;
    /// <summary>The whole ticket's lines (a carried-over part shows only some of them).</summary>
    public IReadOnlyList<OrderItem> OrderItems => _order.Items;
    public string OrderNumber => _order.OrderNumber;
    public string? ServerName => _order.ServerName;
    public string? Destination => _order.Destination;
    // Backing fields (not auto-props) so SyncFrom can update numbering in place on a retained
    // card — a bump/arrival renumbers every card, and that must be a cheap text notify, not a
    // card rebuild. Setters are private; the ViewModel drives them only through SyncFrom.
    private int _cardNumber;
    private int _totalCards;
    public int CardNumber => _cardNumber;
    public int TotalCards => _totalCards;
    public string CardPositionDisplay => $"{CardNumber}/{TotalCards}";
    public string OrderTimeDisplay => _order.CreatedAt.ToLocalTime().ToString("h:mm tt");
    public string OrderHeaderDisplay => string.IsNullOrWhiteSpace(Destination)
        ? $"ORDER {OrderNumber}"
        : $"ORDER {OrderNumber} • {Destination}";
    // For a card too narrow to carry both (a portrait tablet's 180px ticket): the destination
    // alone, because it is hierarchy #2 and the ticket number #6. The number moves to the
    // band's second row. Falls back to ORDER n when the ticket named no destination.
    public string CompactHeaderDisplay => string.IsNullOrWhiteSpace(Destination)
        ? $"ORDER {OrderNumber}"
        : Destination;
    // Every approved mockup sets the ticket's STRUCTURAL labels (destination, server) in caps,
    // regardless of how the POS cased them on the wire — it is what separates them from the
    // menu text below. Avalonia has no text-transform, so the casing lives here.
    public string DestinationDisplay => Destination?.ToUpperInvariant() ?? "";
    public string ServerDisplay => ServerName?.ToUpperInvariant() ?? "";
    public string TerminalHeaderDisplay => string.IsNullOrWhiteSpace(Destination)
        ? $"#{OrderNumber}"
        : $"#{OrderNumber}  {Destination.ToUpperInvariant()}";
    public string TerminalOperatorDisplay => string.IsNullOrWhiteSpace(ServerName)
        ? "KITCHEN"
        : ServerName.ToUpperInvariant();
    // A standalone "*** REMAKE ***" ticket line now sets IsRemake at parse time; the text scan
    // below still catches a remake called out inside an item or modifier name.
    public bool HasRemake => _order.IsRemake
        || ContainsRemake(OrderNumber)
        || ContainsRemake(ServerName)
        || ContainsRemake(Destination)
        || _order.Items.Any(item => ContainsRemake(item.Name)
            || item.ModifierList.Any(ContainsRemake));
    private static bool ContainsRemake(string? value) =>
        value?.Contains("remake", StringComparison.OrdinalIgnoreCase) == true;
    public OrderStatus Status => _order.Status;
    public OrderPriority Priority => _order.Priority;
    public bool IsRush => _order.Priority == OrderPriority.Rush;
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; private set { _isSelected = value; OnChanged(nameof(IsSelected)); } }
    /// <summary>LEVER B: left the board but not torn down yet (hidden; see RenderBudget.DeferTeardown).</summary>
    private bool _isRetired;
    public bool IsRetired { get => _isRetired; set { if (_isRetired == value) return; _isRetired = value; OnChanged(nameof(IsRetired)); } }
    private int _scrollOffset;
    public int ScrollOffset { get => _scrollOffset; private set { _scrollOffset = value; OnChanged(nameof(ScrollOffset)); } }
    public string ElapsedDisplay => FormatElapsed(_order.Elapsed);

    public bool IsOverdue => _order.Elapsed.TotalMinutes >= _overdueMinutes;
    public bool IsWarning => _order.Elapsed.TotalMinutes >= _warningMinutes && !IsOverdue;
    public string StatusDisplay => IsOverdue ? "OVERDUE" : IsWarning ? "WARNING" : IsRush ? "RUSH" : IsInProgress ? "IN PROGRESS" : "ACTIVE";
    public bool ShowStatusHeader => IsOverdue || IsWarning || IsRush || IsInProgress;

    // Non-colour cue (a11y 1.4.1): late and started tickets say so in words, not only by colour.
    public string CueTag => IsOverdue ? "LATE" : IsInProgress ? "STARTED" : "";
    public bool HasCueTag => CueTag.Length > 0;
    public string CueTagSuffix => HasCueTag ? "  " + CueTag : "";
    private void NotifyCue()
    {
        OnChanged(nameof(CueTag)); OnChanged(nameof(HasCueTag)); OnChanged(nameof(CueTagSuffix));
    }

    // ── DB back-channel display (POS feed). All false/empty under the printer feed. ──
    public bool HasOrderType => !string.IsNullOrEmpty(_order.OrderTypeLabel);
    /// <summary>Two spaces between destination and order type when both are present (Fleet header line 2), else empty.</summary>
    public string OrderTypeGap => HasOrderType && !string.IsNullOrWhiteSpace(Destination) ? "  " : "";
    public string OrderTypeLabel => _order.OrderTypeLabel ?? "";
    public bool IsPaid => _order.IsPaid;
    public bool IsHeld => _order.IsHeld;
    public bool IsFired => _order.IsFired;
    public bool IsVoided => _order.IsVoided;
    /// <summary>The live-state footer pill, ranked PAID &gt; VOID &gt; HELD &gt; FIRED. Null → fall back to StatusDisplay.</summary>
    public string? LiveStatePill => IsPaid ? "PAID" : IsVoided ? "VOID" : IsHeld ? "HELD" : IsFired ? "FIRED" : null;
    public bool HasLiveStatePill => LiveStatePill is not null;
    public string PillDisplay => LiveStatePill ?? StatusDisplay;
    public bool PillIsPaid  => LiveStatePill == "PAID";
    public bool PillIsVoid  => LiveStatePill == "VOID";
    public bool PillIsHeld  => LiveStatePill == "HELD";
    public bool PillIsFired => LiveStatePill == "FIRED";

    // Two-touch: amber "marked" state only when TwoTouchBump is enabled
    public bool IsMarked => _isTwoTouchBump && _order.Status == OrderStatus.InProgress;

    // "In progress" (e.g. via the In-Progress key) — shown regardless of two-touch.
    public bool IsInProgress => _order.Status == OrderStatus.InProgress;

    // Cook time / round metadata
    public string CookTimeDisplay => _order.CookTimeMinutes.HasValue ? $"{_order.CookTimeMinutes}m" : "";
    public bool HasCookTime => _order.CookTimeMinutes.HasValue;
    public int? RoundNumber => _order.RoundNumber;
    public bool HasRound => _order.RoundNumber.HasValue;

    // Item-level bump state
    // The board tracks item focus as an index into the ORDER's items; a carried-over part shows
    // only some of them, so the ListBox index is that item's position on THIS part (-1 when the
    // focused dish is on another part). Continuation pieces never take the highlight.
    private int _selectedItem = -1;
    private int _selectedItemIndex = -1;
    public int SelectedItemIndex => _selectedItemIndex;
    private void SetSelectedItem(int orderItemIndex)
    {
        _selectedItem = orderItemIndex;
        var local = -1;
        if (orderItemIndex >= 0)
            for (int i = 0; i < AllItems.Count; i++)
                if (AllItems[i].Index == orderItemIndex && !AllItems[i].IsContinuation) { local = i; break; }
        _selectedItemIndex = local;
        OnChanged(nameof(SelectedItemIndex));
        foreach (var l in AllItems) l.IsSelected = l.Index == _selectedItemIndex;
    }
    public int BumpedItemCount => _order.Items.Count(i => i.IsBumped);
    public bool AllItemsBumped => _order.Items.Count > 0 && _order.Items.All(i => i.IsBumped);
    public bool AllLinesKitchenDone => _order.Items.Count > 0 && _order.Items.All(i =>
        i.CompletionStage >= 1 && Enumerable.Range(0, i.ModifierList.Length).All(m =>
            m < i.ModifierCompletionStages.Count && i.ModifierCompletionStages[m] >= 1));
    public bool AllLinesExpoVerified => _order.Items.Count > 0 && _order.Items.All(i =>
        i.CompletionStage == 2 && Enumerable.Range(0, i.ModifierList.Length).All(m =>
            m < i.ModifierCompletionStages.Count && i.ModifierCompletionStages[m] == 2));
    public bool IsExpoStation => _stationRole == "EXPO";
    // Bump gating, in order:
    //  - an order with no lines has nothing left to complete, so it is always bumpable (without
    //    this the AllLines* guards, which require Items.Count > 0, leave an item-less card
    //    permanently un-bumpable and a touch-only skin cannot clear it at all);
    //  - RequireAllItemsToBump OFF (the default) means one tap clears the ticket, matching what
    //    a bump bar has always done;
    //  - ON keeps the expo workflow: every item (and modifier) must be checked first.
    public bool CanBumpOrder => _order.Items.Count == 0
        || !_requireAllItemsToBump
        || (IsExpoStation ? AllLinesExpoVerified : AllLinesKitchenDone);
    public string BumpTitleDisplay => "BUMP ORDER";
    public string BumpHelperDisplay => CanBumpOrder
        ? "READY TO BUMP"
        : IsExpoStation && AllLinesKitchenDone
            ? "AWAITING EXPO VERIFICATION"
            : "COMPLETE ALL ITEMS TO BUMP";

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(AllItems))]
    private void RebuildItemLines()
    {
        var items = _order.Items;
        var lines = _part is null
            ? items.Select((item, idx) => new ItemLineViewModel(_order.Id, idx, item)).ToList()
            : _part.Segments.Where(seg => seg.ItemIndex >= 0 && seg.ItemIndex < items.Count)
                .Select(seg => new ItemLineViewModel(_order.Id, seg.ItemIndex, items[seg.ItemIndex],
                    seg.ModifierStart, seg.ModifierCount, seg.IsContinuation)).ToList();

        // Seat grouping: a header renders only where the seat CHANGES (judged over the WHOLE
        // order, so a part that starts mid-run does not invent one), once above its run of items
        // instead of repeating on each line. A continuation piece never repeats it.
        foreach (var line in lines)
        {
            var seat = line.Item.SeatLabel;
            var previousSeat = line.Index > 0 ? items[line.Index - 1].SeatLabel : null;
            line.SeatHeader = !line.IsContinuation && !string.IsNullOrEmpty(seat) && seat != previousSeat ? seat : null;
        }
        AllItems = lines;
        foreach (var l in lines) l.IsSelected = l.Index == _selectedItemIndex;
        _builtShape = ItemShape();
    }

    private string _builtShape = "";
    private string ItemShape() => string.Join(",", _order.Items.Select(i => i.ModifierList.Length));

    // ── Long tickets carry over (2026-10-05) ────────────────────────────────────────────────
    // A ticket too tall for the card is rendered as PARTS in consecutive board slots. Every part
    // is a card VM over the SAME KdsOrder, so bump / taps / recall / selection / timer pop / age
    // flash / urgency all read the one ticket; only the lines shown differ. Only the last part
    // carries the BUMP footer (see TicketSplitter).
    private TicketPart? _part;
    private int _partIndex;
    private int _partCount = 1;

    /// <summary>0-based part number; 0 for an unsplit ticket.</summary>
    public int PartIndex => _partIndex;
    public int PartCount => _partCount;
    public bool IsSplit => _partCount > 1;
    public bool IsContinuationPart => _partIndex > 0;
    public bool IsLastPart => _partIndex >= _partCount - 1;
    /// <summary>Earlier parts end flush; the BUMP footer is on the last part only.</summary>
    public bool ShowFooter => IsLastPart;
    /// <summary>"1/2" on the first part, "CONT'D 2/2" on the rest; empty when the ticket is whole.</summary>
    public string PartTagDisplay => !IsSplit ? "" : IsContinuationPart
        ? $"CONT'D {_partIndex + 1}/{_partCount}"
        : $"{_partIndex + 1}/{_partCount}";
    /// <summary>
    /// Band line two. The first part keeps its ticket number and gains " 1/2"; on a continuation
    /// part the number gives way to "CONT'D 2/2" - the compact form, so the tag fits a narrow
    /// (~250px) text-sized card beside the elapsed clock without wrapping the band.
    /// </summary>
    public bool ShowOrderNumber => !IsContinuationPart;
    // Clean Square / Charcoal band title (polish pass 2026-10-15): a ticket with no destination
    // showed an empty band; it now says ORDER #606, and the small "#606" beside the clock hides.
    public string HeaderTitleDisplay => string.IsNullOrWhiteSpace(Destination) ? $"ORDER #{OrderNumber}" : DestinationDisplay;
    public bool ShowMetaOrderNumber => ShowOrderNumber && !string.IsNullOrWhiteSpace(Destination);
    public string FirstPartSuffix => IsSplit && !IsContinuationPart ? $"  1/{_partCount}" : "";
    public string ContinuedTagDisplay => IsContinuationPart ? $"CONT'D {_partIndex + 1}/{_partCount}" : "";
    /// <summary>The slim continuation strip's caption ("↳ 2/4"): parts 2..n of a split ticket drop
    /// the band so they are not read as separate tickets (the owner, 2026-10-17).</summary>
    public string ContinuedMarkDisplay => IsContinuationPart ? $"\u21B3 {_partIndex + 1}/{_partCount}" : "";
    /// <summary>Reconcile key: one card per (order, part); a spacer has its own.</summary>
    public string CardKey => IsSpacer ? _spacerKey! : $"{_order.Id:N}#{_partIndex}";
    /// <summary>The segment plan this card renders (null = the whole ticket).</summary>
    public TicketPart? Part => _part;

    /// <summary>
    /// Move this card to a new part of the plan IN PLACE (the same card VM keeps its timer-pop and
    /// age-flash gates). Rebuilds the lines only when the segments changed.
    /// </summary>
    public void ApplyPart(TicketPart? part, int partIndex, int partCount)
    {
        partCount = Math.Max(1, partCount);
        bool linesChanged = (_part?.Signature ?? "*") != (part?.Signature ?? "*");
        bool shapeChanged = partIndex != _partIndex || partCount != _partCount
                            || (_part?.IsLast ?? true) != (part?.IsLast ?? true);
        _part = part;
        _partIndex = partIndex;
        _partCount = partCount;
        if (linesChanged)
        {
            RebuildItemLines();
            OnChanged(nameof(AllItems));
            SetSelectedItem(_selectedItem);
        }
        if (shapeChanged)
        {
            OnChanged(nameof(PartIndex));
            OnChanged(nameof(PartCount));
            OnChanged(nameof(IsSplit));
            OnChanged(nameof(IsContinuationPart));
            OnChanged(nameof(ContinuedMarkDisplay));
            OnChanged(nameof(IsLastPart));
            OnChanged(nameof(ShowFooter));
            OnChanged(nameof(PartTagDisplay));
            OnChanged(nameof(ShowOrderNumber));
            OnChanged(nameof(ShowMetaOrderNumber));
            OnChanged(nameof(FirstPartSuffix));
            OnChanged(nameof(ContinuedTagDisplay));
        }
    }

    // ── Spacer: an invisible slot that pushes a split ticket onto the next page ──────────────
    private string? _spacerKey;
    public bool IsSpacer => _spacerKey is not null;
    /// <summary>Spacer height: a whole column in column flow, 0 in row flow.</summary>
    public double SpacerHeight { get; private set; }
    /// <summary>Spacer width: exactly one card slot (card + its margins), as measured.</summary>
    public double SpacerWidth { get; private set; }

    public static OrderCardViewModel Spacer(string key, double width, double height)
    {
        var vm = new OrderCardViewModel(new KdsOrder { OrderNumber = "" }) { _spacerKey = key };
        vm.SpacerWidth = width;
        vm.SpacerHeight = height;
        return vm;
    }

    public void ResizeSpacer(double width, double height)
    {
        if (Math.Abs(SpacerWidth - width) > 0.01) { SpacerWidth = width; OnChanged(nameof(SpacerWidth)); }
        if (Math.Abs(SpacerHeight - height) > 0.01) { SpacerHeight = height; OnChanged(nameof(SpacerHeight)); }
    }

    private string CompletionSignature() => string.Join("|", _order.Items.Select(i =>
        $"{i.CompletionStage}:{string.Join(',', i.ModifierCompletionStages)}:{i.IsBumped}"));

    // Full item list for the card's scrolling ListBox — a STABLE reference built once in the ctor.
    // The ListBox owns scrolling and scroll-into-view (variable-height items with any number of
    // modifier lines can't clip the way the fixed count-window used to); SelectedItemIndex is bound
    // to the ListBox's SelectedIndex and it follows focus into view. Bump state changes flow through
    // each line's own PropertyChanged (see ItemLineViewModel.Refresh), never a whole-list rebind.
    public IReadOnlyList<ItemLineViewModel> AllItems { get; private set; }

    public bool CanScrollUp => ScrollOffset > 0;
    // Show the ▼ button only while items remain below the current full window. Once the last
    // window-full is on screen (offset == itemCount - MaxVisibleItems) there is nothing more
    // to reveal, so the arrow hides. (The Scroll keys move item focus and scroll regardless.)
    public bool CanScrollDown =>
        _order.Items.Count > MaxVisibleItems && ScrollOffset < _order.Items.Count - MaxVisibleItems;

    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1)
            return $"{(int)elapsed.TotalHours}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        return $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
    }
}
