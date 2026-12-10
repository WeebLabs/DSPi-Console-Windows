---
name: DSPi Console for Windows
description: Native dark control console for the DSPi audio processor; soft colour on smoked glass.
colors:
  text-primary: "#E0E0E0"
  text-secondary: "#CCCCCC"
  text-tertiary: "#888888"
  text-ghostly: "#666666"
  text-disabled: "#4D4D4D"
  smoke-tint: "#202020"
  card-surface: "#2D2D3099"
  card-edge: "#80808033"
  tool-panel: "#16161899"
  plot-surface: "#20202480"
  graph-ground: "#262626"
  chip-glass: "#1C1C20EB"
  readout-glass: "#17171CEB"
  signal-green: "#30D158"
  signal-amber: "#FF9F0A"
  signal-red: "#FF453A"
  signal-yellow: "#FFD60A"
  stop-red: "#C42B1C"
  channel-in-cyan: "#38C7CF"
  channel-in-amber: "#E6A03C"
  channel-blue: "#4A8FE3"
  channel-red: "#F57373"
  channel-teal: "#45C2A3"
  channel-yellow: "#F0C459"
  channel-green: "#6DB37E"
  channel-orange: "#E8905A"
  channel-pink: "#E87BBF"
  channel-lavender: "#A889E0"
  band-coral: "#ED7873"
  band-orange: "#F2A35C"
  band-amber: "#EBC966"
  band-sage: "#8CCC85"
  band-teal: "#5CC4AD"
  band-sky: "#70ADF0"
  band-periwinkle: "#9499F0"
  band-lavender: "#BA91EB"
  band-rose: "#E38AB8"
  band-clay: "#CC9E80"
typography:
  display:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "22px"
    fontWeight: 600
  headline:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "15px"
    fontWeight: 600
  title:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "14px"
    fontWeight: 600
  body:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "12px"
    fontWeight: 400
  label:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "10px"
    fontWeight: 700
    letterSpacing: "0.04em"
  caption:
    fontFamily: "Segoe UI Variable, Segoe UI, sans-serif"
    fontSize: "9px"
    fontWeight: 600
  numeric:
    fontFamily: "Cascadia Code, Consolas, monospace"
    fontSize: "11px"
    fontWeight: 400
rounded:
  meter: "2px"
  readout: "4px"
  chip: "6px"
  card: "8px"
  pill: "10px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "12px"
  lg: "16px"
  xl: "20px"
  xxl: "28px"
components:
  dashboard-card:
    backgroundColor: "{colors.card-surface}"
    rounded: "{rounded.card}"
    padding: "8px"
  tool-panel:
    backgroundColor: "{colors.tool-panel}"
    rounded: "{rounded.card}"
    padding: "16px"
  channel-badge:
    textColor: "{colors.text-secondary}"
    typography: "{typography.caption}"
    rounded: "{rounded.pill}"
    padding: "3px 10px 3px 8px"
  section-label:
    textColor: "{colors.text-secondary}"
    typography: "{typography.label}"
  value-field:
    textColor: "{colors.text-primary}"
    typography: "{typography.numeric}"
    width: "60px"
  graph-chip:
    backgroundColor: "{colors.chip-glass}"
    textColor: "{colors.text-primary}"
    rounded: "{rounded.card}"
    width: "110px"
  axis-readout:
    backgroundColor: "{colors.readout-glass}"
    textColor: "{colors.text-primary}"
    typography: "{typography.numeric}"
    rounded: "{rounded.readout}"
    height: "16px"
  meter-bar:
    rounded: "{rounded.meter}"
    height: "8px"
---

# Design System: DSPi Console for Windows

## Overview

**Creative North Star: "The Lit Console at Night"**

DSPi Console is a mixing desk seen in a dim room: smoked glass, soft grey type, and small points of coloured light that each mean something. Users listen while they adjust, often for hours, so the interface stays low-glare and calm and lets colour carry signal: which channel, which EQ band, whether something is running, limiting or at fault. Nothing glows for decoration.

