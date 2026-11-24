using LineBoard.Core.Enums;

namespace LineBoard.Core.Settings;

public class KdsSettings
{
    public Dictionary<KdsAction, string> ButtonMappings { get; set; } = DefaultMappings();
    public CounterMode Counter1Mode { get; set; } = CounterMode.AllDay;
    public CounterMode Counter2Mode { get; set; } = CounterMode.AllItems;
    public int WarningMinutes { get; set; } = 5;
    public int OverdueMinutes { get; set; } = 10;
    public int PrinterPort { get; set; } = 9100;
    public string PrinterListenAddress { get; set; } = "0.0.0.0";
    public TimeOnly? ShiftResetTime { get; set; }
    public int ItemFontSize { get; set; } = 22;

    /// <summary>
    /// Board zoom, like a browser's. 1.0 renders at the panel's native resolution; 0.6 gives
    /// the board 1/0.6 as many logical pixels, so it fits the ticket count a big restaurant
    /// display shows. This is the only lever that widens tickets on a small panel - lowering
    /// ItemFontSize shrinks TEXT but the card width floors at 180 logical px, so the column
    /// count never changes. Clamped to 0.5-2.0 where it is read.
    /// </summary>
    public double UiScale { get; set; } = 1.0;

    /// <summary>
    /// How tickets pack the board. "Columns" fills top-to-bottom then starts a new column and
    /// the board pages SIDEWAYS - the layout every commercial KDS uses, because a cook reads
    /// one column at a time. "Rows" wraps left-to-right and the board scrolls DOWN, which was
    /// the only behaviour before 2026-09-23 (Charcoal aside) and is kept for boards whose
    /// staff learned it.
    /// </summary>
    public string BoardFlow { get; set; } = "Columns";

    /// <summary>
    /// What a ticket taller than the board does (the owner, 2026-10-05). "CarryOver" (the default)
    /// splits it into continuation cards in the next slots - "CONT'D 2/2" - so nothing on the
    /// board ever scrolls inside a card. "Scroll" keeps the 2026-09-23 behaviour: the card stops
    /// at the board edge and its item list scrolls. Anything unrecognised reads as CarryOver.
    /// </summary>
    public string LongTicketMode { get; set; } = "CarryOver";

    /// <summary>True unless the site chose LONG TICKETS: SCROLL.</summary>
    public static bool IsCarryOverMode(string? mode)
        => !string.Equals(mode, "Scroll", StringComparison.OrdinalIgnoreCase);
    public string ItemColor { get; set; } = "#000000";
    public string ModifierColor { get; set; } = "#CC0000";
    public string CardNormalColor { get; set; } = "#FFFFFF";
    public string ScreenBackgroundColor { get; set; } = "#000000";
    public int ColumnCount { get; set; } = 4;
    /// <summary>Named visual preset. Custom colours remain persisted alongside it.</summary>
    public string ThemePreset { get; set; } = "Fleet";   // default skin since 2026-10-18 (was CleanSquare)
    /// <summary>Touch deployments never require an attached keyboard for configuration.</summary>
    public bool TouchMode { get; set; } = true;
    /// <summary>Controls the meaning of a row tap in the two-stage prep workflow.</summary>
    public string StationRole { get; set; } = "Kitchen";
    /// <summary>Physical ticket flow on this station: oldest ticket begins at the left or right edge.</summary>
    public string OrderDirection { get; set; } = "OldestLeft";
    public int AutoBumpSeconds { get; set; } = 0;
    /// <summary>Timer pop: every TimerPopSeconds of ticket age the clock pops once (scale + accent, ~0.8s).</summary>
    public bool TimerPopEnabled { get; set; } = true;
    /// <summary>Seconds between timer pops, 5-300 in steps of 5. Clamped where it is read.</summary>
    public int TimerPopSeconds { get; set; } = 30;
    /// <summary>Age flash: the header band flashes once when a ticket ages into a more urgent colour.</summary>
    public bool AgeFlashEnabled { get; set; } = true;
    /// <summary>
    /// How long after a card arrived an IDENTICAL ticket (same number, same lines) is still
    /// treated as a reprint and dropped. Beyond it, the same ticket lands as a second card.
    /// <para>
    /// This exists because some POS templates print a CONSTANT footer - one site prints
    /// "Ticket: 0" on every ticket - so the order number carries no identity at all and content
    /// is the only thing separating two cards. Without a window, a genuine second order of the
    /// same items at the same table is silently dropped, which is the worst failure a KDS has.
    /// A reprint/spooler retry arrives seconds later; a real re-order is minutes later.
    /// </para>
    /// <para>
    /// The inverted failure is deliberate and must not be "fixed" back: a reprint that arrives
    /// LATER than this window becomes a second card (duplicate work in the kitchen). A cook
    /// seeing one ticket twice is recoverable; an order that never appears is not. Raise this
    /// setting if a site's spooler retries slowly.
    /// </para>
    /// </summary>
    public int DuplicateWindowSeconds { get; set; } = 120;
    public bool TwoTouchBump { get; set; } = false;
    /// <summary>When true, In-Progress orders pin to a fixed left pane that does not
    /// scroll (the "sticky split"); when false they stay in the single scrolling list.</summary>
    /// <summary>
    /// Show the right-hand QUEUE rail (hybrid-family skins only). Some kitchens want the whole
    /// width for tickets; the rail is informational, so it is a per-site choice rather than
    /// something baked into the skin.
    /// </summary>
    public bool ShowQueueRail { get; set; } = true;

