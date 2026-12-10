# Changelog

All notable changes to **DBX MySQL Debugger (`dbx-mysql-debugger`)** are documented in this file.

## [1.0.1] - 2026-12-10

Security hardening & DBX Store review fixes:

- **Publisher Alignment**: Updated `manifest.json` publisher to `tobywave` to match the GitHub owner account (`TobyWave`).
- **Credential Storage Hardening (`QuickSecretStore`)**:
  - Removed the file-derived AES fallback when no OS credential store is available; `Save()` now explicitly refuses to persist passwords to disk without an OS keyring (Windows DPAPI, macOS Keychain, or Linux `secret-tool`).
  - Updated macOS Keychain writes to pass Base64-encoded secrets over `/usr/bin/security -i` `stdin` instead of process `argv` so passwords are never visible in `ps`.
- **Build Provenance**: Upgraded `@dbx-app/plugin-cli` to `0.1.11`, embedded Git commit SHA (`SourceRevisionId`) into the .NET 11 sidecar binaries, and included full `source` provenance (`revision`, `dirty: false`, `workflowRunUrl`) in `release-candidates.json`.

## [1.0.0] - 2026-12-09

First public Marketplace release — full parity with and key capabilities surpassing dbForge Studio for MySQL.

### Highlights
- **Logpoints (Tracepoints)**: Attach non-stopping `{expr}` log templates (e.g., `id={v_id}, total={v_sum}`) to any breakpoint, with optional condition & hit-count filtering and live streaming into the **Trace Log** tab.
- **Watchpoints (Data Breakpoints)**: Pin any variable (`⚡`) in the Variables panel to automatically break whenever its value changes, displaying exact `old -> new` transition banners and trace entries.
- **Visual Query Profiler**: Upgraded `EXPLAIN` / `EXPLAIN ANALYZE` dialog with an interactive **Visual Plan Tree** parsed from `EXPLAIN FORMAT=JSON` plus **Profiler Metrics & Multi-Run Comparison** (`durationMs` and `SHOW SESSION STATUS` deltas inside rollback-safe transactions).
- **Call Hierarchy & Find References**: New `debug/findReferences` RPC and interactive dialog scanning schema routines, triggers, events, and tables to browse incoming Callers and outgoing Callees with one-click line navigation.
- **SQL Semantic Diagnostics & `F2` Local Rename**: Real-time detection of duplicate `DECLARE` variables, `CALL` to missing procedures, and undeclared `SET` targets in routine bodies, plus one-transaction `F2` local variable/parameter renaming in CodeMirror 6.
- **Data Viewer Image Preview**: Automatic detection and preview of Base64 / Hex / Data-URI / SVG image payloads alongside Text, JSON, XML, and Hex dump views.
- **SSH ProxyJump (`-J`) & Host Theme/Locale Sync**: Bastion/jump-host support in Quick Connect SSH tunnels and full live host theme/locale synchronization.
- **Verified Quality**: 172/172 automated unit & MySQL 8.0 sandbox integration tests passing, 0 `svelte-check` errors/warnings.

## [0.9.0] - 2026-12-08
- Added engine `0.2.4` `mode = 9` target-connection evaluation bridge for session-private `TEMPORARY TABLE`s (watches + `previewTable`) and real `@@SESSION.*` system variables.
- Added live intermediate result streaming (`LIVE`), external client Attach/Listen mode (`debug/startAttach`), `BEFORE` trigger `NEW.*` runtime editing, `debug/explain`, Data Viewer, result grid sort/filter/export, SSL/SSH quick connect, script selection debugging, and object create/drop wizards.

## [0.8.0] - 2026-12-07
- Unified CodeMirror 6 editor with SQL formatting and diagnostics, lockless function/trigger depth stepping and variable editing, pause-on-END, conditional/hit-count breakpoints, `LAST_INSERT_ID()` watches, uncommitted table preview, per-statement timings, GTID/InnoDB runtime auto-adaptation, rollback sandbox, and DBX AI diagnostics.
