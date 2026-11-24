# KDS skins and restaurant workflow

This document describes how the selectable KDS skins are built and the kitchen
workflow they all share. Where the kitchen workflow and a skin's decorative
styling conflict, the workflow takes precedence.

## Shared behavior; skin-owned composition

All skins consume the same orders, item/modifier state, station permissions,
timers, recall, print, and bump commands. A skin owns the complete composition:

- screen background and brand area;
- top rail, bottom rail, and optional side rail;
- ticket width, spacing, typography, headers, and status treatment;
- queue presentation and ordering direction;
- touch controls and settings presentation.

A rail is never assumed to be global. A skin may omit it, move it, or replace it.
Theme selection is persisted and switches the complete template, not a palette.

## Responsive ticket density

Visible card count is constrained by measured workspace width, item font size,
minimum touch-target size, and readable item-name width. It is not fixed to a
mockup's example count. A small kitchen display may intentionally show about four
tickets; a larger display may show more. Cards remain equal height and in strict
order. Tickets never use masonry/best-fit stacking because that destroys the
left-to-right work sequence.

Long tickets continue on a "continued" card in the next slot by default (carry-over, see
`Layout/CarryOverPlanner`); a setting switches to scrolling inside the original card instead.
Either way the left-to-right work sequence is preserved.

## Kitchen workflow

- Kitchen is the primary initial workflow. Expo is an additional station mode.
- Every station sees an order as soon as it arrives.
- Kitchen stations may mark their permitted items and individual modifiers done.
- Station scope controls which lines a station may change; kitchen stations do
  not receive authority to bump the whole order merely because they can mark it.
- Marking a line creates an unmistakable color and strike/check state visible on
  every KDS.
- Completing all lines enables bump but never automatically removes the ticket.
- The window/expediter explicitly bumps the order after verifying completion.
- Expo sees kitchen completion and adds a second distinct plated/verified state.
- Expo cannot overwrite or masquerade as the kitchen completion state.

## Ticket information hierarchy

High priority:

1. elapsed time with green/warning/overdue progression;
2. dine-in/takeout destination or table;
3. items, modifiers, quantity, doneness, and other preparation instructions;
4. seat grouping, shown before the seat's items with a distinct visual marker;
5. server name, so kitchen staff know whom to ask;
6. ticket number and order time, which may live in the footer.

Server name is useful but must not compete with items or elapsed time. Seat labels
must be parsed as grouping headers rather than ordinary menu lines.

## Parsing constraints

Receipt text can contain modifiers beginning with digits, such as `3 Piece`,
`1 Patty`, and doneness like `Crispy` or `Well Done`. Numeric prefixes must not
turn modifiers into unrelated menu items or leak text into the ticket header.
Synthetic guest, prep, and kitchen receipts are the parser fixtures.

## Order direction

Ordering direction is station-configurable because the physical rails differ:

- kitchen may work oldest-to-newest from left to right;
- expo may need the oldest ticket at the right edge, adding new tickets from the
  opposite direction.

Changing direction must not change chronological priority or create best-fit
stacking.

## Recovery and printing

- Recall retains completed tickets and restores one deliberately.
- Search supports direct ticket-number lookup through a touch numeric keypad.
- A recalled or selected ticket can be reprinted to an assigned network printer.
- Printer selection is per station and may be an IP/port or installed printer;
  it is not assumed to be USB or attached locally.

### Windows printer-driver compatibility

Use a RAW Standard TCP/IP port with the Windows `Generic / Text Only` driver
for the POS-to-KDS queue. It retains receipt text, line boundaries, and modifier
indentation. Do not substitute a printer vendor's graphical Windows
driver merely because its model name matches the physical printer.

Controlled captures used the same 14-line ticket and disposable
queues (driver names generalised):

| Driver | Captured bytes | Raster payload | Semantic score | Result |
| --- | ---: | ---: | ---: | --- |
| Generic / Text Only | 305 | 0% | 94/100 | Recommended |
| Vendor graphical driver A | 10,191 | 69% | 0/100 | Reject; rasterizes text |
| Vendor graphical driver B | n/a | n/a | n/a | Reject; queue creation fails on current Windows |

The generic driver emits bare carriage returns in this configuration. The KDS
parser therefore treats CR, LF, and CRLF as line separators. Direct ESC/POS is
also acceptable when the POS emits native text commands; ESC/POS permits both
text and raster graphics, so the protocol name alone is not proof that a stream
is parseable. Capture an unfamiliar queue's raw output and confirm it parses (for example with
`tools/send_ticket.py` as a reference stream) before putting it into service.

## Touch settings

Every routine setting is operable without a keyboard. Numeric values use large
increment/decrement controls and bounded values. Required station settings include:

- kitchen/expo role and station scope;
- order direction;
- text/touch scale;
- warning and overdue thresholds;
- selected skin;
- assigned reprint destination.

## Skin acceptance criteria

A skin is ready only when:

- its complete screen matches its design reference at the target aspect ratio;
- card count adapts to screen and text size without clipping;
- items and modifiers have independent, visible kitchen/expo states;
- ordinary tickets do not receive decorative urgency headers;
- all controls meet touch sizing and require no keyboard;
- station direction, scrolling, explicit bump, recall, and reprint remain usable;
- a rendered capture (see `tools/LineBoard.Shots`) is compared with the design reference rather than judging XAML alone.
