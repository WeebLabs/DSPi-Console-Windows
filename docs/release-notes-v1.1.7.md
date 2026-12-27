This is the first full release of version 1.1.7, collecting the entire version 1.1.7 beta series into one build. It carries DSPi firmware v1.1.7.

**The application must be updated before the firmware.** Firmware 1.1.7 changes how the application and the board communicate, and the final version differs from every beta. An earlier version of DSPi Console, including the 1.1.7 betas, cannot control a board running firmware v1.1.7. The application should therefore be updated on every computer that controls the board before the new firmware is installed. This release still recognises a board running earlier firmware and can update it from Update Firmware in the menu, with the board connected by USB to the computer that runs the update.

## New since v1.1.7-beta3

- **Settings save themselves:** The board now stores its own settings a few seconds after a change. The foot of every settings page shows what is waiting to be stored, and Save Now stores it at once. Presets hold only the sound, so changing a pin or an output no longer marks a preset as unsaved.
- **Undo in Settings:** An Undo button at the foot of the settings pages puts back the last change to the inputs, outputs and pins, the controls, or the device settings.
- **What a preset brings back:** Each preset may also bring back its input, its listening volume, its master volume and its own wiring. The most recent save or clearing of a preset may be undone.
- **Volume and preset at power-on:** The board may start at the volume last used or at a chosen volume, and with the preset last used or a chosen preset.
- **Tone Controls:** Bass, middle and treble controls are available under Effects in the menu (Ctrl+Shift+E) and in the sidebar, with a graph of their effect and a choice of the outputs to which they apply.
- **Channel links:** Any input or output channels may be linked, so that a change to one is made to all of them. The settings and filter bands that are shared may be chosen for each link, and existing differences in level may be kept. Holding Alt changes one linked channel alone.
- **Automations:** Macros are now called automations. An automation may start by itself when something on the board changes, may be limited by conditions, and may be started by a control.
- **Number of outputs in use:** The main outputs may be switched off together, and the number of outputs in use may be set, which frees the pins of the others.
- **Loudness:** The treble part of loudness compensation may be switched off separately.
- **Auxiliary outputs:** An auxiliary output may return after a power cycle to the state in which it was left.
- **Controls for several channels:** One control may act on any set of channels, which replaces channel groups.
- **AirPlay and network audio inputs:** On a Pico W or Pico 2 W, the board may receive audio over Wi-Fi by AirPlay or VBAN, in addition to Bluetooth. These inputs are switched on under Settings > System > Wireless.
- **Control over Bluetooth:** A board with a radio may be controlled over Bluetooth Low Energy. It is switched on under Settings > Connectivity > Bluetooth. This connection has been tested only against a simulated board and should be regarded as experimental.
- **Erase Device:** The presets, the device settings or the wireless settings of a board may be erased separately.
- **Clearer wording:** Labels, help texts and messages throughout the application have been shortened and rewritten in plain language, so that each one states what it sets.
- **Bluetooth audio input:** Its settings have moved to Settings > System > Wireless, together with those of AirPlay and VBAN. The switches take effect immediately and no longer have to be applied.
- **New controls start on free pins:** A control that is added under Control Surfaces is given pins that are not in use, and its step size is shown.

## What's new in v1.1.7

- **Control over Wi-Fi:** A DSPi on a Pico W or Pico 2 W may be controlled over Wi-Fi. With the board connected by USB, it is joined to a network and control over Wi-Fi is allowed under Settings > Connectivity > Wi-Fi. From then on, it appears in the device list over Wi-Fi.
- **One controller at a time:** Only one computer controls a board over Wi-Fi at any moment. When another computer holds it, the application names that computer and offers to take control.
- **Bluetooth audio input:** A board with a radio may receive audio from a phone, tablet or computer as a Bluetooth speaker. It is switched on under Settings > System > Wireless.
- **PWM outputs:** An output may play its stereo pair as PWM on two adjacent pins, with no S/PDIF or I2S hardware. PWM requires a delay between input and output of 3 ms or more, which is set under Settings > General > Device.
- **AC-3 and DTS decoding:** On an RP2350 board, the S/PDIF input decodes AC-3 and DTS to six channels on inputs 1 to 6. An RP2040 board detects these streams and mutes them, so that they are never played as noise.
- **Stereo Spatializer:** Width widens or narrows the stereo image, and Crosstalk Cancellation allows a pair of speakers to place sound beyond their own positions (Ctrl+Shift+R).
- **Stereo Upmixer profiles:** The Stereo Upmixer has two profiles, each with its own source pair and input channel counts, and it no longer takes over rows of the matrix mixer.
- **Input switches:** Each input has its own switch, and S/PDIF can run up to four inputs. The source menu offers only the inputs that are switched on.
- **Pins chosen by the board:** Pin menus are supplied by the board itself, so they offer only the pins it accepts. A pin held by another function is unavailable and names that function.
- **Refused changes are explained:** When the board refuses a change, the application states the reason and the controls return to the board's actual settings.
- **Device backup and restore:** Everything that a board stores may be saved to a single file from Export > Device Backup and restored from Import > Device Backup. The Wi-Fi password and Bluetooth pairings cannot be read from the board and are not part of a backup.
- **Beta releases:** Software Update may offer beta releases. The option is under Settings > Software Update.
- **PDM subwoofer output removed:** A board has eight outputs on RP2350 and four on RP2040. Existing presets load without the PDM output.

## Fixes

The following problems were present in version 1.1.7-beta3.

- **Device backup and restore:** Restoring a backup could leave an ADAT input pin assigned that the backup did not contain.
- **Repeated reconnections:** After many reconnections, the application became slow and could no longer be closed.

The following problems were present in version 1.1.6.

- **AutoEQ level:** The level adjustment of an AutoEQ profile was always applied to the first two inputs. It is now applied to the inputs and outputs that are chosen for the profile.
- **DSPi Link pairings are retained:** A pairing was discarded, and the hub's code requested again, whenever a hub briefly turned a connection away or sent a reply that could not be read.
- **A pairing is offered only to the hub that issued it:** When another hub answered at the address of a saved hub, the saved hub's pairing was sent to it.
- **Requiring pairing takes effect for every client:** A client that connected at the moment the hub began to require pairing could remain connected without pairing.
- **Firmware updates with two boards connected:** The result of an update could be judged from the version of the other board.
- **Firmware updates while another console holds the board:** Update Firmware waited indefinitely, without explanation, when another console held the board's lock.
- **File dialogs as administrator:** Import and export dialogs did not open when the application ran as administrator.
- **Pin Overview:** Pins used by controls were not named.
- **Exiting:** The application could end with an error while closing.
- **Statistics:** With the ADAT input selected, the Statistics window reported the active source as USB.

## Known issues

- Control over Bluetooth Low Energy has not been tested with a physical board.
- A board controlled over Wi-Fi or Bluetooth is not shared by this computer's DSPi Link hub.
- Firmware cannot be installed over DSPi Link, Wi-Fi or Bluetooth. A board is updated from a computer to which it is connected by USB.
- The routing section of an output channel's page lists only the first two input channels.

> Requires DSPi firmware v1.1.7, which is included with this release and may be installed from Update Firmware in the menu. A board running earlier firmware is recognised so that it may be updated, but it is not otherwise controlled until the update is installed.
