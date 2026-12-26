namespace VsChatHistoryToolkit;

/// <summary>Hard limits applied to every command. Callers can lower them, never raise them.</summary>
public static class Caps
{
    public const string Coverage = "session-store.db only";
    public const string FolderCoverage = "session-store.db and session-state folders";

    public const int FolderScanMaxSeconds = 30;
    public const int FolderHitsPerChat = 3;
    public const long SessionLogMaxBytes = 512L * 1024 * 1024;
    public const int SessionLogMaxLineBytes = 8 * 1024 * 1024;

    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
    public const int MaxSearchTerms = 10;
    public const int MaxTermLength = 64;
    public const int SnippetChars = 200;
    public const int TitleChars = 160;

    public const int DefaultTurnChars = 1500;
    public const int MaxTurnChars = 4000;
    public const int MaxTurnsPerCall = 10;
    public const int TurnsBudgetChars = 40_000;

    public const int MaxCheckpoints = 50;
    public const int CheckpointOverviewChars = 600;
    public const int CheckpointFieldChars = 2000;
    public const int CheckpointsBudgetChars = 60_000;

    public const int StatsTop = 25;

    public const int MaxUsageTurns = 100;
    public const int UsageBreakdownDefaultLimit = 100;
    public const int UsageBreakdownMaxLimit = 500;

    public const int FilePathChars = 400;

    public const int DoctorLargestFiles = 10;

    public const int EventsMaxBytes = 512 * 1024 * 1024;   // real logs reach 126 MiB and keep growing; session-end events sit at the end of a file
    public const int EventsMaxSeconds = 10;
    public const int EventsMaxLines = 500_000;
    public const int EventsMaxLineBytes = 1_000_000;
    public const int EventsNames = 100;   // event types, tools, skills and permission kinds
    public const int EventsTop = 25;   // models per shutdown
    public const int EventsCompactions = 25;   // newest kept
    public const int EventsShutdowns = 10;   // newest kept

    public const int RollupMaxSeconds = 60;
    public const long RollupMaxBytes = 512L * 1024 * 1024;
    public const int RollupTop = 25;
    public const int RollupTopChats = 5;

    public const int RenameTitleMaxLength = 120;
    public const int ActiveWindowMinutes = 10;

    public static int ClampLimit(int? requested, out bool clamped)
    {
        clamped = false;
        if (requested is null) return DefaultLimit;
        if (requested < 1) throw new ToolkitException(ErrorKind.Usage, "--limit must be at least 1.");
        if (requested > MaxLimit) { clamped = true; return MaxLimit; }
        return requested.Value;
    }
}
