# DSPiConsole-Windows: macOS 1.1.7 and Firmware 1.1.7 Parity Plan

Surveyed 2026-12-09.

| Repo | Ref | Baseline |
|---|---|---|
| Mac | `release/v1.1.7` at c7be80d (MARKETING_VERSION 1.1.7-beta3, bundled UF2s beta2) | v1.1.6 |
| Firmware | `release/v1.1.7` at de9684d (beta3+, radio image default) | v1.1.6 |
| dspi-link | `main` at 4aec5ab (spec 1.3); `origin/pin-availability-policy` a1acefc is 5 commits ahead | 86f10e3 (spec 1.2, vendored in `third_party/dspi-link`) |
| Windows | master at 638f210 (v1.1.6 + two in-place refreshes) | |

Diff size:

| Repo | Commits | Files | Lines |
|---|---|---|---|
| Mac | 67 | 199 | +39k / -6k |
| Firmware | 116 | 635 | +147k / -23k (much of it docs, tools and radio vendor code) |

## Status

**2026-12-09:** The user updated dspi-link to fb24a67 and said to proceed.
- dspi-link now follows firmware de9684d:
  - spec 1.3 with 9.1.2 Wi-Fi device link
  - policy rows for all 307 commands, every direction checked
  - registry and legacy map byte-identical to firmware `release/v1.1.7`, apart from line endings
- **D2 is resolved:** vendor dspi-link fb24a67.
- The other decisions take the recommendations below, since the user raised no objection, as in the 1.1.6 plan.
- 9.1.2 still lists "Decisions awaiting the owner", so the Wi-Fi hub link stays last (D3).
- P0 started on branch `release-1.1.7`.

**P0 items 2-3 done 2026-12-09, uncommitted:**
- `DSPiConsole.Usb/Protocol/`:
  - the registry JSONs and `README.md`
  - `VendorCommand.cs`: `VendorCommand`, address kinds, flags, reply length, info, registry lookup
  - the generated `VendorCommands.g.cs`, with 307 commands as `VC.PAGE.NAME`
- `Tools/VendorProtocol`: the generator; `--check` verifies.
- `VendorCommandsTests`: drift test plus sanity checks.
- `LinkPolicyTests.EveryFirmwareRequestCodeIsInTheTable` stands down on a paged firmware checkout. The sibling DSPi-Firmware checkout is now `release/v1.1.7`, which has no REQ_ defines. P5 replaces the test.
- 1034 tests pass.

Item 4 (version) moved to P3.

**P0 item 1, the WinUSB spike, passed 2026-12-09.** This was a read-only probe (scratchpad `winusb-spike`, LibUsbDotNet 3.0.102-alpha with the WinUSB backend, the same stack as the app) against the user's Pico 2. That board runs `v1.1.7-beta2-49-g9d0ef9f-dirty`, built 2026-12-08, and reports beta 3. That is 5 commits before de9684d; those commits are display/Bluetooth behaviour, the radio-default build and the CS source range, and the registry is unchanged.

| Check | Result |
|---|---|
| `wIndex` high byte | Delivered with interface-recipient requests (0xC1). `SYS.PROTOCOL_INFO` answers, and a page-0 GET is refused as UNKNOWN. No need for the device-recipient fallback. |
| Probe reply | "DSPi", major 1, minor 0, 14 pages, max SET 64, max GET 256 |
| STALL | Thrown as `UsbException` with `ErrorCode == Error.Pipe` (-9), not returned as a count. `UsbTransport.Fail()` today maps this to `LinkStatus.Error`; P1 makes it a Stall. |
| The pipe after a STALL | Recovers; the next GET succeeds |
| `SYS.LAST_RESULT` | Matches the refusal: id, direction 1 (GET), code and `wValue`. Page 0 gives code 0x10 UNKNOWN; a `wValue` of 5 on an unaddressed GET gives 0x13 ADDRESS. |
| iSerialNumber descriptor | `4BA1DDB9D1443D6A` with no vendor request, identical to `SYS.SERIAL` |
| Other reads | `SYS.PLATFORM`: platform 1, 8 outputs, 1.1.7 beta 3. `SYS.PAGE_LIST`: 14 pages incl. RADIO 0x0D and DIAG 0xF0 (this is a bench build). `SYS.PIN_CLAIMS` returned a short 116 B reply to a 256 B request, which is fine. |
| Radio presence | `RADIO.PRESENCE` byte 0 = 1 (no radio): a plain Pico 2 does carry the RADIO page. This confirms the presence gate in section 1. |

## 1. Where things stand

**1.1.7 is a breaking protocol release.** Firmware 1.1.7 replaces the whole 1.1.6 vendor opcode space with a paged protocol:
- Command IDs are `(page << 8) | cmd`, with `bRequest = cmd` and `wIndex = (page << 8) | 2`.
- The firmware keeps no compatibility shim, and the 1.1.6 opcodes are gone.

Consequences for Windows today:
- **Windows v1.1.6 cannot see a 1.1.7 board at all.** `UsbTransport.cs:243` reads the serial with the old 0x7E `GET_SERIAL` during enumeration. 1.1.7 STALLs that request, the serial comes back null, and the board is never listed.
- **Unprobed paged requests are dangerous on 1.1.6 boards.** 1.1.6 ignores `wIndex`, so a paged request runs whatever 1.1.6 opcode shares its number:
  - `ROUTE.MASTER_VOLUME_SAVED` GET runs FACTORY_RESET.
  - The `FX.UPMIX_*` GETs run PRESET_SAVE, LOAD and DELETE on slot 0.
  - `FX.PSYBASS_CHARACTER` SET runs SET_PREAMP at +50 dB.
  
  So the probe-then-gate rule is a safety requirement, not a nicety.
- **Windows has almost none of 1.1.7.** Searching the code for paged-protocol, spatializer, PWM, Bluetooth, Wi-Fi, AC-3/DTS, pin-availability and input-block terms finds nothing.

### Already in line (nothing to do, or keep Windows' version)
- **Remote boards never enter the bootloader** (Mac e5c9bbe). Windows N6 already guards this. Only the wording and card polish remain; see 3.3.
- **The hub refuses a foreign WebSocket Origin** (Mac 74c8045). Windows had it first (`LinkServer.IsAllowedOrigin`).
- **A new hub starts with open access** (Mac 33254c2). This was already Windows' default (N-decision from 1.1.6).
- **Hub stop closes sessions with 4003** (Mac 77fbd26, first half). Done in `LinkServer.Stop`.
- **Analyser per-channel fallback** (Mac 9064f8e). Windows' rule in `RtaEngine.cs:600-635` is better: it falls back after 3 failed ticks, where the Mac latches on one failure. Keep Windows' rule.
- **PIN prompt as a sheet, with prompts queued** (Mac ecceb2d). Done (`ShowPinDialogAsync`).
- **One info retry chain per typed address** (Mac a1b5892). Done (`_manualRetry`).
- **Route submenu** (Mac 65a54a4). Done in 638f210. Windows deliberately shows no submenu for a board on local USB.
- **Client duties from fd801f8.** Mostly done: inflight pacing, token keyed by hub id, `/info` probe, gap triggers a resync, 10 s ping, close-code policy. See L-items for the parts not yet verified.

### Follow the firmware, not the Mac
- **Radio presence.** Since b150a7f the radio image is the only shipping image, so every 1.1.7 board has the RADIO page, even a plain Pico. The Mac shows Wireless and Bluetooth whenever `RADIO.STATUS` answers. Windows must gate on `RADIO.PRESENCE` (0x0D14, byte 0 == 1 means no radio) or on the NO_RADIO error (17).
- **PWM and latency.** Options 1, 2 **and 3** (0.67, 1 and 2 ms) carry `NOT_PWM` in code (`output_latency.c`). commands.md section 9.2 is stale; `vendor_protocol_client_update.md` section 7 matches the code.
- **Hub writer attribution.** Mac bea9981 now records every SET as a writer. That brings back the stale-writer bug Windows fixed for RTA_CONTROL, and widens it to `MEAS.RTA_START/STOP/RESET` and every other SET that never notifies. Keep Windows' exclusion and widen it to those commands.
- **Version and bundled firmware.** On the Mac branch the app is at beta3 while the bundled UF2s are beta2, and its own installer refuses them. Don't copy that; ship matching images.
- **Updater.** Keep Windows' skip of unnumbered early-beta tags (the Mac lacks it).
- **Input blocks prose.** commands.md section 8.2 is stale on input blocks. Follow `input_switching_spec.md` and the code.
- **Source 7 (Bluetooth).** commands.md section 4.6 lists sources only up to 6; source 7 is in `audio_input.h`.

### Not user features
- **AirPlay** (RADIO 0x0D43-45). It is built only when a key is present at build time and stops at stage 5: no decode, no audio, no source ID. Ignore it, as the Mac does.
- **DIAG page 0xF0.** Bench builds only.
- **Firmware commits after the Mac's registry source.** 9e73f53 and 53863ca change display behaviour only. Their registry is unchanged from e06646c.

## 2. Decisions needed

