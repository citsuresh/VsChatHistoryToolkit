# Project State

This file is overwritten (not appended) at the end of each working session.

## Current Focus
- Usage, statistics and files include chats from `session-state` logs, and `events` no longer cuts lists of large logs as early (`VERSION` 4, committed).
- `VERSION` 5 adds `usage-breakdown` groupings `effort`, `initiator`, `finish_reason` and `content_filtered` counts.
- `VERSION` 6: requests read from logs carry those values, and `refs` finds chats by head commit or work item from the logs. Visual Studio stopped writing `session-store.db` on 2026-12-14 on this machine, so recent data comes from the logs.

## Open Tasks / Known Issues
- CopilotUsageMeter publishes its own CLI copy and must republish it to get these changes.
- Not built: renaming folder-only chats and reading subagent messages.
- `usage-breakdown`, `usage`, `usage-turns`, `usage-top` and `stats` now report `incomplete_requests`; consumers should treat non-zero as partial.
- Registered graph remains at commit `6e1aa5d`; it has not been rebuilt for the newer commands.

## Recently Changed Files
- Core: `ChatStore.cs`, `ChatStore.Usage.cs`, `ChatStore.Folders.cs`, `UsageLog.cs`, `LogLines.cs`, `SessionLog.cs`, `EventsSummaryScanner.cs`, `Results.cs`, `Caps.cs`. CLI: `CliRunner.cs`, `TextFormatter.cs`.
- Tests: `FolderUsageTests.cs`, `FolderChatTests.cs`, `EventsTests.cs`, `RollupTests.cs`; synthetic fixtures only.
- Documentation: `README.md` and `docs/`.
