# Vendored dspi-link

Copied from https://github.com/weeblabs/dspi-link: `spec/`, `policy/`, `fixtures/` and `LICENSE` (MIT).

- Commit: synced from `DSPi-Console` tag `v1.1.7-beta2` (`a6c8ce1`, spec 1.3 draft; `dspi-link` `4aec5ab`)
- Tag: `v1.1.7-beta2` (`DSPi-Console`)

`policy/commands.json` is embedded in DSPiConsole.Core as the hub's command table, and the
fixtures drive DSPiConsole.Core.Tests/Link. Do not edit these files here; change them upstream
and copy them again.

The browser page the hub serves (`DSPiConsole/Web`) is synced from `DSPi-Console` `v1.1.7-beta2`
(`DSPi Console/Web`), or can be rebuilt from `dspi-link` `js/` by `Tools/BuildLinkWeb/build.ps1`
(Node 20.19 or later). Rebuild or re-sync it whenever this version changes.