| # | Question | Recommendation |
|---|---|---|
| D1 | How to handle 1.1.6 boards | Copy the Mac. Control 1.1.7 only. Recognise a 1.1.6 board (probe STALL **and** 0x7F answers) well enough to show its version in the mismatch banner and update it through the old 0xF0. Never "connect" it. |
| D2 | Which dspi-link ref to vendor | **Resolved 2026-12-09: fb24a67** (the user updated dspi-link; full 307-row coverage). Original analysis: `main` 4aec5ab lacks policy rows for 96 firmware commands (pins, input blocks, upmix v2, spatial, AC-3, PWM, RADIO). `pin-availability-policy` covers all but 50 (PWM, RADIO, some DIAG) and adds section 9.1.2 (Wi-Fi device link), with 10 owner decisions still open. The Mac shipped its own full 307-row table. Recommendation: wait for the user to update dspi-link (merge the branch and add PWM/RADIO rows) and vendor that. Failing that, take the branch plus the Mac's table for the missing rows. **The user noted dspi-link is behind; ask whether they will bring it up first.** |
| D3 | Ship Wi-Fi device support in 1.1.7? | It is the largest item, and its spec (9.1.2) is unsettled, with Mac/spec field-name mismatches (`offline_reason` values, `holder` object vs string). Recommendation: yes, as the last phase, following the firmware wire format and the Mac UX. Link-sharing a Wi-Fi board (`link: "wifi"`) only once the spec decisions land. Also: does the user have a Pico W or Pico 2 W? |
| D4 | Token revocation on an auth-mode change | Spec 7.12 says every mode change revokes every token, matching the Mac (f05d364). Windows deliberately keeps paired tokens (c154773). **Resolved 2026-12-09: follow the spec** (the user chose it). |
| D5 | Release shape | The Mac ships betas (1.1.7-beta1..3) and its updater now offers betas by default. Recommendation: Windows betas at phase boundaries once P5 lands (the first build that can talk to a 1.1.7 board), then a final. The 1.1.6 decision was one final release; confirm the change. |
| D6 | Retry on TIMEOUT | Windows deliberately doesn't retry a timeout. Spec 1.3 section 8.1 now says: retry a read once after about 150 ms, and confirm a write by reading it back. Recommendation: follow the spec. |
| D7 | Pin conflict UX | Windows' `PinConflictPrompt` ("choose a new pin here") has no Mac equivalent. The Mac lists held pins disabled with the owner named, and refuses with "GPIO n is held by X". Recommendation: adopt the Mac's board-driven model and retire the prompt, since the local rules it depends on are going. |
| D8 | The Mac's dialogue normalisation caption ("Apply levels dialogue across programmes...") reads oddly | Reword it on Windows; the user to approve the wording. |
| D9 | Baseline drift | Both branches are still moving (beta3+). Recommendation: pin this plan to de9684d / c7be80d, and re-diff at each phase start and at the firmware 1.1.7 final tag. |

## 3. Phases

Each phase is one or more commits, and the build stays green throughout. Phases P1-P5 are one unit: nothing is releasable until P5 lands, because a half-ported app can't talk to either firmware generation.

**Hardware rule (memory: ask before needing a DSPi):** every ⏸ below means stop and ask the user first. Keep probes read-only on the user's board unless they agree otherwise. A 1.1.7 board means reflashing the user's Pico 2 from 1.1.6, which is the user's call.

### P0: Groundwork (S, about 1-2 days)
1. **⏸ WinUSB paged-request spike.** Run `tools/windex_page_test.py` (firmware repo) or an equivalent C# probe on this PC against a 1.1.7 board. It must prove three things:
   - LibUsbDotNet with the WinUSB backend passes the `wIndex` high byte.
   - A STALL is distinguishable (LibUsbDotNet `Error.Pipe`).
   - The iSerialNumber string descriptor is readable.
   
   The firmware plan still lists this Windows check as owed. Fallback if interface-recipient requests lose the high byte: device-recipient (0xC0/0x40).
2. **Vendor the registry.** Copy `Protocol/dspi_commands.json` and `legacy_map.json` from the firmware tag into the repo (`DSPiConsole.Usb/Protocol/`).
3. **Generator.** A small dotnet tool under `Tools/`, or a source generator, emits `VendorCommands.g.cs`:
   - `VendorCommand` struct (ushort ID, page, number), flags, GET length, SET min/max, address kind, build condition.
   - Add a drift unit test that fails when the generated file and the JSON disagree.
   - Note the refresh step in the release checklist.
4. **Version:** moved to P3. The csproj `Version` is also the firmware version the app expects (`Services/AppInfo.cs`). Bumping it before the protocol and the 1.1.7 UF2s land would make the dev build, which the user runs daily against a 1.1.6 board, report a mismatch and offer its own stale images (the Mac hit this in 45ff09f). It moves to 1.1.7-beta1 together with the UF2s.

### P1: Paged transport core (M, about 2-3 days)
Mac 8be2b74 and 008716a. Files: `Transport/UsbTransport.cs`, `IDspTransport.cs`, `DspDevice.cs`.
- **STALL as its own result.** Today `UsbTransport.Fail()` maps every non-timeout error to `Error`. Add a distinct Stall/`VcResult`; the Mac learned that its STALL constant was wrong (0xE000404F).
- **Probe-on-open gate,** per connection, in the lowest USB layer:
  - States: unprobed, legacy, paged, unsupported.
  - Unprobed: only `SYS.PROTOCOL_INFO` (0x0110) and 0x7F pass.
  - Legacy: only 0x7F and the old 0xF0 pass.
  - Paged: everything.
  - Refused requests return NoDevice without touching the bus. A wrong major means "needs a newer Console".
  - Classification: STALL plus a valid 0x7F reply means legacy. STALL plus a failed 0x7F, or a timeout, means retry.
- **Serial from the iSerialNumber descriptor** in enumeration and `ProbeIfIdle`. That works on both generations; replace the 0x7E reads at `UsbTransport.cs:99/243/331/394` and `DspDevice.cs:1670`.
- **API:** `Get(VendorCommand, wValue, len)`, `Set(VendorCommand, wValue, payload)`, and an outcome-returning `Set`.
  - After a STALL, the outcome form reads `SYS.LAST_RESULT` (0x0114) in the same locked block, and trusts it only when ID, direction and `wValue` match.
  - Keep a fire-and-forget form for drags.
- **Timing and retries:**
  - 1.5 s transfer timeout.
  - Retry on `VC_ERR_BUSY` (0x17).
  - Flash-busy timeouts: back off about 150 ms, up to 4 tries.
  - DEFERRED-flag writes are confirmed by a readback.
- **`SYS.PAGE_LIST` / `PAGE_COMMANDS` at connect.** An unimplemented command is answered locally with `VC_ERR_UNKNOWN`, with no transfer (Mac 8cf940c).
- **Tests:** fake transport cases for the gate states, LAST_RESULT matching and the legacy classifier.

### P2: Every call site, and the V38 model (L, about 1.5-2 weeks)
Mac a9e9882 and e0e2259. Firmware client guide section 6 and `legacy_map.json`.

**Call sites**
- Move all 213 `ControlTransferIn/Out` sites in `DspDevice.cs` to the paged API, and delete the `VendorCommands` byte table (`DspDevice.cs:12-378`).
- The 35 write-as-reads become SETs. Pin setters map result codes back to `PinConfigResult` through `legacy_map.json` `status_families.pin`, so the existing Settings messages survive.

**Reshaped commands**
- **Status:** GET_STATUS 0x50 splits into `MEAS.LEVELS`, `SYS.SYSTEM_STATUS`, `USB_AUDIO_STATUS`, `SPDIF_TX_STATS`, `PIPELINE_STATS` and `INPUT.STATUS`. Core mV becomes u16 and temperature i16. Update `StatsWindow.cs` and the 60 ms tick.
- **`FILTER.BAND`:** a 16-byte record both ways, `wValue = ch<<8 | band`. There is no single-field write, so writes come from a host-side copy of every band.
- **Routing:** `ROUTE.MATRIX_ROUTE` (8 B). Preamp is per channel via `ROUTE.PREAMP`.
- **Clips:** `MEAS.CLIP_FLAGS` + `CLIP_CLEAR`.
- **Input rate:** `SYS.SYSTEM_STATUS` bytes 4-7 + `INPUT.I2S_RX_RATE`.
- **Presets:** `STORE.STARTUP`, plus `STORE.DIRECTORY` byte 4 for the last slot. SAVE_PARAMS becomes `STORE.PRESET_ACTIVE` + `PRESET_SAVE`.
- **CS display:** `CS.DISPLAY_CAPS` + `CS.DISPLAY_CONFIG` (12 B).
- **Per-parameter splits:** limiter, tube, upmix param, RTA caps/control (START/STOP/RESET S0), siggen, CS caps, CS aux, latency, IR learn, macro fire.
- **Retired:** USB error stats 0xB2/B3 (drop from Stats) and SET_SPDIF_INPUT_ENABLE 0xE9 (replaced in P6).
- **Bad-index GETs now STALL** instead of returning zeros. Audit callers that relied on zeros.

**Analyser and bulk**
- **RTA:** update `Core/Rta/RtaWire.cs` and `RtaEngine.cs`. `MEAS.RTA_BINS` is capped at 256 B per request; read offsets 0/256/512 and check the frame counter.
- **Bulk:**
  - `STORE.ALL_PARAMS` (0x0240) and `ALL_PARAMS_CHUNK` (0x0241, at most 4096 B per chunk, USB only; any other request ends the session).
  - Covers `Transport/BulkRead.cs`, `UsbHubDevice.cs`, `NetworkTransport.cs`, `HubLocalTransport.cs`. Exact length, or LENGTH.

**Wire V38 / 5920 B, both platforms**
- Rewrite `BulkParamsParser.cs` for V34 (input blocks bytes +11/+14), V35 upmix2 (116 B at 5764), V36 spatial (32 B at 5880), V37 ac3 (8 B at 5912) and V38 (PDM removed: every channel-, output- and pin-sized array loses an entry, and the pin section grows to 16 B with `pins_r[4]` and `pwm_levels[4]`).
- **The PARAM_CHANGED offset dispatch in the view model moves with it.** Parse the new sections now, even where their UI comes later.

