# Project State

This file is overwritten (not appended) at the end of each working session.

## Current Focus
- Schema 10 support (history schema 8 and 10 supported; others fail closed with `schema_mismatch`). Partial-counter policy: see `docs/CLI_CONTRACT.md` "Supported schemas and incomplete counters". New metadata-only `schema` command.

## Open Tasks / Known Issues
- Toolkit `VERSION` bumped 1 to 2 for schema 10 (the build script rebuilds when it changes); skill `vs-chat-history` is v14.
- Uncommitted: all schema 10 work is in the working tree, nothing committed, pushed or installed. CopilotUsageMeter must republish the CLI afterwards.
- `usage-breakdown`, `usage`, `usage-turns`, `usage-top` and `stats` now report `incomplete_requests`; consumers should treat non-zero as partial.
- Registered graph remains at commit `6e1aa5d`; it has not been rebuilt for the newer commands.

## Recently Changed Files
- Core: `StoreConnection.cs`, `ChatStore.cs`, `Results.cs`. CLI: `CliRunner.cs`, `TextFormatter.cs`.
- Tests: `FixtureStore.cs` (schema 10 fixtures), `ReadCommandTests.cs`, `CliTests.cs`, `UsageTurnsTests.cs`, `UsageTurnsCliTests.cs`, `UsageBreakdownTests.cs`; synthetic fixtures only.
- Documentation: `README.md`, `docs/CLI_CONTRACT.md`, `docs/DESIGN_DECISIONS.md` and this file.