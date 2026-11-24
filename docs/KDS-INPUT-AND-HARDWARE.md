# KDS input and hardware: bump bars, remotes, TV boxes (2026-10-18)

How each kind of box can take kitchen input, what it can't do, and which hardware is worth buying.
This is research plus what the code does today. **Nothing on a real bump bar has been tested on
Android yet** (see *Open tests*).

## Summary

| Platform | Install our APK | Bump bar | Home key captured | Verdict |
|---|---|---|---|---|
| Windows kiosk | yes (installer) | USB HID, USB/RS-232 serial | yes (kiosk shell) | Reference platform. |
| Fire TV, **Fire OS** (Android-based: Stick 4K, 4K Max, 4K Plus, Cube) | yes (sideload, Developer Options) | USB HID only, through a micro-USB OTG power splitter; Bluetooth keypads | **no** | Good with a remote or a HID bar. Home always leaves the KDS. |
| Fire TV, **Vega OS** (Fire TV Stick 4K Select, 2026 Stick HD, and future sticks) | **no** — Appstore only, no sideloading | — | — | **Do not buy.** Not Android; our APK can't run. |
| Google TV / Android TV certified (onn 4K / 4K Pro, Google TV Streamer, Chromecast with Google TV) | yes (sideload) | USB HID (onn 4K Pro has USB-A; Chromecast GTV needs a USB-C server); Bluetooth | possible: Settings > Default apps > Home on some builds, or ADB | Best low-cost option. |
| Generic AOSP boxes (Amlogic / Allwinner / Rockchip "X96", "H96", "T95"…) | yes | USB HID (2+ USB-A ports usually); USB serial possible with app work | yes, can usually be the default launcher | Cheapest and most flexible, **but** high malware risk (BadBox 2.0). Only from a vetted supplier. |
| low-end tablet / POS-branded Android | yes | per vendor; usually USB HID | per vendor | Already tested for D-pad/OK bump (2026-10-16). |

## Input methods

**TV remote (works today).** `MainActivity.DispatchKeyEvent` maps OK → Enter (bump; long-press
opens Settings), Back → Escape (closes Settings/Trash, never exits), Menu → F9 (Settings),
Rewind → F6 (Recall), Play/Pause → F7 (In progress), Fast-forward → F8 (Bump item). Fine for a
single quiet station; slow for a busy line, and remotes walk off.

**USB HID bump bar ("keyboard mode").** A bump bar in keyboard mode is just a USB keyboard to
Android, so its keys reach the KDS's configurable bump-bar map (Settings) with no app change.
Logic Controls KB1700 USB models are sold as keyboard-wedge / "101 keyboard output", which should
present as HID; Android behaviour is unconfirmed by the vendor.
- **Fire TV:** its only port is the micro-USB power port. A micro-USB **OTG splitter with its own
  power input** powers the stick and adds a USB-A port; AFTVnews reports keyboards, mice and USB
  gamepads work on the Stick 4K out of the box this way.
- **Android boxes:** plug straight into a USB-A port.

**Bluetooth keypad / macro pad.** Pairs natively on all of them. Cheapest "bump bar", but it runs
on batteries and can drop its pairing, which is a kitchen risk.

**Serial (RS-232 / USB-serial) bump bar.** Windows only today. Android has no `SerialPort`; it
would need the USB host API plus a driver for the adapter chip (FTDI, CP210x, CH34x, PL2303, CDC —
the set `usb-serial-for-android` covers). Fire TV sticks are a poor fit even then. Not built; only
worth it if a customer already owns serial bars.

## Limitations to design around

1. **Home can't be captured on Fire TV.** Amazon has blocked custom home launchers repeatedly
   (Fire OS 7.2.7.3, 2021 and later); community workarounds (Launcher Manager, button remappers)
   get blocked again by later updates. So a Home press always leaves the KDS. Mitigations: tell
   staff to use Back; don't sell a remote with an easy-to-hit Home as the only input; the KDS
   resumes where it was (SingleInstance) and its listener keeps running in the foreground service.
2. **Fire OS updates are Amazon's.** They can't be reliably held back. Anything that works today
   can change after an update.
3. **Vega OS.** Amazon's new sticks no longer run Android. Check Settings > My Fire TV > About
   before buying any Fire TV device; only Fire OS (Android) models can run the KDS.
4. **F6–F9 are reserved on Android.** With the TV-remote layer on (all Android heads), F6, F7, F8
   and F9 are taken as Recall / In progress / Bump item / Settings *before* the bump-bar map
   (`TvRemote.TryMapAction`). A bump bar programmed to send F6–F9 will hit those actions, not its
   own mapping. Program bump bars to other keys (the defaults — arrows, Enter, Backspace, Space,
   Delete, T, C — are fine).
5. **USB power on sticks.** A bump bar drawing power through a splitter can trigger Fire TV's
   low-power warning. Use a splitter with a separate power input and the original power brick.
6. **Cheap no-name boxes may come pre-infected.** The FBI's BadBox 2.0 warning (2025) covers
   no-name Android TV boxes, often with malware in the firmware. A KDS sits on the restaurant's
   LAN next to the POS. Only use certified Google TV devices or a vetted supplier's boxes, and
   never boxes advertising "free content" or asking to disable Play Protect.

## Recommendation

- **Default low-cost head:** a certified Google TV box with a USB-A port (onn 4K Pro class) plus a
  USB HID bump bar. It can likely be made the Home app, so a stray Home press comes back to the
  KDS — to be verified on a unit.
- **Fire TV:** supported as-is for remote-driven or HID-bar stations, Fire OS models only, with
  the Home caveat explained to the customer.
- **Windows** stays the answer for serial bump bars.

## Open tests (need hardware)

- [ ] HID bump bar (KB1700U or similar) on the home Fire TV through an OTG power splitter: every
      key reaches the KDS, no low-power warning.
- [ ] Same bar on a Google TV box with USB-A; can the KDS be set as the Home app there.
- [ ] Item-by-item bump from the Fire TV remote (F8 / Fast-forward).
- [ ] A Bluetooth macro keypad through a full shift (drop-outs, sleep).

## Sources

- AFTVnews — Fire TV Stick 4K supports USB peripherals via OTG: https://www.aftvnews.com/?p=31107
- AFTVnews — Amazon blocks custom home launchers: https://www.aftvnews.com/amazon-blocks-custom-home-launchers-with-latest-fire-tv-software-update/
- AFTVnews — launcher/remap workarounds and re-blocks: https://www.aftvnews.com/tag/launcher/
- Vega OS blocks sideloading on new sticks: https://www.tomsguide.com/entertainment/streaming-devices/amazon-kills-fire-stick-sideloading-apparently-malware-and-piracy-are-to-blame ,
  https://www.androidauthority.com/fire-tv-stick-hd-sideloading-warning-3658819/
- FBI BadBox 2.0 warning: https://www.bleepingcomputer.com/news/security/fbi-badbox-20-android-malware-infects-millions-of-consumer-devices/
- Android TV default Home app / kiosk launcher: https://www.hexnode.com/forums/topic/kiosk-exits-when-tapped-on-the-home-button-for-android-tv/
- Logic Controls KB1700 (keyboard-wedge output): https://www.barcodefactory.com/logic-controls/keyboards/model-kb1700