**16-channel model (PDM removal)**
- **Model:** RP2040 has 4 outputs, RP2350 has 8; `WIRE_MAX_CHANNELS` is 16. `SYS.PLATFORM` byte 3 is 4 or 8. Remove `PlatformInfo.PdmOutputIndex`.
- **Removed from the UI:** PDM in `Channel.cs`, `BufferStats`/`BufferFillHistory`/`BufferFillTrace`, `SystemStatus`, the dashboard mono strip, the matrix column, the channel palette's purple, `OutputLimiterSettings`, `PsychoacousticBassWindow`, `FilterFileService` "PDM" mapping (import maps it to nothing, with a report line), `PresetDocument`, and the output assignment page.
- **Stats:** `SYS.PDM_STATS` is retired; the BUFFER_STATS PDM bytes are reserved.
- **Scale:** this is the same scale as the earlier 11 to 17 channel change. See memory "USB input channels" for the fixed-array gotcha.

**Notifications**
- `NotifyDecoder.cs` adds 0x0E `SPDIF_FORMAT` and 0x11 `PIN_MAP_CHANGED`, and tolerates 0x12 `RADIO`, 0x13 `BT_STATE` and 0x14 `BT_NOW_PLAYING` (they get decoded in P8/P9).
- New PARAM_SRC tags 10 (UDP) and 11 (BLE).
- Unknown events must be ignored, not thrown.

**Feature gates and small fixes**
- **Gates:** the 15+ `FormatVersion` and probe-by-STALL gates in `MainViewModel.cs` move to `PAGE_COMMANDS`, and the legacy per-command fetch fallback is deleted.
- **ADAT output GPIO 0** (Mac dcd911d): only 0xFF means default. Update `DspDevice.SetAdatPin`, `HardwareAdatPage.xaml.cs:301/344` and `PresetFileService.cs:1028`.
- **S/PDIF status:** measured rate and VCXO trim move from old status indices 32/33 to `INPUT.STATUS` bytes 4 and 8.
- **Keep paged GETs off the UI thread** (P1 audit). `DspDevice.Get` retries a timed-out read 3 times at 150 ms. Through the hub router each try can take its 2 s timeout, about 8.5 s in all. Call sites that run on the UI thread today must move to a background task, or pass fewer retries.

**Checks**
- Update `Firmware116Tests` and the other decoder tests to the new layouts. Add golden V38 blob tests from the firmware's golden capture (phase 0 of its overhaul).
- ⏸ USB regression pass on a 1.1.7 board. **Done 2026-12-09, read-only** (every OUT transfer blocked): the V38 image parsed and matched 45 per-command reads, 127 DspDevice reads ran with no failures, and a 215-command GET sweep gave 0 wrong lengths. The image is now the golden fixture `bulk_v38_rp2350.bin`. Writes are still unproven on the board.

### P3: Firmware update for both generations (S-M, about 1-2 days)
Mac 13b3f5b, f82d702, e5c9bbe.

**Status 2026-12-09:** code done, uncommitted. A legacy or unsupported board is noted by `DspDevice` (`IsLegacyBoard`, `LegacyFirmwareVersion`, `IsUnsupportedBoard`) but never connected or attached to the hub. `EnterBootloaderMode` sends the old 0xF0 to a legacy board (`IDspTransport.EnterLegacyBootloader`). The verifier counts a legacy board as present. The update window has the remote card and a disabled start button. The app is 1.1.7-beta3 and bundles beta 3 images built from firmware de9684d (unreleased; the user chose beta 3 on 2026-12-09). Rebuild them if the firmware moves before its beta 3 tag. Still open: the What's New note (at release time) and the ⏸ flash round trip.

**Legacy board (1.1.6)**
- It is never attached. The mismatch banner shows "This device runs firmware 1.1.6; DSPi Console expects 1.1.7-..." with **Update...** and **Hide**.
- For a newer board: "...newer than DSPi Console X. Some of its features may not be shown." with **Details...**.
- `canEnterBootloader` = not remote AND (connected OR local legacy board). The update window's start button, status card, BOOTSEL hint and "enter bootloader only" link all key off it. Export Configuration still needs a connected board.

**Bootloader and verify**
- Bootloader entry: `SYS.ENTER_BOOTLOADER` (0x0130) S0 for a paged board, old 0xF0 (`C1 F0 00 00 02 00 01 00`) for a legacy one.
- 1.1.6 may STALL 0xF0 and still reboot about 10 s later, so treat both as "sent".
- The post-flash verifier reads the probed legacy version, so a downgrade to 1.1.6 verifies.

**Remote boards (polish on N6)**
- An "Update over USB" card names the hub: "This board is connected to "<hub>" and can only be updated over USB. Update it with DSPi Console on the computer it is plugged into, or plug it into this PC."
- Disable the start button and hide the bootloader link (`FirmwareUpdateWindow.cs:279`, which today silently does nothing).
- Add a matching Getting Started card: "Your DSPi is running firmware X; this Console pairs with Y."

**Bundled images and checks**
- Bundle the firmware 1.1.7 UF2 pair, and set the csproj `Version` to 1.1.7-beta1 in the same change (moved from P0; D9).
- ⏸ Flash 1.1.6 to 1.1.7 to 1.1.6 to 1.1.7 on the user's board, only with the user's go-ahead. **Done 2026-12-09** on the user's Pico 2 (1.1.7 beta 3 to 1.1.6 to beta 3 to 1.1.6 to beta 3), driven through DspDevice, SystemBootloaderLocator, FirmwareImage.Bundled and FirmwareInstaller: all four legs Verified. Paged entry and the old 0xF0 entry each worked twice, a 1.1.6 board was noted as legacy ("This DSPi needs a firmware update") and never connected, and a beta 3 board reconnected paged.
  - **Downgrade wipes the preset directory (firmware behaviour).** 1.1.6 cannot read 1.1.7's directory (version 28), so `preset_boot_load` takes its first-boot path and writes a fresh empty directory (`dir_ensure(); dir_flush();`). Back on 1.1.7 the board had no occupied slots and factory live state (it had been on S/PDIF with 8 I2S outputs). The flash layout is unchanged, so only the directory sector was rewritten and the slot sectors are intact but unreferenced. Raise with the firmware: a downgrade should leave an unknown newer directory alone. Never run this round trip on a board without warning that its settings will be lost.
- What's New note: update the Console before the firmware. A 1.1.6 Console can't see a 1.1.7 board, and would downgrade it through BOOTSEL.

### P4: Refusals, band writer, locks and retries (M, about 2-3 days)
Mac 7bbbf01, 8cf940c, 6c24be2, 82adb81, 709cecc.

**Refused writes.** Every write asks for the device's verdict. A refusal shows in the status row, in a sibling slot to the lock notice in `MainWindow.Link.cs`: orange triangle, one line, 5 s. The text is "Device refused a change: <reason>"; the tooltip is "<COMMAND> (wValue n): <reason>". The view model then re-reads, so the control springs back. Reason wording, copied exactly:

| Refusal | Wording |
|---|---|
| value | value out of range |
| state | not allowed in the current state |
| unsupported | not supported on this board |
| address | no such channel, output or slot |
| unknown | not supported by this firmware |
| length / direction | malformed request |
| blocked | available over USB only |
| pin invalid | that pin cannot be used for this |
| pin in use | that pin is already in use |
| busy | the device stayed busy |
| timeout | no answer in time; it may not have been applied |

- Not reported: ok, noDevice, locked. BUSY is logged only.
- The same slot carries other outcomes (8 s): "Revert could not restore everything", "Pins changed on load: ...".

**Band writer.** `BandWriter` keeps the latest record per (channel, band) and retries BUSY every 1-2 ms for about 50 ms, then again at 200 ms. A bypass merges into a pending record.

**Retries** (Link and USB): BUSY, BULK_LOCKED, CRC, VC_BUSY 0x17 and RATE_LIMITED, up to 3 times. Never overtake a newer write to the same command and address. Retry a timed-out read once after 150 ms (D6).

**Lock wording**
- A preset save to the **active slot** uses "Saving to flash"; other slots use "Saving preset". Today `SavePreset` at `MainViewModel.cs:3749` always uses SavingPreset.
- Lock alerts show the refusal's own wording, from a `LinkLockNotice` message reset at each attempt (`MainWindow.xaml.cs:5485, 6653`, `PendingChangeTracker.cs:123`).

**UART/I2C.** A refused config maps to the existing PIN_CONFIG_* text. `XPORT.STATUS` is read only after an accepted config.

