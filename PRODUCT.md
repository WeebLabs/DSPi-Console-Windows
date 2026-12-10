# Product

<!-- impeccable:product-schema 1 -->

## Platform

web

Recorded as `web` only because the schema has no Windows value. DSPi Console for Windows is a native desktop app (WinUI 3, Windows App SDK, .NET 10, x64 only). Windows and Fluent conventions win over web habits: native controls, title bar, keyboard shortcuts, settings pages and dialogs. A sibling Mac app (DSPi-Console-Mac) follows macOS conventions; the two share features and behaviour, not a single UI.

## Users

- **DIY speaker builders** tuning active speakers and subwoofers: crossovers, parametric EQ, time alignment, limiters and the matrix mixer, often alongside measurement tools and the built-in test signal generator and spectrum analyser.
- **Hi-fi and desktop listeners** using a DSPi as a USB audio interface at a desk or in a living room, with room EQ, loudness compensation, headphone crossfeed, upmixing and presets.

Both are hands-on enthusiasts who will happily learn a deep tool, and who often have the app and the board running together while they listen.

## Product Purpose

Console is the control application for DSPi, open-source firmware that turns a Raspberry Pi Pico (RP2040) or Pico 2 (RP2350) into a multi-output USB audio interface with an onboard signal processor. Console gives complete control of the device and applies every change live, with no reflashing. It also installs matching firmware, saves and loads presets and configuration files, and shares a board with other computers over DSPi Link.

Success: a user gets a speaker system or listening setup sounding right, confidently, without fear of damaging drivers or losing settings.

## Positioning

All three of these are defining, and future work should keep each of them true:

- **Open, inexpensive hardware:** commercial-grade DSP on a Pico with open-source firmware; Console makes it as capable as a commercial DSP.
- **Live control:** every parameter is applied live over USB, Wi-Fi or DSPi Link, with immediate feedback on the graph and meters.
- **Native on each OS:** a true native Windows app with a sibling native Mac app, rather than one cross-platform UI.

## Operating Context

- The board is connected over USB, over Wi-Fi (Pico W boards), or reached through another computer's DSPi Link hub or an ESP32 bridge. Some settings are wired-only.
- Users listen while they adjust; changes are audible at once, and some (gain, limiter, crossover) can endanger drivers.
- Settings live on the device. Console reads them on connect; edits can be saved to the device's flash, to presets on the device, or to files on the PC.
- Console and firmware versions must match exactly. Console probes the board and hides controls its firmware does not support, and shows a banner when versions differ.
- Updates are offered from GitHub releases, with an opt-in beta channel.

## Capabilities and Constraints

- Features: parametric EQ (graph editing), crossovers, output limiter, matrix mixer, routing, time alignment, loudness compensation, headphone crossfeed, volume leveller, psychoacoustic bass, subharmonic synthesizer, tube modeller, stereo upmixer and spatializer, AC-3/DTS decoding, test signal generator, spectrum analyser, control surfaces, input sources and pin/clock hardware configuration, presets, firmware install, DSPi Link sharing, Wi-Fi and Bluetooth setup, diagnostics.
- Feature parity with the Mac app and the current firmware is an ongoing goal; where the Mac has settled a design, Windows follows its behaviour in Windows form.
- The main window layout is settled: one CPU meter and the connection indicator stay where they are. Parity work changes behaviour in place rather than rearranging the window.
- Terminology follows the README: DSPi, Console, Firmware, DSPi Link, preset, channel, output, input source, control surface.

## Brand Commitments

- Names: **DSPi** (the device and firmware), **DSPi Console** / **Console** (this app), **DSPi Link** (sharing), publisher **Weeb Labs**.
- Voice: plain, precise and calm; British spelling (equalisation, analyser, colour); complete sentences that explain consequences.
- Release notes and What's New text use no em-dashes and never mention protocol or wire-version numbers.

## Evidence on Hand

- `README.md`: full feature reference, shortcuts, settings, DSPi Link and troubleshooting.
- `Images/screenshot.png`: the main window.
- `CHANGELOG.md` and `DSPiConsole/WhatsNew.json`: release history.
- `gui_specs.md`: the current window, backdrop, colour and channel-colour choices.
- No testimonials, user counts, reviews or benchmarks exist; future work must not invent them.

## Product Principles

1. **Never surprise the speakers.** Any action that could raise level or remove protection is deliberate, visible and reversible.
2. **The device is the truth.** The UI shows what the board actually holds, refreshes in place, and says plainly when a change was refused or could not be applied.
3. **Depth without clutter.** Expose every capability the firmware has, but keep the everyday controls (channels, EQ graph, levels) immediate and the hardware detail one level down.
4. **Native first.** Behave like a well-made Windows app, and match the Mac app in behaviour rather than appearance.
5. **Honest compatibility.** Hide what the connected firmware cannot do, and explain why a control is unavailable (wired-only, unsupported, version mismatch) rather than leaving it silently dead.