    public bool FrozenPaneEnabled { get; set; } = true;
    public string TicketCompleteText { get; set; } = "";
    public int TicketCompleteTimeoutSecs { get; set; } = 300;
    public bool ArrivalSoundEnabled { get; set; } = true;

    /// <summary>
    /// ALLOW MINIMIZE (the owner, 2026-10-06: "kds needs a setting tick mark for allow to be
    /// minimized"). OFF (default) is the kiosk: full screen, always on top, no way out but the
    /// service chord. ON keeps it full screen with no title bar but drops always-on-top, so
    /// Alt-Tab and the Windows key work, and the board shows a MINIMIZE button. Desktop only;
    /// Android and the browser board ignore it.
    /// </summary>
    public bool AllowMinimize { get; set; } = false;

    /// <summary>
    /// BOTTOM BUTTONS (the owner, 2026-10-16: "we may need a toggle that swaps the top row for some
    /// big touch target buttons on bottom rail"). ON hides the skin's top rail entirely and
    /// replaces the skin's bottom rail with one row of big touch tiles (BUMP / HOLD / RECALL /
    /// DELETED / SETTINGS) plus the open count. Every skin; default off keeps each skin's own rails.
    /// </summary>
    public bool BottomRailButtons { get; set; } = false;
    /// <summary>Serve a settings page on the LAN so the KDS can be configured from a browser.</summary>
    public bool WebSettingsEnabled { get; set; } = true;
    public int WebSettingsPort { get; set; } = 8080;

    /// <summary>
    /// Serve the browser board (an Avalonia WebAssembly copy of this board) at
    /// http://&lt;this KDS&gt;:WebSettingsPort/board/ and relay live orders to it over a WebSocket.
    /// OFF by default: the relay lets a browser bump real tickets, so a production kiosk must
    /// never expose it without someone choosing to (and the BOARD PIN guards it). Set only
    /// from the console Settings screen, never from the LAN settings form (same rule as PrinterPort).
    /// </summary>
    public bool BrowserBoardEnabled { get; set; } = false;

    /// <summary>
    /// The browser board asks for BOARD PIN before it loads (2026-10-05). ON by default. While
    /// required and unset, /board fails closed ("set a board PIN at the KDS"). Anyone at the kiosk
    /// may set, change, clear or un-require it - the kiosk is physically trusted.
    /// </summary>
    public bool BoardPinRequired { get; set; } = true;

    /// <summary>Salted PBKDF2 hash of the board PIN (see Security.PinHasher). Never the PIN itself.</summary>
    public string BoardPinHash { get; set; } = "";

    /// <summary>Moves when the browser board is turned off, which signs every browser out.</summary>
    public int BoardSessionEpoch { get; set; }

    /// <summary>
    /// "Require PIN for admin panel": the LAN settings page (port 8080) asks for the ADMIN PIN
    /// first. OFF by default. Only the kiosk can change it; turning it off needs the current
    /// admin PIN (or a support reset code). The LAN form never reads it.
    /// </summary>
    public bool AdminPinRequired { get; set; } = false;

