# Vendor protocol registry

The firmware's own description of the paged vendor protocol (firmware 1.1.7 and
later), copied verbatim from the firmware repository's `Documentation/protocol/`.

| File | What it is |
|------|------------|
| `dspi_commands.json` | Every page and command: ID, directions, sizes, address kind, flags, build condition. |
| `legacy_map.json` | How each 1.1.6 opcode maps onto the paged commands, and the result-code to `PIN_CONFIG_*` status mapping. |

**Source:** firmware tag `v1.1.7` (commit `b532a33`).
`policy/firmware/` in dspi-link `2f3b7af` comes from a slightly later commit; its `dspi_commands.json`
differs only in the `RADIO.BLE_STATUS` description, and its `legacy_map.json` not at all.

`Tools/VendorProtocol` turns `dspi_commands.json` into `VendorCommands.g.cs`
(the `VC.PAGE.NAME` constants and the registry table):

```
dotnet run --project Tools/VendorProtocol
```

Do not edit the JSON or the generated file by hand.
`VendorCommandsTests` fails when the generated file and the registry disagree.

A release must replace both JSON files with the copies from the firmware tag whose
UF2 images it bundles, regenerate, and update the source line above.
