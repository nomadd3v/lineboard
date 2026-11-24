using System.Text.Json;
using System.Text.Json.Serialization;
using LineBoard.Core.Enums;
using LineBoard.Core.Models;
using LineBoard.Core.Settings;

namespace LineBoard.Core.Relay;

// ── Browser board relay: the wire format between the Windows KDS and a browser board ──────────
//
// The Windows KDS is the ONE source of truth. A browser board (src/LineBoard.Browser, Avalonia on
// WebAssembly) is a remote screen: it renders the snapshot it is sent and turns every bump,
// recall and item tap into a BoardCommand that the KDS applies to its real OrderService. It never
// holds orders of its own, never reads a printer, a file or a POS database.
//
// Everything goes through RelayJsonContext (source-generated). A trimmed WebAssembly publish has
// reflection-based System.Text.Json switched OFF, so a reflection call that works in the test
// host would throw in the browser. Use BoardRelayJson, never JsonSerializer with bare options.

/// <summary>Server -> browser: the whole board, sent when it changes and as a heartbeat.</summary>
public sealed class BoardSnapshot
{
    /// <summary>Bumped if the shape changes incompatibly; the browser shows a fault on mismatch.</summary>
    public int Version { get; set; } = BoardRelayJson.ProtocolVersion;

    /// <summary>The KDS clock when this was sent. The browser uses it to correct for clock skew
    /// so ticket timers read the same on both screens.</summary>
    public DateTime ServerNowUtc { get; set; }

    /// <summary>Active orders (New / In Progress), in the KDS's own GetActiveOrders order.</summary>
    public List<KdsOrder> Orders { get; set; } = [];

    /// <summary>The trash (restorable), newest last - same as OrderService.GetDeletedOrders.</summary>
    public List<KdsOrder> Deleted { get; set; } = [];

    public List<AllDayCount> AllDay { get; set; } = [];

    /// <summary>The board-relevant settings, deep-copied with secrets stripped (see Sanitize).</summary>
    public KdsSettings Settings { get; set; } = new();

    public RelayLicense License { get; set; } = new();

    public RelayHealth Health { get; set; } = new();
}

public sealed class AllDayCount
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

/// <summary>The KDS's licence state, shown as-is on the browser board (licensed-by-server).</summary>
public sealed class RelayLicense
{
    public string State { get; set; } = "Unlicensed";
    public string? Customer { get; set; }
    public DateOnly? Expires { get; set; }
    public string Watermark { get; set; } = "";
    public bool Blocked { get; set; }
}

/// <summary>The KDS's printer-listener health, so the browser shows the same fault banner.</summary>
public sealed class RelayHealth
{
    public bool ListenerOk { get; set; } = true;
    public string? ListenerError { get; set; }
}

/// <summary>Browser -> server: one board action, applied to the KDS's real OrderService.</summary>
public sealed class BoardCommand
{
    public string Op { get; set; } = "";
    public Guid OrderId { get; set; }
    public int ItemIndex { get; set; } = -1;
    public int ModifierIndex { get; set; } = -1;
    public OrderStatus? Status { get; set; }
}

/// <summary>The commands a browser board may send. Anything else is ignored by the KDS.</summary>
public static class BoardOps
{
    public const string Bump            = "bump";
    public const string Recall          = "recall";
    public const string Status          = "status";
    public const string Delete          = "delete";
    public const string Restore         = "restore";
    public const string ClearDeleted    = "clearDeleted";
    public const string BumpItem        = "bumpItem";
    public const string AdvanceItem     = "advanceItem";
    public const string AdvanceModifier = "advanceModifier";
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    IgnoreReadOnlyProperties = true,          // KdsOrder.Elapsed, OrderItem.ModifierList are derived
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BoardSnapshot))]
[JsonSerializable(typeof(BoardCommand))]
[JsonSerializable(typeof(KdsSettings))]
internal partial class RelayJsonContext : JsonSerializerContext;

public static class BoardRelayJson
{
    public const int ProtocolVersion = 1;

    public static string Serialize(BoardSnapshot snapshot)
        => JsonSerializer.Serialize(snapshot, RelayJsonContext.Default.BoardSnapshot);

    public static BoardSnapshot? DeserializeSnapshot(string json)
        => JsonSerializer.Deserialize(json, RelayJsonContext.Default.BoardSnapshot);

    public static string Serialize(BoardCommand command)
        => JsonSerializer.Serialize(command, RelayJsonContext.Default.BoardCommand);

    public static BoardCommand? DeserializeCommand(string json)
        => JsonSerializer.Deserialize(json, RelayJsonContext.Default.BoardCommand);

    public static string Serialize(KdsSettings settings)
        => JsonSerializer.Serialize(settings, RelayJsonContext.Default.KdsSettings);

    /// <summary>
    /// A deep copy of the live settings that is safe to put on the LAN. The live object is never
    /// mutated (the UI thread owns it). The whole POS database block is replaced: the browser
    /// board needs none of it, and it is where a reader password could be sitting in a lab
    /// settings.json.
    /// </summary>
    public static KdsSettings Sanitize(KdsSettings live)
    {
        var copy = JsonSerializer.Deserialize(
                       JsonSerializer.Serialize(live, RelayJsonContext.Default.KdsSettings),
                       RelayJsonContext.Default.KdsSettings) ?? new KdsSettings();
        copy.PosFeed = new PosFeedSettings
        {
            Enabled  = live.PosFeed?.Enabled ?? false,
            Host     = "",
            Database = "",
            User     = "",
            Password = "",
            PasswordEnvironmentVariable = "",
        };
        // The PIN hashes never leave the KDS: a hash of a 4-6 digit PIN is brute-forced offline
        // in minutes, so a browser holding one effectively holds the PIN.
        copy.BoardPinHash = "";
        copy.AdminPinHash = "";
        copy.AdminResetUsedBucket = 0;
        return copy;
    }
}
