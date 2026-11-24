using LineBoard.Core.Enums;

namespace LineBoard.Core.Models;

public class KdsOrder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OrderNumber { get; set; }
    public string? ServerName { get; set; }
    public string? Destination { get; set; }
    public OrderStatus Status { get; set; } = OrderStatus.New;
    public OrderPriority Priority { get; set; } = OrderPriority.Normal;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? BumpedAt { get; set; }
    public List<OrderItem> Items { get; set; } = [];
    public int? CookTimeMinutes { get; set; }
    public int? RoundNumber { get; set; }
    public DateTime? FireAtUtc { get; set; }
    public bool IsTicketComplete { get; set; } = false;

    /// <summary>
    /// The ticket carried a standalone remake marker ("*** REMAKE ***", "REMAKE", "<REMAKE>").
    /// Detected from its own line, separately from the order number / server / destination / item /
    /// modifier text, so a remake announced on a line by itself still drives visual state.
    /// </summary>
    public bool IsRemake { get; set; } = false;

    // ── DB back-channel fields (populated by the POS feed; null/false under the
    //    ESC/POS printer listener, which cannot see any of this after a ticket prints). ──
    /// <summary>DINE-IN / TAKEOUT / DELIVERY / PICKUP / BAR, from the POS order type. Null = printer feed / unknown.</summary>
    public string? OrderTypeLabel { get; set; }
    /// <summary>The POS reports a close time — the check is paid/closed.</summary>
    public bool IsPaid { get; set; }
    /// <summary>The order (or an item) is on hold.</summary>
    public bool IsHeld { get; set; }
    /// <summary>Sent/fired to the kitchen (items printed to the station).</summary>
    public bool IsFired { get; set; }
    /// <summary>The whole check was voided.</summary>
    public bool IsVoided { get; set; }
    /// <summary>True when this card is owned by the POS feed (so the reconciler manages it and
    /// leaves printer-listener tickets alone).</summary>
    public bool FromDbFeed { get; set; }
    /// <summary>Stable POS order id used to correlate refreshes without relying on display numbers.</summary>
    public string? PosOrderId { get; set; }

    public TimeSpan Elapsed => (BumpedAt ?? DateTime.UtcNow) - CreatedAt;
}