    /// <summary>Salted PBKDF2 hash of the admin PIN. Separate from the board PIN.</summary>
    public string AdminPinHash { get; set; } = "";

    /// <summary>Issue hour of the last support reset code used, so a code works once.</summary>
    public long AdminResetUsedBucket { get; set; }

    /// <summary>
    /// Optional POS back channel. OFF by default — the ESC/POS printer listener stays
    /// the primary feed. When enabled, a read-only poller enriches the board with what the printer
    /// stream cannot carry: order type, paid/held/fired state, voids pulled after print, and the
    /// live kitchen-print flip. The bundled adapter is a synthetic sample feed; a real POS
    /// adapter implements <c>IPosFeedService</c> (see docs/ARCHITECTURE.md).
    /// </summary>
    public PosFeedSettings PosFeed { get; set; } = new();

    /// <summary>Crash reports + "Send bug report" (see Services/BugReports.cs).</summary>
    public LineBoard.Core.Services.BugReportSettings BugReports { get; set; } = new();

    // ── Per-deployment feature switches (default ON = feature available). Set false to
    //    hide/disable a feature for customers that don't want it. ──────────────────────
    public bool EnableStickySplit { get; set; } = true;   // sticky split (frozen pane) + its toggle
    public bool EnableTwoTouchBump { get; set; } = true;  // two-touch bump + its toggle
    public bool EnableTrash { get; set; } = true;         // Trash button, trash view, ToggleTrash key
    /// <summary>
    /// When true a card can only be bumped once every item (and modifier) has been checked off —
    /// the expo-style workflow. Default FALSE: one tap on BUMP ORDER clears the ticket, which is
    /// how most kitchens run and what a bump bar has always done (the owner, 2026-08-26).
    /// </summary>
    public bool RequireAllItemsToBump { get; set; } = false;

    /// <summary>
    /// ITEM-BY-ITEM BUMP (the owner, 2026-10-18). ON: the Bump Item key strikes the selected ticket's
    /// lines top-down, one per press, and striking the last open line completes the ticket at
    /// once (no extra confirm - Recall is the undo, and it brings the ticket back with that last
    /// line open again). Default FALSE: Bump Item strikes the focused line and the ticket stays
    /// until it is bumped as a whole, as it always has.
    /// </summary>
    public bool ItemByItemBump { get; set; } = false;

    public bool EnableCounter { get; set; } = false;      // all-day counter rail + ToggleCounter key — off until the counter modes are wired into settings
    public bool EnableInProgress { get; set; } = true;    // In-Progress marking (Space)

    public static Dictionary<KdsAction, string> DefaultMappings() => new()
    {
        [KdsAction.PrevCard]      = "Left",
        [KdsAction.NextCard]      = "Right",
        [KdsAction.ScrollUp]      = "Up",
        [KdsAction.ScrollDown]    = "Down",
        [KdsAction.Bump]          = "Return",
        [KdsAction.Recall]        = "Back",
        [KdsAction.InProgress]    = "Space",
        [KdsAction.Delete]        = "Delete",
        [KdsAction.ToggleTrash]   = "T",
        [KdsAction.ToggleCounter] = "C",
        [KdsAction.BumpItem]      = "B",
    };
}

/// <summary>Polling/filter config for an optional POS back-channel adapter (see <c>IPosFeedService</c>).</summary>
public class PosFeedSettings
{
    /// <summary>Master switch. Off ships the printer-only board unchanged.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>Adapter connection details. The bundled sample adapter ignores them; a real adapter may use them.</summary>
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 3306;
    public string Database { get; set; } = "";
    public string User { get; set; } = "";
    /// <summary>Lab fallback only. Prefer the environment variable below so no secret lands in settings.json.</summary>
    public string Password { get; set; } = "";
    public string PasswordEnvironmentVariable { get; set; } = "LINEBOARD_POS_FEED_PASSWORD";

    /// <summary>Poll / emit cadence in seconds.</summary>
    public int PollSeconds { get; set; } = 3;

    /// <summary>Keep a newly closed check visible briefly so a PAID badge is observable.</summary>
    public int ClosedDisplaySeconds { get; set; } = 30;

    /// <summary>Only surface items routed to these stations. Empty = all.</summary>
    public List<string> StationFilter { get; set; } = [];
}
