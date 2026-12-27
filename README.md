# DSPi Console for Windows

A native WinUI 3 control application for the [DSPi audio processor](https://github.com/WeebLabs/DSPi), open source
DSP Firmware that turns a Raspberry Pi Pico (RP2040) or Pico 2 (RP2350) into a capable multi-output USB audio
interface with an onboard signal processor.

DSPi Console provides complete control over the device: parametric equalisation, active crossovers, routing, time
alignment, tone controls, loudness compensation, headphone crossfeed, dynamics processing, bass enhancement, stereo
upmixing, physical control surfaces, automations and hardware configuration, all applied live over USB or Wi-Fi and
requiring no reflashing.

![Screenshot](Images/screenshot.png)

---

## Contents

- [Important: match Console and Firmware versions](#important-match-console-and-firmware-versions)
- [Getting started](#getting-started)
- [The main window at a glance](#the-main-window-at-a-glance)
- [Feature reference](#feature-reference)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [Settings](#settings)
- [DSPi Link](#dspi-link)
- [Troubleshooting](#troubleshooting)
- [Building from source](#building-from-source)
- [Project structure](#project-structure)
- [Related projects](#related-projects)
- [License and acknowledgements](#license-and-acknowledgements)

---

## Important: match Console and Firmware versions

**Run Console and Firmware at exactly the same version, including the same beta or hotfix suffix, unless a
particular release explicitly states otherwise.**

Console and Firmware share a private USB control protocol that evolves with each release. New parameters,
new wire layouts and new bulk-transfer sections are introduced together on both sides. Mixing versions is not a
supported configuration, and the consequences range from the merely confusing to the potentially damaging:

- Features silently disappear from the interface because the device does not answer the capability probe for them.
- Values are written to the wrong field, so a control that should set a frequency may set a gain instead.
- Bulk configuration reads are misparsed, which can leave the interface misrepresenting the state of the device.

Every release of DSPi Console names the Firmware version against which it is built, and every Firmware release
names the Console version that accompanies it. Update both together, and consult the release notes beforehand: if
a release is compatible with a wider range of versions, it will say so.

Console degrades gracefully where it can. It probes the device for each capability at connection time and hides
the controls the connected device's Firmware cannot support, rather than issuing commands the device would reject.
This behaviour is a mitigation, not a substitute for matched versions. When the connected device's Firmware differs
from the version Console expects, a banner across the top of the window says so and links to the matching release;
it can be hidden until Console is next started.

Firmware releases are published in the [DSPi Firmware repository](https://github.com/WeebLabs/DSPi/releases), and
Console releases on [this repository's releases page](https://github.com/WeebLabs/DSPi-Console-Windows/releases).

---

## Getting started

### 1. Requirements

**Hardware**

- A Raspberry Pi Pico (RP2040) or Pico 2 (RP2350) running DSPi Firmware, together with the DACs, amplifiers and
  optical receivers appropriate to your installation. The
  [Firmware repository](https://github.com/WeebLabs/DSPi) documents the wiring, the default GPIO assignments and
  the signal chain in detail.
- A USB cable that carries data. Charge-only cables will not enumerate the device.

**Software**

- Windows 10 version 1809 (build 17763) or later, 64-bit.
- The [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0). The Windows App SDK is bundled
  with the application, so this is the only prerequisite you need to install yourself.

### 2. Install Console

1. Download the latest `DSPi.Console.v<version>.zip` from the
   [releases page](https://github.com/WeebLabs/DSPi-Console-Windows/releases).
2. Extract the archive to a location of your choosing. The application is portable and requires no installer.
3. Run `DSPiConsole.exe`.

### 3. Install Firmware

Console carries the Firmware of its own version and installs it for you. Use this for a new board, or whenever
Console reports that the device's Firmware does not match it.

1. Open **Update Firmware** from the menu.
2. If the device is already running DSPi and Console can see it, click **Update Firmware**: the device restarts
   into its bootloader on its own. For a new board, hold the BOOTSEL button while connecting it to USB.
3. Console finds the board, writes the Firmware for its chip (RP2040 or RP2350), waits for it to restart, and
   confirms the version it reports. Near the end the board's drive disappears; that is normal, so leave it plugged in.

Before updating, **Export Configuration** saves the device's current settings to a preset file. To flash a build of
your own, the same window has a link that restarts the device into its bootloader without installing anything; the
board then appears as a removable drive named `RPI-RP2` (RP2040) or `RP2350`, and a `.uf2` copied onto it is installed.

### 4. Connect

Connect the device and launch Console. Detection is automatic: the title bar shows the connected device, and
the sidebar populates with the input and output channels your platform provides. If more than one DSPi device is
attached, a selection dialog appears.

Windows also presents the device as a standard USB audio interface. Select it as your playback device in the
Windows sound settings, and choose the desired format in the device's advanced properties. The number of input
channels Console displays follows the format Windows is streaming, so an eight-channel format yields eight
independently processed input channels.

### 5. Your first adjustments

**Equalise a channel.** Click a channel in the sidebar to open its editor. Each channel provides ten parametric
bands. Choose a filter type from the dropdown, then set the frequency, Q and gain. Values accept typed entry,
respond to the scroll wheel while Ctrl is held, and reset to their default on a right-click. The graph updates
continuously, and every change is applied to the device immediately. Click the channel again to return to the
dashboard.

**Or shape it on the graph.** On a channel page, each band appears as a coloured dot on the response graph.
Double-click empty graph to add a bell, drag a dot to move it, and scroll over it to change its width. See
[Editing filters on the graph](#editing-filters-on-the-graph).

**Build a crossover.** On an output channel, switch to the crossover tab. Each output provides four crossover
bands, each configured by family (Linkwitz-Riley, Butterworth or Bessel), type (low pass or high pass) and slope.
This is the configuration required to drive an active two-way or three-way system directly from the device's
outputs.

**Route your signal.** Open the matrix mixer with Ctrl+Shift+M. Rows are inputs, columns are outputs, and each
crosspoint carries an independent gain and a phase invert. Routing both input channels to a single output at
-6 dB, for example, produces a summed mono feed suitable for a subwoofer. Per-output gain, delay, mute and enable
controls sit alongside the matrix, and channels can be renamed to reflect their role in your system.

**Align your speakers.** Per-output delay is set in milliseconds from the matrix mixer or the channel editor.
Firmware compensates automatically for the differing latencies of its output paths, so the
values you enter correspond to acoustic delay.

**Save your work.** Changes to the sound are heard at once, but they are lost at power-off until you save them.
Pins, inputs, controls and the other device settings need no saving: the device stores them by itself. Press Ctrl+S, or choose **Save Preset** from the menu, to store them in one of the device's ten presets. An asterisk
beside the preset selector indicates unsaved changes. **Revert to Saved** discards them, **Reset Sound** returns the
sound to its defaults, and **Erase Device** clears the presets, the device settings or the wireless settings.

---

## The main window at a glance

- **Sidebar.** Lists the inputs at the top and the outputs beneath. Selecting a channel opens its editor;
  selecting it again returns you to the dashboard. Input pairs can be linked so that edits apply to both halves of
  a stereo pair at once. Each channel carries a colour that identifies its trace on the graph.
- **Dashboard.** The default view, which presents one card per channel or channel pair, summarising the filters in
  use along with live gain, delay and mute state.
- **Graph.** A hardware-accelerated frequency response plot, rendered with Win2D, that shows the combined response
  of every visible channel. Visibility pills below the plot toggle individual channels and retain their state
  between sessions. Opening a channel editor narrows the graph to that channel; returning to the dashboard
  restores your saved configuration. The graph can also be detached into its own window, which optionally follows
  the selected channel.
- **Toolbar.** Provides direct access to the matrix mixer, settings, loudness compensation, crossfeed,
  psychoacoustic bass, the volume leveller, the statistics window and the master EQ bypass. Left-clicking a
  processing icon toggles the feature; right-clicking opens its settings window.
- **Preset selector, source selector and master volume.** These occupy the foot of the window, and comprise the
  active preset slot with its dirty indicator, the input source (USB, S/PDIF, I2S or ADAT, according to what the
  hardware supports), and the device-side master volume.

---

## Feature reference

### Parametric equalisation

- Ten parametric bands per channel, on every input and every output.
- Filter types: peaking, low shelf and high shelf at both 6 dB and 12 dB per octave, low cut and high cut at both
  6 dB and 12 dB per octave, notch, all pass at 6 dB and 12 dB per octave, and Linkwitz Transform.
- Per-band bypass, so a band can be taken out of circuit without losing its settings.
- Linkwitz Transform is offered on output channels only, as it exists to reshape a sealed-box driver's roll-off.
  Its four parameters (driver f0 and Q0, target fp and Qp) are edited in a popover with Cancel and Apply buttons,
  so a partially entered value is never applied to your speakers. The popover reports the resulting DC boost as
  the parameters are edited.
- Input channels can be linked so that a single edit applies to both halves of a stereo pair.

### Editing filters on the graph

On a channel page you can create and shape the parametric bands directly on the response graph, much like a modern
plug-in EQ. Every change reaches the device as you make it, the band list below follows along, and the change is
saved into the channel when you let go.

Each band appears as a dot in its own colour, the same colour as its number and bypass dot in the band list, with a
soft fill showing what that band contributes. Only the dot takes clicks: a click on a fill behaves as a click on
empty graph, so a new band can be placed anywhere. Editing is available when a device is connected and the
channel's curve is visible. It pauses while the crossover tab is open, since crossover bands are edited there, and
in the pop-out graph when it does not follow the main window's selection. On a linked input pair, every edit is
copied to the partner channel. With **Gain affects displayed level** on (Settings, Graphing), the curve includes the
channel's output gain or input preamp, and the dots and fills move with it, so they stay on the curve. Band values are
always the band's own: a band placed at a point takes the gain that puts its dot there.

- **Adding bands.** Double-click empty graph to add a bell at the pointer's frequency and level. Ctrl-click to open
  a card of shapes: pick a shape, then its slope where it has two (6 or 12 dB, or 180 or 360 degrees for an all
  pass). Or press on the curve itself and pull: a new band is drawn out of it, a low shelf near the left edge, a
  high shelf near the right and a bell elsewhere. New bands take the lowest band that is off; when every band is in
  use the graph says so.
- **Selecting.** Click a dot to select it, Ctrl-click to add or remove it, Shift-click to take every band between,
  in frequency order. Drag across empty graph to select the dots inside a box. Clicking a band's number in the list
  selects it too, with the same modifiers. Ctrl+A selects every band and Tab steps through them.
- **Dragging.** Drag a dot to change frequency and gain. A 12 dB cut's height is its resonance (Q); notches, all
  passes and 6 dB cuts move in frequency only. Several selected bands move together. Hold Shift for fine movement,
  Alt to lock to one axis, or Ctrl from the start to change Q instead. Pressing Ctrl after a drag has begun scales
  the selection's gains in proportion rather than moving them by the same number of decibels. Alt-click a dot to
  bypass it.
- **Scroll wheel.** Over a dot or its fill, the wheel changes Q and Ctrl-wheel changes gain; Shift gives finer
  steps. With bands selected, the wheel adjusts the selection. Over the dB labels at the left edge, the wheel zooms
  the graph's range.
- **The band chip.** A small card beside the dot shows the band's shape, frequency, gain and width. Drag a value
  up or down, scroll over it, or double-click it to type. Frequency accepts Hz, kHz ("2k") and note names ("A4",
  "C#2+13"). Tab moves to the next value. The shape button turns the card to a page of shapes and slopes, and the
  power button bypasses the band.
- **Menus and keys.** Right-click a dot for slope, bypass, invert gain and delete; right-click empty graph to select
  or deselect everything. Delete removes the selected bands, Escape deselects, the left and right arrows move them
  by a semitone, and up and down change their gain (Alt-up and Alt-down change Q).

The gear at the graph's top right opens its options: **Graph Setup** (scale, grids, the pointer readouts, grid
opacity, line width, glow and phase) and **Pop Out Graph**.

### Crossovers

- Four crossover bands per output channel, independent of the parametric bands.
- Linkwitz-Riley at 12, 24, 36 and 48 dB per octave.
- Butterworth from 6 to 48 dB per octave in 6 dB steps.
- Bessel at 12, 24, 36 and 48 dB per octave.
- Family, type and slope are chosen from separate pickers, which reduces the common case (a Linkwitz-Riley
  fourth-order pair at a given frequency) to a small number of selections.

### Output limiter

Each output has a brickwall lookahead peak limiter (firmware 1.1.6 beta 4 or later). Its icon, a gauge with a
needle, sits under the mute button on the output's page: grey when off, the accent colour when on, and orange while
it is reducing gain. Click the icon to switch the limiter on or off; right-click it for the settings.

- **Threshold:** the ceiling in dBFS, from -30 to 0 (default -1, which leaves room for the overshoot a DAC can
  produce between samples). The limiter runs after every gain stage, so no sample leaves the output above it.
- **Release:** how fast the gain recovers after a peak, 10 to 1000 ms (default 100).
- **Link group:** outputs in the same group (1 to 4) act as one limiter. They share on/off, threshold and release,
  and each applies the deepest reduction any of them needs, so a stereo image cannot shift. An output joining a
  group takes on its settings.
- **Copy to all outputs** gives every output this one's settings, leaving the groups alone; **All outputs** links
  every stereo pair, unlinks them all, or switches every limiter off.

While any limiter is on, every output is delayed by 32 samples. The limiters belong to the device, which stores them
by itself; loading a preset does not change them.

### Matrix mixer

- A full routing matrix from every input channel to every output channel, with independent gain and phase invert
  at each crosspoint.
- Per-output gain, delay, mute and enable.
- Editable channel names that propagate throughout the interface, including the dashboard, the graph legend and
  the control surface binding targets.
- A safety interlock warns before you enable outputs that contend for the same hardware resource.
- Disabled output columns are dimmed and inert, making the reason for a silent channel immediately apparent.

### Channel links

Any input or output channels can be linked, so that a change to one is made to all of them. The link button on a
channel's page chooses the channels, the settings and filter bands they share, and whether existing differences in
level are kept. Hold Alt to change one linked channel alone.

### Tone controls

Bass, treble and tilt, with a graph of their effect and a choice of the outputs they apply to (Ctrl+Shift+E).

### Loudness compensation

Loudness compensation applies volume-dependent equalisation derived from the ISO 226 equal-loudness contours,
restoring the bass and treble that the ear loses at low listening levels. The reference SPL and the strength of the
correction are both adjustable, the resulting curve is drawn live, and on Firmware that supports it you may choose
precisely which output channels receive the compensation.

### Headphone crossfeed

Crossfeed applies a BS2B-derived process, with optional interaural time delay, that softens the unnaturally wide
channel separation of headphone listening. Three classic presets are provided (Default, Chu Moy and Jan Meier)
along with a custom mode that exposes the cutoff frequency and feed level directly. The set of output pairs that
receives crossfeed is selectable on Firmware that supports it.

### Volume leveller

The volume leveller is an RMS-based, soft-knee upward compressor that lifts quiet passages toward a target level
without ever making loud passages louder. Controls cover the amount, the speed (slow, medium or fast), the maximum
gain it is permitted to apply, a gate threshold below which it remains inactive, and an optional 10 ms lookahead
for improved transient handling. The channels that feed the shared level detector and the channels to which the
resulting gain is applied are selected independently.

### Psychoacoustic bass

Psychoacoustic bass provides missing-fundamental enhancement for small speakers, synthesising a harmonic series
that the ear interprets as bass the driver cannot physically reproduce. The cutoff frequency, harmonic level,
clipper drive, even-to-odd harmonic character and the amount of original bass retained are all adjustable, with
starting-point presets and per-output selection.

### Subharmonic synthesizer

The opposite of psychoacoustic bass: an octave divider in the style of the dbx 120A that adds a real fundamental an
octave below the program's bass, for a system that can play it (firmware 1.1.6 beta 4 or later). Three program
bands (48 to 72, 72 to 112 and 112 to 160 Hz) each drive their own divider, producing a sub at 24 to 36, 36 to 56
and 56 to 80 Hz at its own level, followed by a gentle 70 Hz LF boost.

- **Bands:** a graph shows the program bands, the subs synthesized from them, the boost and the ceiling. Each band
  level runs from Off to +12 dB. **Apply preset** holds four starting points.
- **Headroom cost:** the most the current setting can add, read from the device. Lower the preamp on the inputs
  feeding the processed outputs by that much to stay clear of clipping.
- **Selectivity:** All material, Percussive (a sub burst after each attack, for kicks) or Sustained (a sub once a
  note has rung, for bass lines), with Depth and Hold.
- **Sub ceiling:** a soft limit on the synthesized sub alone, from -40 dBFS to Off.
- **Outputs:** the outputs it processes, each with a meter of the sub it carries, and Link output pairs (one sub per
  pair from its mono sum, on by default).
- **Solo** mutes the program on the processed outputs so the sub can be heard on its own. It is never saved and
  switches off when the window closes.

### Tube modeller

Valve-style harmonic colour, supply sag and a tube amplifier's output stage (firmware 1.1.6 beta 4 or later).

- **Basic** shows the selected tube, glowing while the modeller is on and brightening with the signal, a shelf of
  sixteen tubes (preamp triodes, pentodes and power stages), Drive and Mix.
- **Advanced** adds the transfer curve with the second and third harmonic of a full-scale sine, the tube picker,
  Output Trim, the character controls each tube loads (bias, asymmetry, knee hardness, sag), the rectifier, and the
  output stage (damping factor and speaker resonance). Editing a character control makes the tube Custom.
- **Apply preset** holds five starting points, each setting every control apart from the character.

The window remembers which mode it was left in.

### Stereo spatializer

**Width** widens or narrows the stereo image, on speakers or headphones. **Crosstalk Cancellation** lets a pair of
speakers place sound beyond their own positions. The effect runs on the output pairs you choose.

### Stereo upmixer

The upmixer derives centre and surround channels from a stereo source on RP2350 devices. Centre and surround
extraction each offer two engine modes (Sinner and Logician) with their own conditioning controls: extraction
strength, centre width, presence, correlation threshold, attack and release, detector bass cut, surround delay,
high-pass and low-pass filtering, and decorrelation. A live telemetry strip shows the measured correlation and
explains why the upmixer is parked whenever it is not producing output. Controls that do not apply to the current
mode are hidden rather than greyed out, and the matrix mixer labels the derived rows while the upmixer runs.

### Test signal generator

The test signal generator runs on the device itself, and produces sine and square tones, white and pink noise, and
logarithmic, linear or stepped sweeps for calibration and troubleshooting. The target channels and the level are
both selectable. The generator can optionally bypass the DSP chain entirely, which is useful for verifying an
output path in isolation, decorrelate the channels, or step through one channel at a time. Because it runs on the
device, it exercises the entire output path rather than the host playback stack alone.

### Control surfaces

Control surfaces bind physical controls attached to the device's spare GPIO pins to DSP parameters, so that the
device can be operated without a computer. Supported control types are buttons, switches, potentiometers, rotary
encoders, plain LEDs, PWM LEDs, infrared receivers and I2C character or OLED displays. Each binding pairs a
control with a parameter and an action: absolute adjustment, stepped increment or decrement, toggle, set, follow,
momentary, trigger, or one of the LED indicator behaviours. Parameters include volume, mute, preset selection,
input source, the processing blocks, per-output gain and delay, individual filter parameters, and CPU load. A
dimmable LED can also carry a brightness limit, which scales its whole range rather than clipping the top of it,
so a panel of mismatched indicators can be evened out. Infrared remotes are handled by a learning mode that
captures NEC, RC5 and RC6 codes directly from the handset. One control can act on any set of channels, which are
presented using your own channel names. Control surfaces are edited under Settings > Control.

A display is wired to a pair of I2C pins and shows what the device is doing. Whatever a control can drive, a page
can show. The panel can rest on one page, cycle a chosen set of them, or cycle
everything the device has, and whatever it is resting on, a parameter that just changed pops up for a moment
before it returns. Pages carry the value in large text or behind a level bar on the panels that can draw one, and
each of the two lines is placed left, centre or right. With a button and an encoder the panel also becomes a
front-panel editor: one control browses pages, another arms editing, and the first then adjusts whatever is on
screen until the editing timeout disarms it again.

### Automations

An automation is a list of actions with waits between them. It can be started from Console, by a control, or by
itself when something on the device changes, and conditions can limit when it runs. Automations are edited under
Settings > Control and run on the device, without a computer.

### Input sources and hardware configuration

The device is not limited to USB. Depending on your hardware, it also receives S/PDIF, I2S and ADAT, and on a
Pico W or Pico 2 W also Bluetooth. A Pico 2 W adds AirPlay and VBAN. The source selector offers the inputs that are switched on,
and the settings window provides a page for each. AC-3 and DTS on the S/PDIF input are decoded on RP2350 devices.

- **Main Outputs** sets how many outputs are in use, the type of each (S/PDIF, I2S or PWM) and its GPIO pin.
- **Master Clock** holds what every interface shares: the default sample rate the device generates as clock master,
  and the master clock supplied to external DACs, with the pin it is generated on and its multiplier.
- **ADAT** configures both directions of the optical link on RP2350 devices: the eight-channel output and the
  eight-channel input, each with its enable and data pin, plus which end of the incoming lightpipe owns the clock
  and whether it is locked.
- **I2S** covers the whole interface, input and output together because they share the clocks: master or slave with
  a lock indicator, the bit and word clock pins, the optional separate pair for slave mode, and the multichannel
  input's channel count and per-pair data pins.
- **S/PDIF** configures the receiver, including multiple selectable instances on Firmware that supports them,
  and LG Sound Sync, which decodes volume and mute messages sent by LG televisions over TOSLINK.
- **External Mute Control** drives a DAC's hardware mute pin, so that muting produces true silence rather than a
  low signal level.
- **Control Interfaces** configures the device's UART and I2C interfaces.

### Presets and files

- **Device presets.** Ten slots on the device, each with a user-defined name. Save with Ctrl+S, revert to the
  stored version, or choose which slot loads at startup. Each preset can also bring back its input, its listening
  volume, its master volume and its own wiring.
- **Preset files.** The entire device configuration can be exported to a `.dspipreset` file, which may then be
  imported at a later date or onto another device. A preset file carries the input preamps, volumes, input source,
  loudness, crossfeed, volume leveller, psychoacoustic bass, upmixer, every channel's name, delay, gain, mute and
  enable state along with its EQ and crossover bands, every matrix crosspoint, and the physical I/O wiring. Volume
  levels and I/O configuration are separate options when importing, disabled by default, and anything the
  connected device cannot accept is reported rather than discarded silently.
- **Device backups.** Everything a board stores can be saved to a `.dspibackup` file from Export > Device Backup
  and restored from Import > Device Backup: every stored preset, the startup preset and preset modes, unsaved
  changes, device and input names, output latency, Control Surfaces, the UART and I2C control interfaces and the
  wireless settings. A backup from newer firmware restores onto older firmware, applying what the installed
  firmware provides and listing the rest. The Wi-Fi password and Bluetooth pairings cannot be read from the board
  and are not included.
- **Filter files.** Filter sets can be imported and exported in the DSPi multi-channel text format or in Room EQ
  Wizard (REW) format, which allows a measured room correction to be applied directly. A channel selection dialog
  determines the channels to which an imported file is applied.
- **AutoEQ.** Search the AutoEQ database of over a thousand headphone measurements and apply a profile together
  with its recommended level adjustment to any inputs or outputs in a single step. Frequently used models can be kept in a favourites
  menu, and the bundled database can be refreshed from within the application.

### Spectrum analyser

With firmware that includes it, the DSPi can analyse the spectrum of any of its channels, on the input side (after
each input's own EQ) or the output side (exactly what each output plays). The response graph shows it behind the
filter curves as a soft fill in each channel's own colour, on its own scale from -90 dBFS at the bottom to +6 dBFS
at the top. Below 200 Hz the reading comes from a bank of third-octave filters; above it, from the FFT. With a single
channel selected, the graph shows the FFT's finer detail above the bass, and a thin contour traces the peak hold.

The gear at the graph's top right chooses what is shown. Pick Inputs or Outputs, then click the channels to include;
Clear hides the spectrum. The FFT Graph switch draws it on the graph, and the RTA Bars switch adds a strip of
third-octave bars under the graph, one cell per channel. Drag the strip's bottom edge to change its height; its own
gear (shown on hover) sets how many columns the cells use and opens the analyser window.
The dashboard remembers its choice. A channel page starts on its own channel each time it opens.

The Spectrum Analyser window (Ctrl+Shift+A) shows the open page's spectrum at a larger size, as curves, as
third-octave bars, or both. A click on a channel name in its header hides that channel in the window only. The
status line reports how often each channel refreshes, the frame rate, and how much of the DSPi's main loop and
audio time the analyser is using.

The analyser runs only while something on screen shows it, and stops on the device as soon as nothing does.

Settings › Graphing › Spectrum Analyser sets how strongly the spectrum is drawn on the graph, the peak hold and the
smoothing between device frames, the lowest and highest level shown, and the device's transform size, averaging and peak
decay. The DSPi forgets those three at every power cycle, so Console remembers them and sends them whenever the
analyser starts. A larger transform resolves finer detail but refreshes each channel less often.

### Monitoring and diagnostics

- Peak metering on every channel, with clip indication.
- Per-core CPU load, which indicates the processing headroom remaining.
- The statistics window (Ctrl+Shift+T) reports the platform, Firmware version and serial number, the system clock,
  core voltage, sample rate and temperature, S/PDIF error counters, USB audio ring statistics, and buffer
  fill levels with high and low watermarks that can be reset on demand.
- A bulk endpoint monitor (Ctrl+Shift+I) decodes the raw control traffic between Console and the device. It is
  primarily a development aid, but it is also valuable when diagnosing an unusual configuration.

---

## Keyboard shortcuts

| Shortcut | Action |
|----------|--------|
| Ctrl+I | Import filters |
| Ctrl+E | Export filters |
| Ctrl+S | Save preset |
| Ctrl+Shift+B | Browse AutoEQ profiles |
| Ctrl+Shift+M | Matrix mixer |
| Ctrl+Shift+L | Loudness compensation |
| Ctrl+Shift+E | Tone controls |
| Ctrl+Shift+X | Crossfeed |
| Ctrl+Shift+P | Psychoacoustic bass |
| Ctrl+Shift+S | Subharmonic synthesizer |
| Ctrl+Shift+D | Tube modeller |
| Ctrl+Shift+U | Stereo upmixer |
| Ctrl+Shift+R | Stereo spatializer |
| Ctrl+Shift+V | Volume leveller |
| Ctrl+Shift+A | Spectrum analyser |
| Ctrl+Shift+G | Test signal generator |
| Ctrl+Shift+T | Statistics |
| Ctrl+Shift+I | Interrupt monitor |
| Alt+F4 | Close the window (quits, or hides it in the notification area when that is on) |

The tool-window letters match DSPi Console for macOS. Preset files are imported and exported from the Import and Export menus.

Numeric fields throughout the application share the same conventions: type a value directly, hold Ctrl and scroll
to adjust it, or right-click to reset it to its default.

---

## Settings

The settings window is organised into sections:

- **General > Device.** The board's name, the delay between its input and output, and its input source names; the
  preset and the volume it starts with; and when it stores its settings.
- **General > App.** How Console behaves on this PC: the preset save button beside the preset selector, and
  keeping Console running in the notification area or opening it at login.
- **Graphing > Style, Scale and Grid & Labels.** Control the appearance of the frequency response plot, including
  its frequency and amplitude ranges, gridlines, labels, and whether inactive channels are drawn as dotted traces.
- **System.** Covers output pin assignment, the master clock, the ADAT, I2S and S/PDIF interfaces, and external
  mute control, as described above, with an overview of every pin. **Wireless** switches on audio input over
  Bluetooth, AirPlay and VBAN.
- **Connectivity > Wi-Fi, Bluetooth and DSPi Link.** Join the device to a Wi-Fi network, control it over Wi-Fi or
  Bluetooth, and share this PC's DSPi on the network or find devices other hubs share. See
  [DSPi Link](#dspi-link).
- **Control > Automations and Control Surfaces.** Build lists of actions that run by hand or by themselves, and
  bind physical controls and an IR remote to DSP parameters. Also covers the UART and I2C control interfaces and auxiliary outputs.
- **Advanced > Debug.** Provides diagnostic options intended for development and for investigating unexpected
  behaviour.
- **About.** Shows the application version, the platform and the Firmware version reported by the connected device.

Changes take effect at once, and the device stores them by itself a few seconds later. The foot of each device page
shows whether anything is still waiting to be stored; **Save Now** stores it at once and **Undo** puts back the last
change.

---

## DSPi Link

DSPi Link lets you control a DSPi over your local network instead of a USB cable. A DSPi is shared by a **hub**,
and anything that connects to a hub is a **client**.

There are two kinds of hub:

- **A computer running Console** (Windows or Mac) shares the DSPi plugged into it by USB.
- **An ESP32 bridge** is a small Wi-Fi board wired to a DSPi's serial port. It needs no computer, so the DSPi can
  sit anywhere on your network.

There are two kinds of client:

- **Console on another computer** lists shared devices in its device list and controls them exactly as it
  controls a local one.
- **A web browser** on a phone, tablet or computer opens a control page that the hub serves itself.

DSPi Link works only on your local network. Do not forward its port (11915) on your router. To reach your devices
away from home, use a VPN such as Tailscale or WireGuard.

### Sharing a DSPi from this PC

1. Plug the DSPi into this PC.
2. Open **Settings > Connectivity > DSPi Link**.
3. Turn on **Share Devices on This Network**. The status line shows the address clients can use, such as
   `192.168.1.53:11915 · No clients connected`.
4. Under **This hub**, give the hub a **Name**. Clients see it after each device's name, for example
   **DSPi via Studio PC**.
5. Choose the **Access**:
   - **Open** (the default). Anyone on the network gets full control without a code. Use this only on a network
     you trust.
   - **Require Pairing**. Each new client must enter a six-digit code before it can connect. See
     [Pairing a client](#pairing-a-client).

Windows has two checks of its own, and the DSPi Link page warns about each one:

- **Windows Firewall.** The first time another device connects, Windows may ask whether DSPi Console may accept
  connections. Choose **Allow**. If the page says the firewall is blocking other computers, click **Allow in
  Windows Firewall** and approve the prompt.
- **Public networks.** Windows hides a PC from other devices on a network marked Public. If this is your home or
  studio network, click **Open Network Settings** and set it to **Private**.

Clients stay connected only while this PC is awake and Console is running. To keep sharing without the main
window open, use **Settings > General > App**:

- **Show in the notification area** puts an icon in the notification area, filled while sharing. Closing the main
  window then hides Console there instead of quitting, and sharing carries on. **Minimise to Notification Area**
  in the main menu does the same. Click the icon to bring the window back, or right-click it for sharing,
  pairing and Quit. **Exit** in the main menu always quits.
- **Open at login** starts Console when you sign in, and **Start in the notification area only** keeps the
  window closed when it does.
- **Keep this PC awake while sharing** stops the PC going to sleep on its own while clients rely on it.

Windows may tuck a new notification icon into the overflow behind the arrow on the taskbar. To keep it in view,
turn DSPi Console on under **Windows Settings > Personalisation > Taskbar > Other system tray icons**, or drag the
icon out of the overflow.

### Pairing a client

When the hub requires pairing, a client asks for a code the first time it connects. The code proves the client is
yours; after that, the client remembers its pairing and connects without asking again.

1. On the hub PC, open **Settings > Connectivity > DSPi Link** and click **Pair a New Client** under **Paired
   clients**. A six-digit code appears. It lasts two minutes. **Allow a New Client...** on the notification icon
   does the same and shows the code in a notification.
2. On the client, choose the shared device. Console shows **Pair with** followed by the hub's name. Type the code
   and click **Pair**. A browser shows a similar box.
3. The client appears under **Paired clients**.

Each paired client has a role, which you can change at any time from the list next to its name:

| Role | What the client can do |
|---|---|
| **Viewer** | Watch levels, meters and settings, but change nothing. |
| **Control** | Change the sound live: EQ, volume, routing, delays and effects. A Control client cannot save presets to the device, change pins or wiring, edit control surfaces or factory reset it. |
| **Admin** | Everything, including saving presets, pins and wiring, control surfaces and factory reset, and managing the hub. |

To stop a client connecting, click **Remove** next to it. If it is connected at that moment, it is disconnected
straight away. To use it again, pair it again.

While access is **Open**, every client is an Admin. Switching to **Require Pairing** disconnects any client that
has not paired.

### Using a shared DSPi from this PC

1. Open **Settings > Connectivity > DSPi Link**.
2. Under **Other hubs**, turn on **Find hubs automatically**. Every hub Console finds is listed.
3. Shared devices appear in the device list at the bottom of the main window, named with the hub they are on,
   for example **DSPi via Studio Mac**.
4. Choose the device. If the hub requires pairing, enter its code (see [Pairing a client](#pairing-a-client)).

If a hub does not appear, click **Add by Address...** and type its address. Any of these forms work:

- An IP address or name, such as `192.168.1.58` or `studio.local`. The standard port, 11915, is assumed.
- An address with a port, such as `192.168.1.58:12000`.
- An IPv6 address in square brackets, such as `[fe80::1%12]:11915`.

Addresses you add stay in the list, with **Remove** to take them out. This PC's own hub is never listed.

When another console holds the device for a moment (while it saves a preset, for example), changes made here are
refused and the status bar says so for a few seconds. The spectrum analyser is shared too: when another console
chooses what it shows, this one follows and says **Following another console**, and **Take control** switches it
back.

Firmware updates do not work over DSPi Link. To install firmware, plug the DSPi into this PC by USB, or update it
from the computer it is plugged into.

### Using a browser

Open the hub's address in a browser on the same network, with `http://` in front:

- For a PC or Mac hub, use the address on the status line on its DSPi Link settings page, such as
  `http://192.168.1.53:11915`.
- For an ESP32 bridge, use the address its setup page showed, such as `http://dspi-bridge-1b34.local:11915`.

If the hub requires pairing, the page asks for a code the first time, as Console does.

### ESP32 bridges

An ESP32 bridge connects to the DSPi's UART with three wires and joins your Wi-Fi. Its
[guide](https://github.com/WeebLabs/DSPi-Link/tree/main/bridge/esp32) covers wiring, installing its firmware from
a browser, Wi-Fi setup and resets. The one step done in Console is turning on the DSPi's serial port: with the
DSPi plugged in by USB, open **Settings > Control > Control Interfaces** and set **Enable UART** on, **TX pin**
GPIO 16, **RX pin** GPIO 17, **Baud rate** 1000000 and **Push notifications** on, then click **Apply**. The DSPi
keeps these settings, even through a factory reset. Settings on that page cannot be changed through a bridge,
because the DSPi accepts them only over USB.

### DSPi Link troubleshooting

| Problem | What to try |
|---|---|
| A hub does not appear under **Other hubs** | Make sure both are on the same network. A guest network, a separate VLAN or "client isolation" on the access point hides hubs from each other. If this PC's network is marked Public, set it to Private. You can also add the hub by its IP address. |
| Other devices see this PC's hub but cannot connect | Windows Firewall is blocking them. Click **Allow in Windows Firewall** on the DSPi Link page. |
| **Share Devices on This Network** says the port is in use or reserved | Another program has port 11915, or Windows has reserved it. Choose another **Port** under **This hub**. |
| Pairing failed | A PC or Mac hub's code lasts two minutes. Click **Pair a New Client** for a fresh one. For a bridge, use the PIN you chose when setting it up. |
| Clients keep disconnecting | The hub went to sleep, or Console quit. Turn on **Keep this PC awake while sharing**, and **Show in the notification area** so closing the window does not quit Console. |
| A `.local` address does not open | Some systems cannot look up `.local` names. Use the IP address instead. |
| A setting is refused from another computer | The client is a Viewer or Control client. On the hub, set its role to **Admin** to save presets or change wiring. |

---

## Troubleshooting

**Console reports that no USB devices are visible to libusb.** The DSPi vendor interface has not been bound to
the WinUSB driver. Assigning WinUSB to the vendor interface with a tool such as Zadig resolves this. Note that
this applies to the vendor control interface only, and does not affect the standard USB audio interface that
Windows uses for playback.

**Controls or entire windows are missing.** Console hides any feature for which the connected device's Firmware
does not report support. This is almost always a version mismatch: confirm that the Firmware version matches the
Console version, including any beta or hotfix suffix. **Update Firmware** in the menu installs the matching version.

**The device is not detected at all.** Verify that the cable carries data, that the device enumerates as a USB
audio interface in the Windows sound settings, and that Firmware has finished flashing (a board left in
bootloader mode presents itself as a removable drive rather than an audio device).

**The sound is not what you left after a power cycle.** Changes to the sound are not kept until you save them. Press
Ctrl+S to save them to the current preset.

---

## Building from source

Requirements:

- .NET 10 SDK
- Visual Studio 2026 with the .NET Desktop Development workload and the Windows App SDK C# components

```bash
dotnet build -p:Platform=x64
```

The platform must be specified explicitly: the default `AnyCPU` configuration fails because the Windows App SDK
requires an explicit runtime identifier. This project targets x86_64 only.

Alternatively, open `DSPiConsole.sln` in Visual Studio 2022 and build with Ctrl+Shift+B.

---

## Project structure

```
DSPiConsole-Windows/
├── DSPiConsole/                        # WinUI 3 application
│   ├── MainWindow.xaml(.cs)            # Sidebar, dashboard, channel and crossover editors, graph
│   ├── MatrixMixerWindow.xaml(.cs)     # Routing matrix and per-output controls
│   ├── GraphWindow.xaml(.cs)           # Detachable frequency response plot
│   ├── LoudnessWindow.cs               # ISO 226 loudness compensation
│   ├── CrossfeedWindow.cs              # BS2B headphone crossfeed
│   ├── VolumeLevellerWindow.cs         # Upward compression
│   ├── PsychoacousticBassWindow.cs
│   ├── UpmixerWindow.cs                # Stereo to centre and surround upmixing
│   ├── TestSignalsWindow.cs            # Onboard signal generator
│   ├── ControlSurfacesWindow.xaml(.cs) # GPIO and infrared control bindings
│   ├── StatsWindow.cs                  # Telemetry and buffer statistics
│   ├── InterruptMonitorWindow.cs       # Notification endpoint log
│   ├── Settings/                       # Settings shell, registry and pages
│   ├── Controls/                       # Bode plot, meters, CPU display
│   ├── Dialogs/                        # AutoEQ browser, channel pickers
│   ├── Services/                       # Filter and preset file handling, AutoEQ database
│   └── ViewModels/                     # Application state and device commands
├── DSPiConsole.Core/                   # Platform-independent models and DSP mathematics
│   ├── Models/                         # Channels, filters, crossovers, control surfaces, status
│   └── DspMath.cs                      # Biquad and crossover coefficient calculation
└── DSPiConsole.Usb/                    # USB transport
    ├── DspDevice.cs                    # Vendor control protocol over LibUsbDotNet
    └── BulkParamsParser.cs             # Bulk configuration decoding
```

---

## Related projects

- [DSPi](https://github.com/WeebLabs/DSPi): Firmware itself, along with the hardware documentation, the signal
  chain reference and the USB control protocol specification.
- [DSPi Console for macOS](https://github.com/WeebLabs/DSPi-Console): the macOS application.
- [DSPi Console for Linux](https://github.com/WeebLabs/DSPi-Console-Linux): a Qt and Rust port for Linux.
- [dspictl](https://github.com/WeebLabs/dspictl): command line control, which is useful for scripting and
  automation.
- [DSPiCliRemote](https://github.com/WeebLabs/DSPiCliRemote): web- and application-based remote control.

The [official Discord server](https://discord.gg/RCyqxAQ5xS) is the best place for development updates,
discussion and assistance.

---

## License and acknowledgements

Released under the GNU General Public License v3.0.

- Headphone correction profiles are drawn from the [AutoEQ project](https://github.com/jaakkopasanen/AutoEq).
- Crossfeed is derived from the BS2B algorithm.
- Loudness compensation follows the ISO 226:2003 equal-loudness contours.
