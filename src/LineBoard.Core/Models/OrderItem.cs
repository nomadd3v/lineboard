namespace LineBoard.Core.Models;

public class OrderItem
{
    public required string Name { get; set; }
    public int Quantity { get; set; } = 1;
    public string? Modifiers { get; set; }

    /// <summary>
    /// Seat this line belongs to, from a "SEAT 2" / "ASIENTO 2" grouping header on the ticket.
    /// Null when the ticket has no seat structure. The brief ranks seat grouping above server
    /// name in the ticket hierarchy: it must read as a HEADER over the seat's items, never as
    /// another menu line.
    /// </summary>
    public string? SeatLabel { get; set; }

    // ── DB back-channel fields (POS feed). ──
    /// <summary>The line was voided, or the parent order was voided. Pull the line off the rail.</summary>
    public bool IsVoided { get; set; }
    /// <summary>Held line that has not fired yet.</summary>
    public bool IsHeld { get; set; }
    /// <summary>KitchenPrintStatuses shows isPrinted — the line reached the kitchen printer.</summary>
    public bool IsPrinted { get; set; }
    /// <summary>Stable POS line-item id used to preserve local completion state across reordering.</summary>
    public string? PosItemId { get; set; }

    public bool IsBumped { get; set; } = false;
    /// <summary>Touch workflow stage. IsBumped remains for bump-bar compatibility.</summary>
    public int CompletionStage { get; set; } = 0; // 0 new, 1 kitchen done, 2 expo verified
    public List<int> ModifierCompletionStages { get; set; } = [];

    public string[] ModifierList =>
        string.IsNullOrEmpty(Modifiers)
            ? []
            : Modifiers.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
