# Project State

This file is overwritten (not appended) at the end of each working session.

## Current Focus
- Session-state folder fallback for chats missing from `session-store.db` (see `docs/CLI_CONTRACT.md` "Session-state folders"); `VERSION` 3.

## Open Tasks / Known Issues
- The folder fallback is `VERSION` 3; push it before the v16 skill.
- CopilotUsageMeter publishes its own CLI copy and must republish it to get the folder fallback.
- Not built: usage and file data for folder-only chats, renaming them, and reading subagent messages.
- `usage-breakdown`, `usage`, `usage-turns`, `usage-top` and `stats` now report `incomplete_requests`; consumers should treat non-zero as partial.
- Registered graph remains at commit `6e1aa5d`; it has not been rebuilt for the newer commands.

## Recently Changed Files
- Core: `ChatStore.cs`, `ChatStore.Folders.cs`, `SessionCatalog.cs`, `SessionLog.cs`, `CheckpointFiles.cs`, `Results.cs`, `Caps.cs`, `SessionRenamer.cs`. CLI: `CliRunner.cs`, `TextFormatter.cs`.
- Tests: `FolderChatTests.cs`; synthetic fixtures only.
- Documentation: `README.md` and `docs/`.
