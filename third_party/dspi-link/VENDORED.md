# Vendored dspi-link

Copied from https://github.com/weeblabs/dspi-link: `spec/`, `policy/`, `fixtures/` and `LICENSE` (MIT).

- Commit: 2f3b7af ("Bridge host tests: the fake DSPi's serial builds with GCC 15 too"), spec 1.3, firmware 1.1.7 (wire V42)
- Tag: none yet. Re-vendor from a tag once one is cut, and record it here.

`policy/commands.json` is embedded in DSPiConsole.Core as the hub's command table, keyed by paged
command ID and direction since spec 1.3 (`policy/firmware/` holds the firmware registry it was
derived from), and the
fixtures drive DSPiConsole.Core.Tests/Link. Do not edit these files here; change them upstream
and copy them again.

The browser page the hub serves (`DSPiConsole/Web`) is built from `js/` at the same commit by
`Tools/BuildLinkWeb/build.ps1` (Node 20.19 or later). Rebuild it whenever this commit changes.