The shell is a native WinUI 3 window. A desktop-acrylic sidebar and title bar let the desktop show faintly through; the working area sits on a solid dark ground, and content lives on translucent cards and panels layered over it. Stock Fluent controls do the everyday work. Custom drawing (the filter graph, meters, spectrum, curve graphs, channel badges) appears only where the data needs a shape a stock control cannot give it.

Density is that of an instrument, not a web page: compact rows, small labels in capitals, and every number in a monospace face so columns of values line up and stay steady while they change. The interface is dark only, and rejects the neon gamer and "pro audio plugin" look: no saturated RGB glow, no heavy gradients, no flashy chrome.

**Key Characteristics:**
- Dark only, on smoked acrylic glass; softened greys instead of pure white text.
- Colour is signal: per-channel colours, ten soft EQ-band hues, and a small set of status lights.
- Every number is set in Cascadia Code.
- Native Fluent controls, quiet translucent cards, custom drawing only for data.
- Instrument density: compact rows, capitalised 10 px section labels.

## Colors

Soft, desaturated hues on charcoal and smoked glass; every saturated colour is a signal.

### Primary
- **Windows Accent** (the user's system accent, `SystemAccentColor`): the one interactive accent. Primary buttons (Continue, Done, Update), selected tiles at 16 % fill with a 70 % edge, active tool glyphs, the limiter icon when on, step-strip progress. It follows the user's Windows setting rather than a brand hue.

### Channel colours
Each audio channel owns a colour used for its sidebar badge, card header tint, curve, meter and spectrum. Inputs: **Lagoon Cyan** (channel-in-cyan) for input 1 and **Warm Amber** (channel-in-amber) for input 2. Outputs cycle **Clear Blue**, **Soft Coral Red**, **Sea Teal**, **Butter Yellow**, **Fern Green**, **Apricot**, **Orchid Pink** and **Lavender** (channel-blue through channel-lavender); outputs 9 to 14 reuse teal through lavender. Source of truth: `DSPiConsole.Core/Models/Channel.cs`.

### EQ band colours
Ten soft hues, assigned to bands in order and repeating: **Coral, Orange, Amber, Sage, Teal, Sky, Periwinkle, Lavender, Rose, Clay** (band-coral through band-clay). They colour the graph's dots, lobes and outlines and the band list's number and bypass dot. Source of truth: `PeqBandPalette` in `DSPiConsole.Core/GraphEditing/PeqGraphModel.cs`.

### Status lights
- **Running Green** (signal-green): running, active, connected, done.
- **Working Amber** (signal-amber): attention without fault: limiting, idle, paused, fading, inverted polarity, downgrade notes, overruns.
- **Fault Red** (signal-red): underruns, ceilings, clipping limits.
- **Gap Yellow** (signal-yellow): the signal generator's gap state only.
- **Stop Red** (stop-red): the destructive "Stop now" button only.

### Neutral
- **Soft White** (text-primary): values and primary text; never pure white.
- **Pale Grey** (text-secondary): names, section labels, most secondary text.
- **Mid Grey** (text-tertiary): units (Hz, dB, Q, ms).
- **Ghost Grey** (text-ghostly): faint headers such as INPUTS and OUTPUTS.
- **Dim Grey** (text-disabled): disabled controls.
- **Smoke** (smoke-tint): the acrylic tint, at 50 % tint and 80 % luminosity opacity.
- **Card Smoke** (card-surface) with a **Faint Edge** (card-edge): dashboard and output cards.
- **Panel Smoke** (tool-panel): rounded panels inside tool windows that hold graphs.
- **Plot Glass** (plot-surface) and **Graph Ground** (graph-ground): the filter graph's canvas.
- **Chip Glass** and **Readout Glass** (chip-glass, readout-glass): floating chips and axis readouts over the graph.

### Named Rules
**The Colour Is Signal Rule.** A saturated colour on screen always means something: a channel, a band, or a state. Decorative colour is not used.

**The One Accent Rule.** Interactive emphasis uses only the Windows accent. Channel and band colours identify; they never mark a button as primary.

**The Soft Light Rule.** Text tops out at #E0E0E0, fills at partial opacity (badges 40/255, card header tints 25/255, graph lobes 22 %), and glows stay small and blurred. If something looks lit from inside, it is too bright.

## Typography

**Body Font:** Segoe UI Variable (the WinUI default, with Segoe UI as fallback)
**Numeric Font:** Cascadia Code (with Consolas)

**Character:** The native Windows face for words, a calm monospace for every value, so labels read naturally and numbers line up like a hardware readout.

### Hierarchy
- **Display** (600, 22 px): a wizard step's title in Getting Started. Rare.
- **Headline** (600, 15 px): the Getting Started header; release headlines in What's New use 14 px.
- **Title** (600, 14 px): tool window titles beside their 22 px accent glyph; the "Filter Response" heading at 14 px medium.
- **Body** (400, 12 to 13 px): rows, settings, dialog text, blurbs (13 px secondary).
- **Label** (700, 10 px, capitals, secondary colour): section labels such as GLOBAL, SYSTEM STATUS, DASHBOARD LAYOUT.
- **Caption** (600, 9 px): channel badge text (at 40 character spacing), meter channel letters, step-strip labels, notes.
- **Numeric** (Cascadia Code, 10 to 12 px): every value, readout, counter, field and log line.

### Named Rules
**The Every Number Is Mono Rule.** Values, units' numbers, counters, versions in summaries and log text use Cascadia Code. Words never do.

**The Small Caps Label Rule.** Section labels are 10 px bold capitals in the secondary colour; they organise, they never shout.

## Layout

The main window is a resizable sidebar (280 px, 200 to 300 px) of channels, global controls and system status over the acrylic, beside a solid content area padded 20 px holding the filter graph and the dashboard. Dashboard cards sit in an equal-width grid with 16 px gaps: Auto fits floor((width + 16) / 516) columns, or the user fixes 1 to 3. The window layout is settled: one CPU meter and the connection indicator stay where they are.

Tool windows (Loudness, Crossfeed, Upmixer, Signal Generator and others) share one chrome: a header with a 22 px accent glyph, 14 px title, 10 px subtitle and an enable switch, a 1 px rule, then one or two columns padded 16 px with a 1 px divider. They open at fixed, purpose-sized dimensions (for example 780 x 440, 900 x 660) rather than filling the screen.

Spacing steps are 4, 8, 12, 16, 20 and 28 px; 8 inside rows and badges, 12 to 16 between groups, 16 for window padding.

## Elevation & Depth

Depth comes from translucency and tonal layering, not shadows. The acrylic shell is the deepest layer, the solid content ground sits on it, and cards and panels float as partly transparent smoke with a faint 1 px edge. Floating editing surfaces over the graph (chips, readouts) are the most opaque glass. Shadows are not used; the only light effects are small blurred glows on curves and spectra, and the tube modeller's filament.

### Named Rules
**The Glass Not Shadow Rule.** A layer reads as raised because it is a different smoke over what is behind it, with a faint edge. Do not add drop shadows.

## Shapes

Gently rounded, never pill-heavy: 2 px on meter bars, 4 px on readouts, 6 px on chips and toggle chips, 8 px on cards, panels and the graph container, 10 px on channel badges and the spectrum bar strip. Dots are true circles (5 to 8 px) and carry state. Strokes are 1 px edges and 1.25 to 2 px curves with round caps.

## Components

### Buttons
- **Character:** stock Fluent buttons; quiet by default.
- **Primary:** accent style (`AccentButtonStyle`), one per footer, at the right: Continue, Done, Update Firmware.
- **Subtle:** transparent, borderless, 8 x 4 px padding (`SubtleButtonStyle`) for in-row actions such as Reconnect.
- **Destructive:** "Stop now" in Stop Red only.

### Cards / Containers
- **Dashboard card:** Card Smoke, 8 px corners, 1 px Faint Edge; header tinted with the channel colour at 25/255 with a 6 px dot; filter rows 24 px tall with alternating 8/255 white bands.
- **Tool panel:** Panel Smoke, 8 px corners, holding a graph or illustration inside a tool window.
- **Gear on hover:** an 11 px gear in a card's top-right corner, invisible until the card is hovered or its flyout is open.

### Inputs / Fields
- **Value field:** a compact 60 px numeric field in Cascadia Code with its unit beside it, inside a `ParameterRow` (12 px medium title, 9 px subtitle, slider with 9 px end labels). Dragging sends live values; release commits once.
- **Toggle chips:** equal `ToggleButton`s 24 to 26 px high, 6 px apart; on state uses the channel colour at 22 % fill and 75 % edge, off at 5 % white.
- **Unavailable controls** stay visible but disabled, with a tooltip saying why (wired-only, unsupported by this firmware).

### Navigation
- **Sidebar:** INPUTS and OUTPUTS lists of channel rows; a native `ListView` selection highlight; the selected channel drives the graph and dashboard.
- **Main menu:** a hamburger button (E700, 14 px) at the left of the 32 px title bar opens one `MenuFlyout` with submenus (Import, Export, AutoEQ, Effects, Help) and keyboard accelerators; the toolbar gives one-click access to the processing windows.
- **Settings:** a separate window with a Fluent navigation shell and grouped `SettingsCard` pages.

### Channel Badge (signature)
A pill (10 px corners, 8/3/10/3 px padding) filled with the channel colour at 40/255 and edged at 80/255, holding a glowing dot (8 px halo at 100/255 around a 5 px solid core) and the short name in 9 px semibold capitals at 230/255. It is the channel's identity everywhere it appears.

### Filter Graph (signature)
A log-frequency plot on Plot Glass with 8 px corners. Each EQ band is a flat dot (5 px, 6.5 hovered) with a translucent lobe (22 %, 42 % when hovered or selected) fading to nothing at 0 dB; the edited channel's curve carries a soft blur glow. A floating chip (110 px, Chip Glass, 8 px corners) shows the band's values; axis readouts (16 px, Readout Glass, 4 px corners) track the pointer.

### Status Lights
Small dots and pills that report state: connection (green or red, 6 px), signal generator (Running green, Gap yellow, Fading amber, Idle grey), limiter icon (accent when on, amber while reducing gain).

## Do's and Don'ts

### Do:
- **Do** keep text at or below Soft White (#E0E0E0) and use the grey ladder (#CCCCCC, #888888, #666666) for hierarchy.
- **Do** colour a channel's badge, curve, meter, card tint and spectrum with that channel's colour from `Channel.cs`.
- **Do** set every number in Cascadia Code.
- **Do** use stock WinUI controls for buttons, switches, combo boxes, menus and settings cards; draw custom only for graphs, meters, badges and status lights.
- **Do** use the Windows accent for the single primary action and for selection.
- **Do** build depth from translucent smoke layers with 1 px faint edges and 8 px corners.
- **Do** use the status colours consistently: green running, amber attention, red fault.

### Don't:
- **Don't** add neon or saturated RGB glows, heavy gradients, or flashy "pro audio plugin" chrome.
- **Don't** design or add a light theme; the app is pinned to dark.
- **Don't** use pure white text or fully opaque saturated fills.
- **Don't** use channel or band colours to mark buttons or for decoration.
- **Don't** add drop shadows.
- **Don't** move the main window's CPU meter or connection indicator, or add a second CPU meter.
