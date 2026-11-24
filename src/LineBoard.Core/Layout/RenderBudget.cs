namespace LineBoard.Core.Layout;

/// <summary>
/// Low-end renderer budget, set per platform head (AndroidBootstrap); null = no extra cap
/// (Windows/desktop keep the ticket cap only). When set, the queue renders at most this many
/// screens of card columns, x2 for short cards stacking in a column, so a backed-up board on a
/// low-end tablet / TV box builds about what is visible (without the cap, a stress run built 86
/// cards for ~3 visible ones, stalling for up to 3.8 s and growing memory to ~411 MB).
///
/// Lives here, not on KdsViewModel, on purpose: touching a KdsViewModel static from the Android
/// bootstrap ran its static setup before Avalonia's Android dispatcher existed, and the board's
/// 1 s DispatcherTimer then never fired (empty board).
/// </summary>
public static class RenderBudget
{
    public static double? Pages { get; set; }

    /// <summary>
    /// Lean cards: the item list is one text block per line (see LeanItemBlock) instead of the skin's
    /// per-modifier control tree. Set by the Android head: ~12x cheaper per new card on a low-end TV box.
    /// </summary>
    public static bool LeanCards { get; set; }

    /// <summary>
    /// Admit at most this many newly built cards per board rebuild (0 = all at once); the rest
    /// follow on idle-priority passes, one each. Set by the Android head so a bump's own frame
    /// only removes/arranges and never pays for building the ticket that slides into the window.
    /// </summary>
    public static int AdmitPerPass { get; set; }

    /// <summary>No card drop shadows (a blur per card per redraw). Set by low-end heads.</summary>
    public static bool FlatCards { get; set; }

    /// <summary>
    /// Deferred teardown: a card that leaves the board (bump, delete, moved pane) is
    /// HIDDEN in place and torn down on an idle pass instead of removed from the collection
    /// synchronously. Removing a lean card's container costs 50-110 ms on a low-end TV box - most of a
    /// bump's whole rebuild - all of it spent detaching ~26 controls. Off = remove at once.
    /// </summary>
    public static bool DeferTeardown { get; set; } = false;
}
