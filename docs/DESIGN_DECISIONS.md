# Design Decisions

## 2026-11-10 — Keep chat-store reads read-only and WAL-aware

- **Decision:** Open query paths with SQLite read-only mode and `PRAGMA query_only=ON`; do not use immutable mode. Keep writes limited to the explicit session rename and undo commands.
- **Rationale:** The toolkit can inspect the live Visual Studio database, including WAL-backed rows, without copying or mutating it during reads; the narrow write surface limits unintended changes.
- **Alternatives considered:** Opening the database immutable or copying it before reading were not chosen because they can miss live WAL state or create unnecessary copies of local chat data.

## 2026-11-10 - Dedicated numeric latest-turn snapshots (toolkit-turn-gaps)

- **Decision:** Add `usage-turns <id> [--limit N]` with newest distinct usage indices returned ascending and whole-session totals from the same SQL snapshot. Keep `usage --by-turn` and its first-100 shape unchanged.
- **Rationale:** Polling clients can replace numeric rows by stable turn index after 100+ turns without fetching titles/messages or assuming contiguous indices. Per-turn endpoints use valid usage-event timestamps across main/subagents; invalid or missing timestamps stay explicitly incomplete rather than being inferred from a clock or message.
- **Alternatives considered:** Extending the existing usage result would also expose model/session identifiers and couple callers to its other aggregates; retrieving `turns`/`show` would unnecessarily read chat content. Neither is needed for this bounded numeric interface.

## 2026-12-15 - Schema 10 support with partial (never zero-filled) counters

- **Decision:** Accept history schema 8 and 10 only (shape-checked for 10); add metadata-only `schema` command; NULL counters yield partial sums plus `incomplete_requests` instead of zeros or a failed command.
- **Rationale:** The live store moved to schema 10, which allows NULL turn indices, counters and durations. Failing a whole all-history query for a few incomplete rows hides valid data, and zero-filling would misstate it.
- **Alternatives considered:** Failing closed on any NULL counter (rejected: 3 of 52k requests broke `stats`); making every token field nullable (rejected: wider contract break; only `usage-breakdown` uses null for a fully missing counter).

## 2026-12-26 - Usage and files of folder chats are merged into an in-memory copy of the database

- **Decision:** When a session log can add something, the database is copied to memory, completed from the log and queried with the same SQL. Compaction and the part of cumulative totals no record explains are shown as separate `compaction` and `unattributed` figures. This reverses the database-only rule of 2026-12-15 for usage, statistics and files.
- **Rationale:** One set of queries keeps database-only figures unchanged, and records reconciled exactly with shutdown totals on real logs. Shutdown values are cumulative, so only the latest is used (also in `rollup`).
- **Alternatives considered:** Separate aggregation code for logs (rejected: two sets of rules); spreading unexplained totals over turns or days (rejected: it would invent a date).

## 2026-12-15 - Fall back to session-state folders for chats the database lacks

- **Decision:** Search and reading commands merge `session-store.db` with `session-state` folders, streaming the logs on each call. The database wins unless the log has more turns. Usage, statistics, files and rename stay database-only and report `unindexed_chats`.
- **Rationale:** A Visual Studio update stopped adding new chats to the database, so they could not be found. Turns are `user.message` events without `agentId`, which matched the stored turns of the indexed chats.
- **Alternatives considered:** A cache or index of our own (rejected for now: more state to keep correct, and a scan is fast enough); estimating credits from `usage_record` events (rejected: not verified against the chat footer).
