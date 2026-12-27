This is the first full release of version 1.1.7. It includes everything from the version 1.1.7 beta series, and the changes below are new since [v1.1.7-beta3](https://github.com/WeebLabs/DSPi-Console-Windows/releases/tag/v1.1.7-beta3). It carries DSPi firmware v1.1.7. The features that version 1.1.7 adds to version 1.1.6, such as control over Wi-Fi, Bluetooth audio input, PWM outputs and device backup, are described in the notes for that beta.

**Presets should be backed up before anything is updated.** Installing firmware v1.1.7 on an RP2350 board can erase one stored preset. The backup must be made with the version of DSPi Console that matches the firmware on the board, because this release cannot read presets from a board running earlier firmware. With version 1.1.7-beta3, Export > Device Backup saves the whole board to one file, which this release can restore. With version 1.1.6, each preset is loaded and saved with Export > Preset File.

**The application must be updated before the firmware.** An earlier version of DSPi Console, including the version 1.1.7 betas, cannot control a board running firmware v1.1.7. The application should therefore be updated on every computer that controls the board before the new firmware is installed. This release still recognises a board running earlier firmware and can update it from Update Firmware in the menu, with the board connected by USB to the computer that runs the update.

## What's new

- **Settings save themselves:** The board now stores its own settings a few seconds after a change. The foot of the settings pages shows what is waiting to be stored, and Save Now stores it at once. Presets hold the sound, so changing a pin or an output no longer marks a preset as unsaved.
- **Undo in Settings:** An Undo button at the foot of the settings pages puts back the last change to the inputs, outputs and pins, the controls, or the device settings.
- **What a preset brings back:** Each preset may also bring back its input, its listening volume, its master volume and its own wiring. The most recent save or clearing of a preset may be undone.
- **Settings that belong to the board:** Output limiters, decoding settings and LG Sound Sync are no longer changed by loading a preset. Where they differed between presets, the firmware update keeps those of the startup preset.
- **Volume and preset at power-on:** The board may start at the volume last used or at a chosen volume, and with the preset last used or a chosen preset.
- **Tone Controls:** Bass, treble and tilt controls, with modes that follow the Quad 33 and Quad 34 preamplifiers, are available under Effects in the menu (Ctrl+Shift+E) and in the sidebar. A graph shows their effect, and the outputs to which they apply may be chosen.
- **Channel links:** Any input or output channels may be linked, so that a change to one is made to all of them. The settings and filter bands that are shared may be chosen for each link, and existing differences in level may be kept. Holding Alt changes one linked channel alone. Channel links replace the linking of input pairs.
- **Automations:** Macros are now called automations. An automation may start by itself when something on the board changes, may be limited by conditions, and may be started by a control.
- **AirPlay and VBAN inputs:** On a Pico 2 W, the board may receive audio over Wi-Fi by AirPlay or VBAN. These inputs are switched on under Settings > System > Wireless, and the board may switch to one of them when it starts playing.
- **Bluetooth audio input:** Its settings have moved to Settings > System > Wireless, and its switches take effect immediately. On a Pico 2 W, the AAC, aptX and aptX HD codecs are supported in addition to SBC.
- **Control over Bluetooth:** A board with a radio may be controlled over Bluetooth Low Energy, without a network or a USB cable. It is switched on under Settings > Connectivity > Bluetooth. This connection has been tested only against a simulated board and should be regarded as experimental.
- **Unplugging the USB cable:** The application now disconnects when the cable is unplugged and then connects again over Wi-Fi or Bluetooth, where that is allowed. It previously continued over Wi-Fi without disconnecting.
- **Number of outputs in use:** The number of outputs in use may be set, which frees the pins of the others. On an RP2350 board, the main outputs may also be switched off together.
- **Loudness:** The treble part of loudness compensation may be switched off separately. The compensation follows the ISO 226 equal-loudness contours more closely, so it sounds different at low volume.
- **Controls and displays:** One control may act on any set of channels, which replaces channel groups; existing groups are converted. A new control starts on pins that are not in use. A display may show the state of the Wi-Fi connection, and display pages may be given labels.
- **Auxiliary outputs:** An auxiliary output may return after a power cycle to the state in which it was left.
- **Erase Device and Reset Sound:** Erase Device clears the presets, the device settings or the wireless settings of a board separately. Reset Sound replaces Factory Reset and leaves the presets, pins and controls unchanged.
- **Clearer wording:** Labels, help texts and messages throughout the application have been shortened and rewritten in plain language.
- **Smaller changes:** The function menus of controls and automations open their submenus sooner, and Crossfeed has a headphones icon in the sidebar.

## Fixes

The following problems were present in version 1.1.7-beta3.

- **File dialogs as administrator:** Import and export dialogs, including those for device backups, did not open when the application ran as administrator.
- **Pin Overview:** Pins used by controls did not show the names of those controls.
- **AutoEQ level:** The level adjustment of an AutoEQ profile was always applied to the first two inputs. It is now applied to the inputs and outputs that are chosen for the profile.
- **Repeated reconnections:** After many reconnections, the application became slow and could no longer be closed.
- **Exiting:** The application could end with an error while closing.
- **Number fields:** Clicking into a gain or trim field and out again could change the setting to the rounded value on display.
- **Firmware:** A preset saved with Bluetooth as its input started on USB, lost Bluetooth packets could cause dropouts for the remainder of a stream, and a pin could remain driven after its output was moved to another pin. The full list is in the [firmware release notes](https://github.com/WeebLabs/DSPi/releases/tag/v1.1.7).

## Known issues

- Control over Bluetooth Low Energy has not been tested with a physical board.
- A board controlled over Wi-Fi or Bluetooth is not shared by this computer's DSPi Link hub.
- Firmware cannot be installed over DSPi Link, Wi-Fi or Bluetooth. A board is updated from a computer to which it is connected by USB.
- The routing section of an output channel's page lists only the first two input channels.

> Requires DSPi firmware v1.1.7, which is included with this release and may be installed from Update Firmware in the menu. A board running earlier firmware is recognised so that it may be updated, but it is not otherwise controlled until the update is installed.