**Status 2026-12-09:** code done, uncommitted; 1120 tests pass and the app builds. Not yet seen in the running app.
- **Refusals:** `DeviceRefusal` (`DSPiConsole.Usb/Transport/DeviceRefusal.cs`) words them with the Mac's current table (it extends the one above to Link codes, and an unknown code shows as hex). `DspDevice.ControlTransferOut`, the helper whose callers drop the status, posts each refusal. That matches the Mac's `send`; callers that word their own failure (`Set`, the status-family actions) do not post. The status row has an orange line beside the lock notice, and the lock notice takes precedence. `MainViewModel.ScheduleRefusalResync` re-reads everything once per burst and keeps the preset baseline. `DeviceRefusal.Show` is ready for the Mac's other outcomes; Windows has neither pin ownership nor revert yet.
- **Band writer:** Windows band writes are already synchronous, coalesced (live and deferred sends) and serialised under `_filterWriteGate`, so there is no queue. `DspDevice.Set` resends FILTER.BAND and BAND_BYPASS every 1.5 ms (spun, not slept) for 50 ms, then once more after a 200 ms backoff.
- **Retries:** `Set` and `Get` resend on the `IsRetryable` codes after 30, 60 and 120 ms. A resend gives way (`Ok`) once a newer write to the same command and wValue has gone out. A timed-out read is retried once after 150 ms (D6; it was three times).
- **Locks:** `LinkLockNotice.LastRefusal` is reset at each attempt and carries the refusal's own words. A viewer's denied lock reads "This console has view-only access..." and drops "try again". A save to the active slot takes "Saving to flash" (`MainViewModel.PresetSaveLockFlow`).
- **Watch for:** a write the board lacks now shows "not supported by this firmware" where it used to fail silently. Also watch for reads right after a flash save, which now get one timeout retry instead of three.

### P5: DSPi Link spec 1.3 (L, about 1-1.5 weeks)
Mac bea9981 and the 2026-11-28 batch. Wait for D2 and D4. Releasable only after this phase.

**L-a: Re-vendor dspi-link** (spec, policy, `policy/firmware/`, fixtures, `js/`).
- `LinkPolicy.cs` is keyed by command ID and direction (GET is read; unlisted is config).
- `LinkMessages.DeniedCommands` becomes `denied_ids` `[id, dir]`.
- Hello minor 3.
- Rebuild the web app with `Tools/BuildLinkWeb/build.ps1`; Windows' copy today sends page-0 requests.

**L-b: Hub**
- **Device object:** gains `protocol {major, minor}` from the probe. A legacy device is listed with its version and no `protocol`; every CMD answers 0x86, every `poll.subscribe` gets `err unsupported`, and `fw.install` still works.
- **Fix `HubLocalTransport.cs:112`:** it attaches a board whose identity reads fail as fw "0.0.0". Gate it on the probe instead.
- **Status codes:** 0x08-0x7F pass through as firmware codes (`LinkStatus.IsDefined` today allows only 0x00-0x07 and 0x80-0x87). After a STALL the hub reads `SYS.LAST_RESULT` and forwards its code (else 0x02). Gate-refused requests: 0x10 for paged, 0x86 for legacy, NO_DEVICE while unprobed (008716a).
- **CMD rules (8.2):** page-0 requests are refused, and GET `wLength` must be non-zero.
- **Bulk:** 0x0240/0x0241. Snapshot via `STORE.ALL_PARAMS` + `MEAS.LEVELS`. Bulk timeout from the BULK flag.
- **Analyser and polls:**
  - 7.15 analyser matching by full command ID (`MEAS.RTA_BANDS/BINS/BANDS_ALL`, `RTA_START`; `RTA_STOP` is the per-session swallow).
  - Poll keys in `PollScheduler.cs` and `SnapshotCache`/`DeviceRegistry`/`LinkFrames` move from `BRequest` to the full ID.
- **Writer attribution:** keep Windows' exclusion (section 1) and widen it to every SET known not to notify.
- **`device.rename`** uses `SYS.DEVICE_NAME` 0x0124.

**L-c: Hub conformance gaps** (0021368, 77fbd26, 2f8b269, 55cbf7f)
- Poll `len` 0 is bad_request (`LinkSessionHandler` line 402).
- A cold snapshot is read on demand, not answered no_device (line 343).
- TOO_LARGE replies are queued in order, not inline (line 305; audit against f9b65d1).
- `poll.error` maps the status to its 7.1 code, with the hex status.
- `hub.stats` counters, plus `auth.list` online.
- `/info` and the n/d TXT counts list only shared, drivable devices (`LinkSharing.InfoJson`).
- Snapshot epochs and relay exclusions.
- Token revocation on a mode change (D4).

**L-d: Client**
- Paged commands go only to boards with `protocol.major == 1`. A board without it is not connected, and the UI says why (4c251dc).
- 8.1 retries (P4).

**L-e: Client polish**
- Cancelling a hub PIN returns to the previous device and drops the token (4aa01f5).
- Verify lenient enum decoding (6da1106), local TOO_LARGE, the courtesy-pair fallback, the stand-in-id rule for typed addresses, and the 4001 split ("PIN typed" vs "nobody to type") (d154db9, 171cb04).
- Browse restarts (30a006a, 5ec256c) only if Windows' DnsServiceBrowse shows the same staleness; test first.

**L-f: Tests.** Port the 1.3 fixtures, plus refusal-reporting tests (4813c58).

