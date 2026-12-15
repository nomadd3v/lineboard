# LineBoard

[![CI](https://github.com/nomadd3v/lineboard/actions/workflows/ci.yml/badge.svg)](https://github.com/nomadd3v/lineboard/actions/workflows/ci.yml)

An open, any-device **kitchen display system (KDS)**. LineBoard takes the kitchen tickets your
point-of-sale already prints, shows them as live, colour-aging cards on any screen in the kitchen,
and lets cooks bump, recall and check off items by touch, mouse, keyboard, TV remote or bump bar.

One .NET 8 / Avalonia code base runs as a **Windows kiosk app**, an **Android / Fire TV app** and a
**browser board**, all with the same skins and the same behaviour.

![Fleet skin, 1080p kitchen display](docs/screenshots/board-fleet-1080p.png)

## Features

- **Print-capture ingest.** The POS prints to LineBoard as if it were a network printer (RAW TCP,
  port 9100). No POS API, no database access. Anything that can print ESC/POS text can feed it.
- **Forgiving ticket parser** with hard input caps and a fuzz test, plus a built-in **Ticket Format
  Tool** that shows how every line of a captured ticket was classified and lets a technician tune
  the per-site rules (modifier indent, strip patterns, footer matching, seat and remake markers,
  cook-time and round tags).
- **Live board.** Cards age blue, amber, red; rush and remake badges; seat grouping; allergen
  highlighting; all-day counts; recall; a deleted-tickets bin.
- **Item-by-item workflow.** Kitchen-done and expo-verified states per item and per modifier, or
  bump the whole order.
- **Long tickets carry over** onto continuation cards instead of hiding behind a scroll bar.
- **Skins that own the whole composition** (rails, headers, density), not just a palette. Settings
  offers Fleet, Clean Square and Charcoal; Live Ops, Hybrid Expo, Classic Contrast and Modern
  Monochrome stay in the code for sites already on them. Per-site colour overrides and text size.
- **Inputs:** touch, mouse, keyboard, USB HID bump bars, Fire TV / Android TV remote key map.
- **Operations:** PIN-protected settings, a LAN admin page with `/health`, crash recovery
  (the board is checkpointed and restored), diagnostics log, optional crash and bug reports.
- **Pluggable POS back channel** (`IPosFeedService`) for paid / held / voided state that a printed
  ticket cannot carry. A demo adapter is included.

## The any-device story

| Device | Head | Notes |
| --- | --- | --- |
| Windows kiosk or PC | `LineBoard.Desktop` | Fullscreen kiosk, runs the listener, LAN admin page and browser-board relay. |
| Android tablet, phone, Fire TV, Google TV | `LineBoard.Android` | Foreground listener service, D-pad / remote map, lean cards for low-end hardware. |
| Any browser on the LAN | `LineBoard.Browser` (WebAssembly) | A live mirror of a running KDS at `http://<kds>:8080/board/`; bumps flow back to the KDS. |

| Phone (portrait) | Fire TV | Tablet (portrait) |
| --- | --- | --- |
| ![phone](docs/screenshots/phone-portrait.png) | ![Fire TV](docs/screenshots/fire-tv.png) | ![tablet](docs/screenshots/tablet-portrait.png) |

### Skins

| Clean Square | Charcoal |
| --- | --- |
| ![Clean Square](docs/screenshots/board-clean-square-1080p.png) | ![Charcoal](docs/screenshots/board-charcoal-1080p.png) |

| Live Ops | Hybrid Expo |
| --- | --- |
| ![Live Ops](docs/screenshots/board-liveops-1080p.png) | ![Hybrid Expo](docs/screenshots/board-hybrid-expo-1080p.png) |

All screenshots are rendered by `tools/LineBoard.Shots` from synthetic demo tickets.

## Architecture

```
POS --RAW TCP :9100 (ESC/POS)--> PrinterListener --> EscPosParser --> OrderService
                                                                         |
                    optional IPosFeedService adapter ------------------>|
                                                                         v
                                  KdsViewModel (Avalonia UI) / BoardRelay (WebSocket) / LAN admin
```

`LineBoard.Core` has no UI dependency; `LineBoard.UI` holds the shared views and skins; each head
(Desktop, Android, Browser) is only a composition root. Details: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Build, run, test

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). To see it in about a minute:

```bash
git clone https://github.com/nomadd3v/lineboard && cd lineboard
dotnet run --project src/LineBoard.Desktop     # the board; then, in a second terminal:
python3 tools/send_ticket.py 127.0.0.1 9100    # sends it a fake ticket
```

CI builds the Desktop head and runs the xUnit suite (769 tests) on every push; the Android and Browser heads are not built in CI because they need extra workloads.

```bash
dotnet build src/LineBoard.Desktop  # Core + UI + Desktop head (no extra workloads)
dotnet test tests/LineBoard.Tests   # the xUnit suite
dotnet run --project src/LineBoard.Desktop
# LineBoard.sln also lists the Android head, so building the whole solution needs the Android
# workload and JDK 17 (see below).
```

Send the running board a fake ticket (any device on the LAN works; default target is localhost):

```bash
python3 tools/send_ticket.py 127.0.0.1 9100
```

or use Settings > PRINTER > test tickets inside the app, or enable the sample feed adapter.

Other heads:

```bash
# Android / Fire TV: needs the android workload and JDK 17
dotnet workload install android
dotnet build src/LineBoard.Android -c Release

# Browser board: needs the wasm-tools workload; the Desktop publish bundles it under wwwroot/board
dotnet workload install wasm-tools
dotnet publish src/LineBoard.Desktop -c Release -r win-x64 --self-contained

# Re-render the screenshots headlessly (no display needed)
dotnet run --project tools/LineBoard.Shots -- out/shots
```

Windows only: `src/LineBoard.PrinterInstaller` (not in the solution) creates the RAW printer port.
Hardware and input notes: [docs/KDS-INPUT-AND-HARDWARE.md](docs/KDS-INPUT-AND-HARDWARE.md).
Skin and workflow design brief: [docs/kds-skins-and-workflow.md](docs/kds-skins-and-workflow.md).

## Tech stack

C# 12, .NET 8, [Avalonia UI](https://avaloniaui.net/) 11.2 (Desktop, Android, WebAssembly),
CommunityToolkit.Mvvm, Microsoft.Extensions.DependencyInjection, xUnit. No database and no
cloud service is required. Bundled fonts (Barlow Semi Condensed, Liberation, Selawik) are under
the SIL Open Font License; the licence texts sit beside the fonts in `src/LineBoard.Browser/Assets/Fonts`.

## Status

Working and tested, but extracted from a private production code base and still being generalised.

- The automated suite (xUnit) covers the parser, order service, layout, settings, PINs, relay,
  licensing and end-to-end listener paths.
- Only the generic print-capture ingest and a **sample** back-channel adapter ship here. If you
  need paid / voided state from your POS, write an `IPosFeedService` adapter for it.
- A small **offline licence-check** layer (ECDSA-signed tokens) is still present. The embedded
  public keys are placeholders with no matching private key, so unlicensed builds show a watermark.
  Remove or replace `LineBoard.Core/Licensing` to taste.
- The bug-report endpoint defaults to a non-routable placeholder (`reports.invalid`); point
  `BugReports.Endpoint` at your own collector or leave it off.
- Not affiliated with, endorsed by or supported by any POS vendor.

## Development history

This public copy starts with a fresh history. The product was built in a private repository; this card is generated from that repository's git log (all branches) and GitHub's language stats on 2026-12-14.

![Development history](docs/development-history.svg)

## License

Copyright (c) 2026 Aaron Neece. All rights reserved. The source is published for portfolio review only and is not open source; see [LICENSE](LICENSE). For licensing, email hello@buildbridge.agency.
