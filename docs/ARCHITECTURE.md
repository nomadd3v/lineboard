# Architecture

LineBoard is a kitchen display system (KDS): it receives kitchen tickets from a point-of-sale
system, shows them as bumpable cards, and tracks their state. One .NET 8 code base renders on
Windows, Android / Fire TV and in a browser.

## Projects

| Project | Target | Role |
| --- | --- | --- |
| `src/LineBoard.Core` | net8.0 | Everything that is not pixels: ESC/POS parser, order service, printer listener, settings, rules, licence check, LAN web server, board relay, PIN security, bug reports. No UI dependency. |
| `src/LineBoard.UI` | net8.0 (Avalonia 11) | Shared views, view-models and the skins (`Themes/*.axaml`). One `MainView` for every head. |
| `src/LineBoard.Desktop` | net8.0 (Avalonia.Desktop) | Windows / Linux / macOS kiosk head. Composition root; publishes the browser board beside the exe. |
| `src/LineBoard.Android` | net8.0-android | Android and Fire TV head: foreground listener service, TV-remote and bump-bar key mapping. |
| `src/LineBoard.Browser` | net8.0-browser (WebAssembly) | The browser board: same `MainView`, but every service is a mirror (`RemoteBoard`) of a running KDS. |
| `src/LineBoard.PrinterInstaller` | net8.0-windows (WinForms) | Small helper that creates the Windows RAW TCP/IP printer port pointing at the KDS. |
| `tests/LineBoard.Tests` | net8.0 (xUnit) | Parser, order service, layout (carry-over), settings, PINs, relay, licensing, end-to-end listener tests. |
| `tools/LineBoard.Shots` | net8.0 (Avalonia.Headless) | Renders every skin to PNG with no display; produced `docs/screenshots/`. Not in the solution. |

## Data flow

```
 POS ──(RAW TCP :9100, ESC/POS bytes)──► PrinterListenerService
                                              │  EscPosParser (+ per-site RuleSet)
                                              ▼
 optional IPosFeedService adapter ──► OrderService ◄── bump / recall / item taps
                                              │
                          ┌───────────────────┼─────────────────────┐
                          ▼                   ▼                     ▼
                    KdsViewModel          BoardRelay            WebSettingsServer
                   (Avalonia UI)       (WebSocket :8080)       (LAN admin + /health)
                                              │
                                              ▼
                                  Browser board / phones
                                  (RemoteBoard mirror)
```

### How tickets get in (the POS integration surface)

1. **Print capture (the only bundled path).** The POS is configured to print kitchen tickets to a
   network printer whose address is the KDS and whose port is 9100 (a RAW port; on Windows the
   `Generic / Text Only` driver). The KDS accepts the TCP connection, reads the raw ESC/POS byte
   stream, and `EscPosParser` turns it into a `KdsOrder`. Nothing is read from the POS itself, no
   POS API is called and no POS database is touched. The parser is rule-driven: `RuleSet` holds
   the per-site knobs (modifier indent, strip patterns, footer matching, language words) and the
   built-in Ticket Format Tool (Settings, or the LAN admin page) lets a technician see how each
   captured ticket line was classified and edit the rules.
2. **Optional back channel (`IPosFeedService`).** Printed tickets cannot say whether a check was
   paid, held, fired or voided after printing. An adapter implementing `IPosFeedService` may poll
   some source and call `IOrderService.ReconcileFeed` to enrich or retire cards. This repository
   ships only `SamplePosFeed`, which drips the synthetic tickets from `TestTickets` onto the board
   for demos. Writing a real adapter for your POS means implementing the interface and swapping
   one line in each composition root (`Desktop/Program.cs`, `Android/AndroidBootstrap.cs`).

### Board relay and browser board

`BoardRelay` serves `/board/` and a WebSocket from the KDS's LAN web server. The browser build
(`LineBoard.Browser`) is a thin mirror: orders arrive as snapshots, taps and bumps go back as
commands. The KDS stays the only owner of order state. Access is PIN-gated and off by default.

### Licence check

`LineBoard.Core/Licensing` verifies an offline, ECDSA P-256 signed token (a small JSON payload plus
signature). The public keys embedded in `LicenseService` are throwaway placeholders generated for
this repository; nobody holds the matching private keys, so no token verifies against them. See
the README status section for what that means in practice.

## Threading and resilience notes

- The listener never refuses a ticket: floods are absorbed, history is trimmed and the render
  count is capped (`RenderBudget`).
- Parser input is untrusted: line length, line count and item count are capped, and a fuzz test
  asserts it never throws.
- The active board is checkpointed to disk so a crash or restart restores it.
- Long tickets carry over onto continuation cards (`Layout/CarryOverPlanner`) instead of scrolling.