**Status (2026-12-09): L-a to L-d and L-f committed in 190f10c. L-e done, uncommitted, except the browse-restart check. Gates open.**
- **L-a:** dspi-link fb24a67 vendored. `LinkPolicy` is keyed by command ID, `denied_ids` sent (`denied` empty), hello minor 3, web page rebuilt from fb24a67 (`build.ps1` default updated).
- **L-b, router:** every request is checked by the ID-keyed policy; the `ServesPagedToRemotes` bypass and all 1.1.6 opcode paths (RTA_CONTROL, SET_EQ_PARAM key, write-as-read classing) are gone. Analyser matching and poll keys use the full ID. Attribution skips the SETs the firmware documents as silent: RTA start/stop/reset, OUTPUT.LATENCY, FX.SUBHARM_SOLO, CS.BINDING, CS.SLOT_NAME. `device.rename` writes SYS.DEVICE_NAME 0x0124 (it was still sending 0x56 on page 0).
- **L-b, device:** the device object carries `protocol` from the USB probe. The identity-read fallback no longer advertises "0.0.0": it omits `fw` and keeps the probe's protocol. Status pass-through, LAST_RESULT and the gate codes were already in place from P1 (`VendorGate`). **Deviation:** a legacy board is still not listed by this hub (spec says "may"), so `fw.install` over Link cannot reach one here; the local updater handles it.
- **L-c:** replies leave in arrival order (a reply slot per request, as on the Mac), a cold snapshot is read on demand as the asking session, poll `len` 0 is bad_request, a poll for a board without protocol 1 is `unsupported`, `poll.error` maps the status to a 7.1 code with the hex status in msg, `hub.stats` has per-device cmds/errors/avg_rtt_ms, `/info` and the TXT counts list only online protocol-1 devices. D4: any auth-mode switch forgets every client (live sessions close 4002); under open access a stale `auth.token` gets the courtesy admin ok instead of an error. Snapshot epochs were already covered by the cache's read tokens.
- **L-d:** `NetworkTransport.Protocol` comes from the device object (major 1 paged, none legacy, other unsupported), so a legacy remote board shows "needs a firmware update". The client refuses page-0 requests and zero-length GETs locally. **Fix found on the way:** Connected/Disconnected were raised on the Link receive loop, and the device's command-set read on connect then waited on that loop; they now run on an ordered chain off it.
- **L-e (uncommitted):** cancelling a hub PIN returns to the device in use before (or local USB) and drops that hub's token; the picker reads "Select Device" when only remote boards are listed and none is chosen. Audit against 6da1106, d154db9, 171cb04 fixed these gaps:
  - Lenient decoding: an unknown auth mode in a hub's message reads as pin, an unknown role as viewer (requests *to* the hub stay strict); an unknown device state is not "offline", so the device is used; one unreadable device-list entry or non-string cap is skipped, not the whole message.
  - A stored token is offered only to a hello naming the hub id that issued it.
  - 4001: a PIN already typed redials at once; a prompt still up redials when answered; a session that needed a PIN with nobody to type it stops; a token session backs off. (The stand-in-id rule doesn't apply: Windows never lists a hub without its id.)
  - A hub the composite picked on its own never raises a PIN prompt: it gives up, the previous device stays, and it isn't auto-picked again this run.
  - A queued SET with a payload gives way to a newer one to the same command and address (answered with the newer one's status); payload-less SETs are never merged. A RESYNC for the bound device restarts its firmware seq check. A GET length or SET payload over `limits.max_payload` is answered TOO_LARGE locally.
  - Already in place: unknown hub kind and `pin_source`, timeout from send, seq reset on ready, courtesy-pair fallback.
  - Open: browse restarts (30a006a, 5ec256c), only if Windows' DnsServiceBrowse goes stale; needs a live network watch.
- **Tests:** 1136 pass (1128 at 190f10c). Router, poll, RTA-sharing, policy and transport tests were ported from 1.1.6 opcodes to command IDs; new tests cover reply order, cold snapshot, poll gates, `hub.stats`, silent SETs, the client gate and a legacy remote board.

**Gates**
- ⏸ Gate 1': Mac 1.1.7 hub with Windows client, and the reverse.
- ⏸ Gate B': the ESP32 bridge on its 1.3 firmware (it now refuses legacy boards; the user's bridge needs reflashing).
- The 1.1.6 Gates 2-4 were never run; fold them in here.

**Upstream items still open** (raise with dspi-link): 9.1.1's Windows inaccuracies; same-value writes not notifying; the non-notifying-SET attribution (now worse in the Mac); route choice for one serial on several hubs; the 8.1 CRC_ERROR retry inconsistency.

### P6: Pin availability and input blocks (L, about 1.5 weeks)
Mac da30dca and e5c0a62. Firmware 103ba37, 66e8dce and a91933b; spec `pin_availability_query_spec.md`.

**Status 2026-12-09:** code done, uncommitted; 1187 tests pass and the app builds. Not yet seen in the running app, and the board check below is still open.
- **Model and store:**
  - `Core/Models/PinAvailability.cs` holds the decoders, owner names and picker rows.
  - `Usb/PinMap.cs` is the store; the view-model side is `MainViewModel.Pins.cs`.
  - `Settings/PinPicker.cs` binds a ComboBox to the rows. It rebuilds only when they change, and waits for the drop-down to close first.
- **Pickers:** every Hardware page, the Control Surfaces bindings and the display bus, and `DacHwMuteControl` now come from the board's answer. Gone: `PinConflictPrompt.cs`, `ValidPins`, `IsAudioCapable`, `McKCapablePins`, `BuildOwnerMap`, `CsLimits.AdcPins`, and the UART `% 4` and I2C `% 2` rules.
  - `HardwarePins.cs` stays, as the claim map for the Overview and the conflict links.
  - The CS display now has separate SDA and SCL pickers (Mac layout). A pick on the other bus moves its partner there.
- **PinIOApply:** a faithful port in `Core/Models/PinIOApply.cs`, with its 25 tests. The device adapter is `MainViewModel.PinIO.cs`.
  - Used by the preset import, Settings Revert and Reset Pins.
  - Revert's target is the IO config before the first unsaved edit: `RecordIoUndo` now carries an un-patch per field.
  - PWM right pins and levels stay null until P7d.
- **Input blocks:**
  - `SpdifRxConfig` record and the block setters on `DspDevice`.
  - The view model has the S/PDIF switch and count and the I2S switch, plus `InputSourceSelectable`/`AllInputSources`.
  - The S/PDIF and I2S pages have their switches, and the count is changed in one SET.
  - The main window's source picker filters by block.
  - Preset fields `spdifInputEnabled`/`spdifInputCount`/`i2sInputEnabled`, with the firmware's migration.
- **Messages:** "Pins changed on load" is shown after connect and after any non-RESYNC bulk invalidation. Enabling DAC mute with a 0 ms hold sends 5 ms (in the page and in `ApplyDacHwMuteAsync`).

**Decoders and pin store**
- Decoders for the `*_PIN_AVAIL` GETs:

| Command | ID | Size |
|---|---|---|
| `OUTPUT.PIN_AVAIL` | 0x0412 | 24 |
| `OUTPUT.PWM_PIN_AVAIL` | 0x0414 | 40 |
| `OUTPUT.ADAT_TX_PIN_AVAIL` | 0x0433 | 24 |
| `OUTPUT.DAC_MUTE_PIN_AVAIL` | 0x0442 | 24 |
| `INPUT.SPDIF_RX_PIN_AVAIL` | 0x0325 | 24 |
| `INPUT.I2S_RX_PIN_AVAIL` | 0x0333 | 24 |
| `INPUT.ADAT_RX_PIN_AVAIL` | 0x0344 | 24 |
| `CLOCK.I2S_BCK_PIN_AVAIL` | 0x0C14 | 24 |
| `CLOCK.MCK_PIN_AVAIL` | 0x0C23 | 24 |
| `XPORT.UART_PIN_AVAIL` | 0x0B13 | 72 |
| `XPORT.I2C_PIN_AVAIL` | 0x0B14 | 72 |
| `CS.BINDING_PIN_AVAIL` | 0x0A22 | 80 (CS_SLOT_TYPE address) |
| `SYS.PIN_STATE` | 0x0150 | 24 |
| `SYS.PIN_CLAIMS` | 0x0151 | variable |

- A `PinMap` store per connection: state and claims at connect. The per-function sweep runs only while a pin view is visible. Refresh on 0x11, bulk invalidation and Link resync.
- **Delete the local rule engine:** `Settings/HardwarePins.cs`, `PinNavigation.cs` rules, `PinConflictPrompt.cs` (D7), `DacHwMuteControl.ValidPins`, `CsLimits.AdcPins`, and the I2C `% 2` rules.

**Owner-labelled pickers** on about 20 sites (every `Hardware*Page`, CS bindings, UART/I2C):
- For a function that is on, held pins are listed disabled with the owner ("Output 2", "I2S BCK", "Output 3 PWM R", "S/PDIF 2 RX", "Control Surface 1", "GPIO n+1: owner").
- For a function that is off, held pins stay selectable with "held by <owner>".
- A current pin outside the mask is listed as "not valid here".
- When the board can't answer, the pickers are read-only and the tooltip says why: "Update the firmware to change pins" / "Pin changes need an admin session on this DSPi Link hub" / "The device did not report its pins; reconnect to try again".

**Pin Overview** lists stored claims as well as active ones, active first.

**Refusals and ordered applies**
- A refused start names the holder: "Can't <what>: GPIO n is held by X". This covers I2S output type or source, clock mode, MCK, ADAT, S/PDIF, DAC mute and control interfaces.
- `PinIOApply` orders multi-pin applies: release, store, move, start. It waits for queued type, source and clock switches, and breaks swap cycles through a free pin. Used by preset import (`PresetFileService`/`PresetSnapshot`), Settings Revert, Reset Pins and pin moves.
- After a restore, read `SYS.PIN_STATE` byte 6 and show "Pins changed on load: ..." with the detail text.
- Enabling DAC mute changes an invalid hold of 0 to 5 ms.

**Input blocks (V34)**
- Commands: `INPUT.SPDIF_RX_COUNT` (1-4), `SPDIF_RX_ENABLE` (unaddressed), `I2S_RX_ENABLE`; `SPDIF_RX_CONFIG` grows to 7 B; 0x0323 is retired.
- Settings > Inputs:
  - **Enable S/PDIF Input** with the count changed in one SET, plus the caption.
  - **Enable I2S Input** with its caption.
  - The source picker offers only inputs that are switched on.
- Messages:
  - "S/PDIF inputs set to N"
  - "Can't enable X: ..."
  - "Switch the input source away from <source> first"
  - "GPIO n is set on both S/PDIF a and b"
  - "<The I2S input> stayed on because it is the input source"
- Replace `MainViewModel.cs:1351-1447` (`SpdifInputEnabled`/`SetSpdifInputEnable`) and `BulkParamsParser` `SpdifRxEnabledExt`. Pages: `HardwareSpdifInputPage` (the "Instances" card becomes the count), `HardwareI2SPage`, `HardwareAdatPage`.
- Presets get additive block fields in `PresetDocument.cs`, with older files migrated the way the firmware migrates them. Audio-only imports report a source whose input is off.

**Checks**
- ⏸ Pin regression on the user's board: read-only first, then moves only with consent.

### P7: Audio features (L, about 2 weeks)
**7a. Upmixer v2** (RP2350; Mac 718ea45 and d6883b3; firmware V35, spec `upmixer_v2_spec.md`)
- **Model:** two profiles (wValue 0/1).
  - Commands: `FX.UPMIX_CONFIG` 44 B + `CONFIG_EXT` 36 B (sources, `active_counts`, back offset, 7 routes); `UPMIX_ROUTE` (profile<<8 | ch); `UPMIX_STATUS` 32 B (running profile, over flags, 7 generated peaks, reasons 0-6); per-field 0x0890-0x08A1 by profile.
  - Generated channels A', B', C, SA, SB, BA, BB.
  - Route: output mask, trim (dB×2, -40 to +6) and polarity.
- **Matrix rows 2-4 are no longer borrowed.** Remove the row-sharing code from `MatrixMixerWindow` (`UpmixRowsActive`, "Upmix C/Ls/Rs"). Claimed crosspoints show an **UPMIX** badge with the tooltip "Taken by the Upmixer: while it runs, this output carries <gens> in place of this input. The crosspoint stays as the mix used when the upmixer is idle."
- **Window rewrite** (`UpmixerWindow.cs`, `Core/Models/UpmixModels.cs`):
  - Layout cards with mini room icons: 3.0, 5.0, 7.0, 5.1 to 7.1, Centre Fill, Dialogue, Vocal Cut.
  - A clickable room picture: per speaker, outputs, trim and "Invert polarity".
  - Source and activation above **Centre / Ambience** tabs.
  - Switching modes never rebuilds or resizes the window.
  - Overlap note "Both profiles serve ... input; profile 1 wins there."
  - Idle reasons (5 strings).
  - Gate text "Requires an RP2350 device with firmware wire format V35 or newer."
  - Note: decoding AC-3/DTS makes S/PDIF a 6-channel input, which affects `active_counts`.
- **Presets** carry both profiles, and v1 blocks migrate from the document's matrix (spec 8.1).
- **Onboarding:** reword the card with `introducedIn 1.1.7-beta1`, so people who saw the old one see it again.

**7b. Stereo Spatializer** (both chips; Mac 718ea45, firmware 827d07c, V36)
- **Wire:** `FX.SPATIAL_CONFIG` 0x08B0 is 32 B (table in the spec); per-field 0x08B1-0x08BA.
- **Window:** a new Tools window, "Stereo Spatializer...", **Ctrl+Shift+R** (free in `MainWindow.xaml`).
  - Modes Width and Crosstalk Cancellation, each with a stage drawing.
  - Starting Points: Narrow, Subtle, Wide, Extra wide, Double, Mono, Desktop pair, Stereo triangle, Close pair.
  - Width parameters: Width, Bass Width, Shelf Corner, Mid Amount. Crosstalk parameters: Speaker Angle, Attenuation, Trim.
  - Output pairs: All, Pair 1 only, or per pair. With none selected: "No output pair is selected, so nothing is processed."
- **Warnings:** boost "Can boost by up to +x dB"; an unlinked limiter breaks cancellation; crossfeed is also active on pair N.
- **Elsewhere:** onboarding card, presets and snapshots, and the gate text "Requires firmware with wire format V36 or newer."

**7c. AC-3 / DTS decoding** (Mac 9726bf2; firmware V37)
- **Settings > Inputs (`HardwareSpdifInputPage`), section "AC-3 / DTS Decoding":**
  - A **Stream** row with a dot and a badge: decoding (green), muted (orange) or grey. The caption reads "Decoding <codec> <layout> into inputs 1-6." plus the dialnorm dB, or a mute reason, or "The S/PDIF input is switched off.", or "No encoded stream on the S/PDIF input."
  - RP2350: **Decode AC-3 and DTS**, **Dynamic Range Control** Off/Half/Full (AC-3 only), **Dialogue Normalisation** Ignore/Apply (D8 caption). The pickers are disabled while decoding is off.
  - Footers: RP2350 "...32 ms for AC-3 and 16 ms for DTS. Output latency below 4 ms runs as 4 ms while decoding."; RP2040 explains that it detects and mutes, and that decoding needs an RP2350.
  - Edits follow `output_config_mode`, like the limiter: they mark the output config dirty and use the save bar.
- **Wire:** `INPUT.DECODE_CONFIG` 0x0360 (4 B), `SPDIF_RX_BITSTREAM_STATUS` 0x0328 (16 B), notification 0x0E.
- **Stats:** a **BITSTREAM** section (`StatsWindow.cs`): Format, Data Type, Burst Period, Bursts, Pc Error, Decode Load, Late Blocks.
- **Presets:** presets and snapshots carry the config; the import checkbox reads "Hardware I/O (..., AC-3/DTS decoding)".
- **Fix:** Source Names shows "Lightpipe, no pin assigned" instead of GPIO 255 (`MainViewModel.DeviceGlobals.cs:158`).

**7d. PWM output slots** (Mac 589e136; firmware 7bacb7a)
- **Wire and model:** `OutputSlotType` gains PWM. `OUTPUT.TYPE` 2, `PIN_R` 0x0413 (0xFF = partner), `PWM_LEVEL` 0x0415 (Low/Medium/High, default High).
- **Outputs settings:**
  - A PWM slot stays on one row.
  - The pin picker lists pairs "GPIO n/n^1", with tooltip "Left channel pin / right channel pin."
  - A quality menu sits beside the type picker.
  - A PWM note appears only when a slot is PWM.
- **Errors:**
  - Latency: "...set the output latency to 3 ms or more..." (options 1-3 refused; section 1)
  - "...its two pins are not one PWM slice"
  - "...its pin pair is in use or on a PWM slice the device reserves"
  - "GPIO n has no free PWM partner for <out>"
- **Device-driven changes:** honour PARAM_CHANGED when the device moves the right pin or reverts the type.
- **Stats:** PWM late writes (`PIPELINE_STATS` +20). PIN_CLAIMS function 13.

### P8: Bluetooth input and Control Surfaces caps v23/v24 (M, about 1 week)
Mac 73767e5, ff1180d, 891880c, 5b3fab0; firmware 1a8128a..de9684d.

**Presence gate.** Gate everything here on `RADIO.PRESENCE` (section 1), not on the page existing.

**Settings > Inputs, "Bluetooth Input"** (after ADAT, before Source Names)
- **Enable Bluetooth Input**, with the caption.
- **Status** row with a dot: Active / Inactive (orange) / Playing (green, "Input source, 44.1 kHz") / Waiting (yellow).
- **Discoverable** and **Connectable** switches.
- **Paired Devices** count ("one connected now"), with **Forget Bluetooth Pairings...** (`RADIO.WIFI_FORGET` scope 2), confirmed first.
- **Auto Switch** with its caption.
- Apply / Revert, USB only; otherwise the caption "Connect over USB to change these settings." Unapplied edits survive a refresh.
- Wire: `RADIO.BT_CONFIG` 0x0D55 (GET 4 B, SET 1 B), `BT_AUDIO_STATUS` 0x0D54, notification 0x13.

**Bluetooth as input source 7**
- It appears in the source picker, `InputSourceNames` (add "Bluetooth"), Source Names, Stats and preset apply. It is offered only while the switch is on, and it is stereo.
- "Bluetooth is the input source. Choose another source before turning this input off."
- If picked while off: "Bluetooth input is off. Turn it on in Settings > Inputs."
- A preset asking for Bluetooth where it is unavailable skips it and says why.
- The Inputs page stays visible on a radio build even with no wired source.

**Stats fix.** Stats names ADAT as the active source; today `StatsWindow.cs:328-331` falls through to "USB".

**Control Surfaces**
- Caps v23 (nouns 81-86, BT triggers) and v24 (87-93: title, artist, album as `CS_KIND_TEXT` display-only, playing, progress, now-playing, track). Add flag `CS_NDF_DISPLAY`. Rename "Bluetooth Playing" to "Bluetooth Playing State".
- Trigger-only nouns are refused as display pages.
- The INPUT_SOURCE noun reaches 7 (de9684d).
- **Text Scroll Speed** (`CS.DISPLAY_CONFIG` byte 10) in `ControlSurfacesPanel.Display.cs`. Display config writes keep the bytes they don't own.
- Files: `ControlSurfaceModels.cs:517`, `ControlSurfacesPanel.xaml.cs:719`.

**Beyond the Mac (optional; firmware supports it, the Mac has none of it).** Now-playing and transport UI (`BT_NOW_PLAYING` 0x0D57, `BT_REMOTE` 0x0D56, notification 0x14). Recommendation: leave it out for parity and list it as a follow-up.

**Checks.** ⏸ Needs a Pico W or Pico 2 W, plus a phone.

### P9: Wi-Fi devices (XL, about 2-3 weeks; D3)
Mac 34ebb84, b311366, 50eb397, 4e95378, 5b3fab0. Copy the UX in Mac `Documentation/wifi_device_ux_shape.md` section 3 exactly, with "Mac" changed to "PC". Firmware e5e2426, 1cc567c, 0ae2558, 532fbf8, adafa90.

**UDP transport** (`DSPiConsole.Usb/Transport/UdpTransport.cs`)
- `A5` framing: SET/GET/DISCOVER/HELLO/BYE, replies |0x80, notifications `A5 40`, control-taken `A5 41`, telemetry `A5 42`.
- Reliable resends at 150/300/600/1200 ms. Display reads are disposable: sent once, dropped after 200 ms.
- Capabilities from `SYS.PAGE_COMMANDS`, read once per link.
- Chunked bulk via `ALL_PARAMS_CHUNK`.

**Discovery** of `_dspi._udp`, reusing `Transport/DnsSd.cs` and the `LinkHubBrowser` patterns. The DISCOVER reply is 97 B and carries the serial.

**Adoption and token**
- A device is adopted over USB: `RADIO.CTRL_TOKEN` (8 B, never shown), stored per serial (DPAPI, like `LinkTokenStore`).
- `CTRL_CONFIG`: UDP enable, open mode, port (default 43715).

**Routes and failover** in `CompositeTransport`/`LinkHub` (replaced in v1.1.7 final, P8 of `v1.1.7-final-parity-plan.md`: a dropped USB cable is a disconnection, and a wireless link after it is a new connection)
- One entry per serial. Route order: USB, then this PC's Wi-Fi, then a hub. A device held by another controller ranks its own Wi-Fi entry after hubs.
- **USB wins.** Wi-Fi takes over within 2 s of an unplug, with the same handle and no disconnect, and USB takes back when it returns.
- 4 s notices: "USB disconnected. Continuing over Wi-Fi." and "Back on USB."

**One controller at a time**
- HELLO carries a client ID and the computer name; IN_USE is 0x0A.
- "<Name> is in use by <holder>." with **Take Control**.
- "Disconnected from <Name> because <holder> took control." is terminal: nothing reconnects on a timer.
- The picker subtitle reads "In use by <holder>".
- Send BYE on quit, on device switch, on USB takeover and when Wi-Fi control is turned off.

**Status row and picker**
- A Wi-Fi glyph after the name, with tooltip "Reached over Wi-Fi (ip)".
- Dot: amber when degraded (4 s with no reply), red when offline (10 s).

**Wired-only gating**
- Pin pickers, clocks, MCK, UART/I2C, factory reset, firmware install and Wireless writes are disabled up front, with "Available over USB only." or "Connect over USB to change these settings."
- Over Wi-Fi these are **allowed**: output pin, PWM right pin, ADAT out pin and DAC mute (0ae2558).
- Use the registry's `WIRED_ONLY` flag (0x80) rather than a hand list.
- Firmware install says "Connect the device over USB to install firmware."

**Telemetry**
- `RADIO.TELEMETRY` at 60 ms answers meter, RTA and status reads.
- If pushes stop for 1 s, fall back to polling.

**Settings > Wireless** (Control group)
- Shown only when `RADIO.PRESENCE` says a radio is fitted. Editable only over local USB.
- Read-only over Wi-Fi, with the banner "Connect the device over USB to change wireless settings. Changes made over Wi-Fi could cut off the connection they travel on."
- **Wi-Fi Network:**
  - Network row with **Change...** / **Choose...**.
  - Signal words: good ≥ -60, fair -61 to -72, weak below.
  - Address row (`NET_STATUS`) and "Join this network" switch.
  - Join dialog: name, password (never stored or prefilled), Security, Country. Join is enabled only for a name of 1-32 bytes and a password that is empty, 8-63 characters or 64 hex digits.
  - Wire: `WIFI_SSID`/`PASSPHRASE` halves/`COMMIT`; the stage expires after 10 s.
- **Wi-Fi Control:**
  - Active / Inactive / Disabled pill.
  - "Allow Any Console on This Network" confirms only when turned on.
  - Access token row ("Set on this PC" / "Set by another computer...") with **Regenerate**, which asks first.
  - Port row.
- **Reset Wireless Settings...** (`WIFI_FORGET` scope 1) asks first. Afterwards drop the token and the device record.

**Link hub sharing a Wi-Fi board** (`link: "wifi"`, spec branch 9.1.2)
- Only once D2 and the spec's owner decisions land.
- The Mac refuses every RADIO SET from remote sessions, which is stricter than the spec; follow the spec.

**Checks.** ⏸ Needs a radio board on the user's network, plus the Mac for the controller-handoff checks.

### P10: Updater, release and test tooling (S-M, about 3-4 days)
- **Software Update beta channel** (Mac 1029605):
  - Add **"Include beta releases"**, on by default, below "Check for updates automatically".
  - On: offer the newest release of either kind. Off: finals only, even to someone already on a beta.
  - Toggling re-judges the cached list with no network call.
  - Footer: "Betas bring new features first and may have rough edges."
  - Files: `AppRelease.NewestUpdate` (`Core/Updates/AppRelease.cs:56`), `AppUpdater.cs` (keep the last list), `AppSettings.cs`, `SoftwareUpdatePage.cs`, `AppUpdateTests.cs`. Keep the early-beta skip.
- **What's New:** port the Mac's 1.1.7-beta1 (20 items) and beta2 (9 items) entries from `Onboarding/WhatsNew.json`, changing Mac to PC. Write beta3+ entries for PWM, Bluetooth and Wi-Fi ourselves (the Mac has none yet). Add the "update the Console before the firmware" note.
- **Release notes** in the house style (memory: no em-dashes, no wire-version references).
- **README:** a protocol note, plus updates to the hardware and Link chapters.
- **Opt-in live sweep** (Mac 078b60e..a37dd6f, `LiveCommandSweepTests.swift`):
  - A hardware-gated xUnit class, off by default, with its own category.
  - It walks every GET and address, writes back unchanged, drives the view-model setters, checks the decoders (237 checks), and compares the ALL_PARAMS image before and after.
  - Flash and audio passes are separate opt-ins.
  - High value for proving P2, so build the read-only half during P2 if it helps. **Never run it without the user's go-ahead**: it writes settings and flash.

## 4. Order, effort and branching

| Phase | Size | Depends on |
|---|---|---|
| P0 groundwork | 1-2 d | ⏸ board for the spike |
| P1 transport core | 2-3 d | P0 |
| P2 call sites + V38 + 16-ch | 1.5-2 wk | P1 |
| P3 firmware update | 1-2 d | P1 (can run beside P2) |
| P4 refusals, retries, locks | 2-3 d | P2 |
| P5 Link 1.3 | 1-1.5 wk | P2, D2, D4. **First releasable point (beta1)** |
| P6 pins + input blocks | 1.5 wk | P5 |
| P7 upmix v2, spatial, AC-3/DTS, PWM | 2 wk | P2 (UI parts after P6 for pins) |
| P8 Bluetooth + CS v24 | 1 wk | P2, radio board |
| P9 Wi-Fi devices | 2-3 wk | P5, P8 presence gate, D3 |
| P10 updater, notes, sweep | 3-4 d | any time; notes last |

Total is roughly 11-14 weeks of focused work. Branch `release-1.1.7` off master. Pin the firmware and Mac refs and re-diff at each phase start (D9).

P7a/7b/7c/7d are independent of each other and touch separate files once P2 has landed. P7 and P8 could run as parallel sessions.

## 5. Full parity checklist

Protocol and transport
- [x] P0 WinUSB `wIndex`/STALL/iSerial spike
- [x] P0 Registry + generator + drift test
- [x] P1 STALL class, probe gate, legacy classifier, iSerial serial, LAST_RESULT outcome sets, PAGE_COMMANDS
- [x] P2 All call sites; old table deleted; write-as-reads to SETs with PIN_CONFIG back-mapping
- [x] P2 Status split, FILTER.BAND, MATRIX_ROUTE, per-channel preamp, clips, presets, CS display, RTA 256 B cap
- [x] P2 ALL_PARAMS / CHUNK bulk; V38 parser; PARAM_CHANGED offsets
- [x] P2 PDM removed, 16-channel model
- [x] P2 Notifications 0x0E/0x11, tolerate 0x12-0x14, PARAM_SRC 10/11
- [x] P2 Gates moved to PAGE_COMMANDS
- [x] P2 ADAT GPIO 0
- [x] P2 VCXO trim and rate from INPUT.STATUS
- [ ] P3 Legacy banner and update, 0xF0 for legacy, verify after a downgrade, remote card, Getting Started card, bundled 1.1.7 UF2s
- [ ] P4 Refusal notice and wording, springback, BandWriter, retries, timeout read retry
- [ ] P4 "Saving to flash" for the active slot, per-refusal lock wording

Link
- [x] P5 Re-vendor dspi-link, ID policy, `denied_ids`, minor 3, web rebuild
- [x] P5 `protocol` field, legacy 0x86 / poll unsupported, no "0.0.0" attach
- [x] P5 Status pass-through 0x08-0x7F, LAST_RESULT forward, gate replies
- [x] P5 Page-0 refusal, `len` 0 refusal, full-ID poll and analyser keys, chunk bulk, `device.rename` 0x0124
- [x] P5 Writer exclusion widened
- [x] P5 Cold snapshot, TOO_LARGE order, `poll.error` codes, `hub.stats`, `/info` shared only, snapshot epochs, token revocation (D4)
- [x] P5 Client gating on `protocol`, the "not connected because..." UI
- [x] P5 L-e polish: PIN-cancel return, the verification items (browse-restart check still open)
- [ ] P5 Gates 1', B', and the old Gates 2-4

Settings and features
- [x] P6 PinMap, owner pickers, Pin Overview, holder-naming refusals, PinIOApply, "Pins changed on load", DAC mute 5 ms default; local rules deleted
- [x] P6 Input blocks: switches, count, picker filtering, messages, preset fields and migration
- [ ] P6 Pin regression on the user's board (read-only first, then moves only with consent)
- [x] P7a Upmixer v2 model, window redesign, matrix badge, presets and migration, onboarding
- [x] P7b Stereo Spatializer window, Ctrl+Shift+R, presets, onboarding
- [x] P7c AC-3/DTS section, Stats BITSTREAM, presets, the "Lightpipe, no pin assigned" fix
- [x] P7d PWM type, pair picker, quality, note and errors, latency rules, PWM stats
- [ ] P7 in-app check by the user (all four untested in the app; board writes need consent)

**P7 status (2026-12-09, committed after an audit):** 7a-7d code done, app builds, 1201 tests pass.
- Audit fixes: spatial bulk seed set synchronously (a deferred seed missed the saved baseline and showed false unsaved changes); v1 upmix migration skips disabled outputs (firmware `upmix.c`; the Mac has the same bug); Upmixer window ignores callbacks queued after close; a slot-type PARAM_CHANGED applies its payload instead of a GET that still returns the old type until the DAC mute hold ends, and our own type switch re-reads only on failure; a left-pin SET re-reads the right pin; decode writes run on one ordered chain, off the UI thread for Discard, re-reading on failure; decode keys put the pending dot on the S/PDIF input page.
- Firmware bug found (not ours to fix): `vc_page_fx.c` `fx_upmix_ext_set` notifies `addr >> 8`, so a profile 1 CONFIG_EXT SET notifies profile 0 and other hosts miss profile 1's sources, counts and routes until a full re-read. Should pass the profile.
- 7a: `UpmixV2Models.cs` (profiles, routes, migration, 32 B status, `UpmixRules`); VM rewritten around `UpmixProfiles` and per-profile setters; old v1 matrix row sharing removed; UPMIX claim badge; presets carry both profiles and migrate v1 blocks from the document matrix; window rewritten (layouts, Win2D room, route flyout, Centre/Ambience tabs).
- 7b: `SpatialModels.cs`, `MainViewModel.Spatial.cs` (writes on one ordered chain), presets and snapshot diff, `SpatializerWindow.cs` (Win2D stage), Tools > Effects "Stereo Spatializer..." Ctrl+Shift+R.
- 7c: `BitstreamDecode.cs`, `MainViewModel.Decode.cs`, Inputs page section, Stats BITSTREAM, presets, ADAT "no pin assigned".
- 7d: PWM slot type, `PIN_R`/`PWM_LEVEL`, pair picker and quality menu, latency options, PWM late writes.
- Onboarding: upmixer card reworded and spatializer card added, both introduced 1.1.7-beta1.
- Known gaps: the decoded-input relabelling (L, R, C, LFE, Ls, Rs) lives only in `UpmixerWindow.InputName`, not the view model; the upmixer's Centre/Ambience tab choice is not persisted across launches.
- [x] P8 Bluetooth section, source 7, presence gate, Stats ADAT name fix
- [x] P8 CS caps v23/v24, Text Scroll Speed, the noun rename
- [ ] P8 in-app check (needs a Pico W or Pico 2 W and a phone)

**P8 status (2026-12-09, committed 2b47724):** app builds, 1218 tests pass.
- Bluetooth: `Core/Models/BluetoothModels.cs` (BT_CONFIG with unknown bits kept and the queued byte preferred, BT_AUDIO_STATUS flags, bonds and playout from 168, pill, copy), `MainViewModel.Bluetooth.cs` (gate: BT_CONFIG implemented and RADIO.PRESENCE not "no radio"; staged edits that survive a refresh; Apply with the VC_ERR_STATE wording; Forget Pairings via WIFI_FORGET scope 2, busy retries, then waits on WIFI_STATUS's write-pending bit; event 0x13 re-reads the live state). `InputSource.Bluetooth = 7` in the picker, titles, details, Source Names (read only on radio builds), stereo channel count, bulk source, Stats (ADAT and Bluetooth now named) and preset skip reasons. Selecting it words a VC_ERR_STATE refusal as "Bluetooth input is off...".
- Windows has one page per input, so the Mac's Inputs-page section is a **Settings > Bluetooth** page (`HardwareBluetoothPage.cs`, beside ADAT), shown only when the gate passes; read-only off local USB.
- Control Surfaces (subagent): nouns 81-93, `CsKind.Text`, `NdfDisplay`, bindable/displayable rules, Now Playing bar borrows progress, Text Scroll Speed (byte 10 kept as read, zeroed below caps 24), "Bluetooth Playing State", INPUT_SOURCE value 7; `ControlSurfaceCatalogTests` on the Mac's v24 fixture.
- Not done (optional, beyond the Mac): now-playing and transport UI (BT_NOW_PLAYING, BT_REMOTE, event 0x14).
- [x] P9 UDP transport, discovery, adoption, failover, single controller, telemetry, wired-only gating, Wireless page, reset
- [ ] P9 hub sharing of a Wi-Fi board (`link: "wifi"`, waits on the 9.1.2 owner decisions)
- [x] P9 in-app and board check (Pico W, 2026-12-10: the user reports everything works)
- [ ] P9 follow-up: the user is changing the firmware to drop WIRED_ONLY from the input pins, clocks, MCK, UART/I2C and CS bindings (no radio pin is selectable, the 0ae2558 argument). Then re-vendor the registry, and consider gating on the board-reported PAGE_COMMANDS flags instead of the compiled registry (`WiredOnlyGate`).

**P9 status (2026-12-10, uncommitted, audited):** app builds, 1475 tests pass (4 skipped).
- P9a core, `DSPiConsole.Usb/Transport/Wifi/`: `WifiWire` (A5 framing, DISCOVER 48/64/97 B, HELLO, access problems, `IsRefusedOverWifi` incl. the firmware's bulk rule), `WifiPlatform` (injectable clock and sockets, `WifiEventQueue`: link events never run on the receive thread), `UdpControlLink` (150/300/600/1200 ms resends, disposable polls, HELLO/take/BYE, degraded 4 s / offline 10 s), `WifiTelemetry` (60 ms push cache, 1 s poll fallback), `WifiDeviceLink` (probe, PAGE_COMMANDS, 512 B chunked bulk), `WifiTransport : IDspTransport`, `WifiDiscovery` (DISCOVER rounds + `_dspi._udp`), `WifiClientIdentity`.
- P9c: `WifiTokenStore` (DPAPI), `WifiDeviceRecords`, `DspDevice.Radio.cs`, `Core/Models/WirelessModels.cs`, `MainViewModel.Wireless.cs`, Settings > Wireless (`ControlWirelessPage.cs`, Control group after Control Interfaces). No Apply/Revert: the Mac page acts at once and confirms the destructive actions. Password rule follows the firmware (8-63 printable ASCII; 64 hex only with WPA2/Automatic); Automatic with no password commits as open.
- P9b: `WifiLinkCoordinator`, `CompositeTransport.Wifi.cs` (routes USB > this PC's Wi-Fi > hubs > held Wi-Fi; failover inside the composite with the same Generation and a synthetic BULK_INVALIDATED; take-back on USB; Wi-Fi retry through a 60 s grace onto a replacement path), `DeviceLinkKind.Wifi`, `IsOverWifi`/`IsLocalUsb` (IsRemote still means hub only), status row glyph and amber dot, Take Control (runs the unsaved-changes prompts), BYE on quit/switch/take-back/control off, RTA per channel over Wi-Fi.
- P9d: `WiredOnlyGate` from the registry; I2S clock, MCK, S/PDIF/ADAT input pins, Control Interfaces, CS bindings, factory reset and firmware install disabled up front over Wi-Fi; output pin, PWM right pin, ADAT out pin and DAC mute stay editable (0ae2558). `ApplyPinIO` holds wired-only fields over Wi-Fi and lists them as skipped. VcBlocked maps to pin status 0xFE.
- Audit (3 auditors) fixed: DISABLED reply to a guard HELLO looped forever and sent timed-out SETs late; link events ran on the UDP receive thread (Connected → LoadCommands deadlock); blocking DNS under the link lock and a socket leak; Take Control lost during a connect; hub auto-select during a failover; a pick during a failover stranded the view model; the Mac's Wi-Fi retry was missing; Take Control skipped the unsaved-changes prompts; a failover notice could follow "Back on USB."; a hub-driven device listed by its Wi-Fi route; the Control pill said Active before the device joined (CTRL_CONFIG flag 2 only mirrors the switch); join gave up after one NOT_FOUND (stale attempt baseline); join waited 60 s with the join switch off or for the network already joined; a briefly locked token or records file wiped every other device's entry; a reset that never ran discarded Bluetooth edits. The first three Wireless bugs are also in the Mac.
- Known: pin status 0xFE now means both "wired only" and the view model's `LockRefusedStatus`; no staged change returns a pin-family status today. Not done: Wi-Fi scan list, "Set Up Again" highlight after a rejected token, firmware-update/Getting Started wording polish beyond the disabled button, Wi-Fi status for a device driven through a hub.

Release
- [x] P10 Beta channel toggle
- [x] P10 What's New (1.1.7-beta1, beta2 ported; beta3 written for Wi-Fi, Bluetooth, PWM, CS)
- [ ] P10 Release notes, README (last, at release time)
- [x] P10 Opt-in live sweep (built and audited; never run: needs the user's go-ahead)

**P10 status (2026-12-10, uncommitted, audited):** app builds, 1479 tests pass (10 skipped, 6 of them the live sweep).
- Beta channel: `UpdateFeed.NewestUpdate(..., includeBetas)` (on: newest of either kind; off: finals only, also for someone on a beta), `AppSettings.UpdateIncludeBetas` (default on), `AppUpdater.IncludeBetasChanged` re-judges the last fetched list with no network call, "Include beta releases" card on Settings > Software Update with the Mac's footer sentence as its description. Early-beta skip kept.
- What's New: three 1.1.7 entries with Windows menu and page names; `WhatsNewFileTests` checks the shipped file parses, has no em-dashes and its newest entry is the project version.
- Live sweep: `DSPiConsole.Core.Tests/Live/` (trait `Category=LiveHardware`). `DSPI_LIVE_SWEEP=1` (EveryCommand, EveryCommandOverLink, ReplyDecoding), `DSPI_LIVE_FLASH_SWEEP=1` (FlashCommands), `DSPI_LIVE_AUDIO_SWEEP=1` (AudioFollowsSettings), `DSPI_LIVE_FLASH_RESTORE=<backup file>` (RestoreFlashBackup), optional `DSPI_SWEEP_SERIAL`, `DSPI_SWEEP_REPORT`. App must be closed (WinUSB is one process). Drives DspDevice, not MainViewModel (WinUI project can't be built in tests).
- Sweep audit fixed: radio configs (Wi-Fi control, AirPlay, Bluetooth) lost to the flash pass's factory reset; independent-IO-mode values not restored by the image; no try/finally or usable backup (now timestamped, full, replayable); empty starting slot not reloaded; command-sweep exits that skipped restores; speaker-unsafe candidate values (now mutes all outputs first and only moves values in the safe direction); the Link test hub open to the LAN as admin (now PIN mode before it listens); RP2040 indexes; linked-limiter neighbour; factory reset and preset load counted before they took effect; several boards.

**Catch-up audit (2026-12-10):** P1-P6, P8 and the two commits after P10 (6 auditors; P7, P9 and P10 were audited on completion). Found and fixed:
- P3: the update verifier accepted whichever board the transport switched to (two DSPis on one PC), now only the flashed board's serial; a board too new to read was never offered as a downgrade (no warning); a refused bootloader request left the window spinning.
- P1/P4: band writes over DSPi Link that the board answered VC_ERR_BUSY were dropped (the pump now resends 0x04/0x17 too, spec 8.1); a band record still being resent could land after a bypass toggle with a stale flag (bypass now patches it, at both the device and the pump).
- P5: any auth.token failure (rate_limited included) deleted the stored token, now only unauthenticated; a different hub answering at the address deleted or overwrote the real hub's token, now the connection fails instead; an open-access session could survive a switch to PIN mode by a race.
- P6: Settings Discard also switched the input source back (the Mac clears it); a partly refused Revert left changes that could never be discarded; Reset Pins sent MCK pin 13 on RP2040 (21 there); the I2S clock-mode change in a pin apply wasn't waited for (now up to 3 s); a left-pin undo lost a right PWM pin chosen apart.
- P8 and after: a failed Forget Bluetooth Pairings was hidden behind an earlier "Saved"; siggen config/start didn't wait over Link, so Rejected never showed; SetAndWait didn't wait for band writes.
- P2: nothing material; S/PDIF debug fields that 1.1.7 reserves removed from Statistics. Not fixed (low confidence): BAND_BYPASS sets no ExpectEcho.

## 6. Open questions for the user
D1-D9 above. Most urgent:
- **D2:** will you bring dspi-link up to date first?
- **D3 / P8 / P9:** do you have a Pico W or Pico 2 W?
- **P0:** when can a board go to 1.1.7 for the WinUSB spike?
