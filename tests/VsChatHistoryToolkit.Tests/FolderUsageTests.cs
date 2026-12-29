using System.Text.Json;
using VsChatHistoryToolkit;

namespace VsChatHistoryToolkit.Tests;

/// <summary>Usage and files taken from session logs, alone or together with database rows. Synthetic data only.</summary>
public sealed class FolderUsageTests
{
    private const string Indexed = "11111111-1111-1111-1111-111111111111";
    private const string Folder = "22222222-2222-2222-2222-222222222222";

    private static string Event(string type, object data, string? agent = null)
    {
        var o = new Dictionary<string, object> { ["type"] = type, ["timestamp"] = "2026-02-01T10:00:00.000Z", ["data"] = data };
        if (agent is not null) o["agentId"] = agent;
        return JsonSerializer.Serialize(o);
    }

    private static string User(string text) => Event("user.message", new { content = text });

    private static object Use(long input, long output, long nano, string model = "m") =>
        new { model, inputTokens = input, outputTokens = output, copilotUsage = new { totalNanoAiu = nano }, cost = 1.0 };

    private static string Request(long input, long output, long nano, string? agent = null) =>
        Event("session.usage_record", new { usage = Use(input, output, nano) }, agent);

    private static string Compaction(long input, long nano) =>
        Event("session.compaction_complete", new { compactionTokensUsed = Use(input, 1, nano) });

    private static string Shutdown(long requests, long input, long output, long nano) => Event("session.shutdown", new
    {
        totalNanoAiu = nano,
        modelMetrics = new Dictionary<string, object>
        {
            ["m"] = new { requests = new { count = requests }, usage = new { inputTokens = input, outputTokens = output }, totalNanoAiu = nano },
        },
    });

    private static string[] Tool(string call, string name, object arguments, bool success = true) => new[]
    {
        Event("tool.execution_start", new { toolCallId = call, toolName = name, arguments }),
        Event("tool.execution_complete", new { toolCallId = call, success }),
    };

    private static void AddLog(FixtureStore fx, string id, params string[] events)
    {
        fx.WriteYaml(id, FixtureStore.SampleYaml(id, "Log chat"));
        fx.WriteEvents(id, events);
    }

    [Fact]
    public void Database_rows_and_log_records_pair_one_to_one()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        fx.AddUsageTable();
        fx.AddUsage(Indexed, 0, "m", 100, 10, nanoAiu: 5);
        // The log holds the same request twice: one is the database row, the other is a second request.
        AddLog(fx, Indexed, User("hi"), Request(100, 10, 5), Request(100, 10, 5));

        var r = new ChatStore(fx.Paths).Usage(Indexed, byTurn: true);

        Assert.Equal((2L, 200L, 10L), (r.Total!.Requests, r.Total.InputTokens, r.Total.NanoAiu));
        Assert.Equal("both", r.Source);
        Assert.Null(r.Unattributed);
    }

    [Fact]
    public void Folder_chat_usage_keeps_subagents_compaction_and_unattributed_apart()
    {
        using var fx = new FixtureStore(10);
        // One request from before the log (resumed chat) is only in the cumulative shutdown total.
        AddLog(fx, Folder, User("one"), Request(100, 10, 5), Request(50, 5, 2, agent: "a1"), Compaction(30, 3),
            User("two"), Request(200, 20, 7), Shutdown(4, 750, 75, 20));
        var store = new ChatStore(fx.Paths);

        var r = store.Usage(Folder, byTurn: true);

        Assert.Equal((3L, 350L), (r.Main!.Requests + r.Subagents!.Requests, r.Main.InputTokens + r.Subagents.InputTokens));
        Assert.Equal(1, r.Subagents.Requests);
        Assert.Equal((30L, 3L), (r.Compaction!.InputTokens, r.Compaction.NanoAiu));
        Assert.Equal((1L, 400L, 40L, 3L), (r.Unattributed!.Requests, r.Unattributed.InputTokens, r.Unattributed.OutputTokens, r.Unattributed.NanoAiu));
        Assert.Equal((4L, 780L, 20L), (r.Total!.Requests, r.Total.InputTokens, r.Total.NanoAiu));
        Assert.Equal(3.0, r.Total.Credits);
        Assert.Equal(new[] { 0L, 1L }, r.ByTurn!.Select(t => (long)t.TurnIndex!).Order());
        Assert.Equal(350, r.ByTurn!.Sum(t => t.Totals.InputTokens));

        var top = store.UsageTop(null, null, "tokens", null).Sessions.Single();
        Assert.Equal((780L, 76L), (top.InputTokens, top.OutputTokens));
        var breakdown = store.UsageBreakdown(null, null, null, null, null, null);
        Assert.Equal((20L, 1L), (breakdown.Total!.NanoAiu, breakdown.Total.Chats));
        var stats = store.Stats();
        Assert.Equal((1, 780L), (stats.Usage!.SessionsWithUsage, stats.Usage.Total.InputTokens));
        var activity = store.Activity(null, null, null);
        Assert.Equal(3, activity.Days.Sum(d => d.Requests ?? 0));
        Assert.Equal(30, activity.Compaction!.InputTokens);
    }

    [Fact]
    public void A_log_with_totals_but_no_records_adds_only_unattributed_figures()
    {
        using var fx = new FixtureStore(10);
        AddLog(fx, Folder, User("one"), Shutdown(2, 100, 10, 9));

        var r = new ChatStore(fx.Paths).Usage(Folder, byTurn: false);

        Assert.True(r.Recorded);
        Assert.Equal((2L, 9L), (r.Total!.Requests, r.Total.NanoAiu));
        Assert.Null(r.Total.Credits);
        Assert.Equal(100, r.Unattributed!.InputTokens);

        var dated = new ChatStore(fx.Paths).UsageBreakdown("2000-01-01", null, null, null, null, null);
        Assert.Equal(0, dated.Total!.NanoAiu);
        Assert.Contains("not unattributed usage", dated.Note);
    }

    [Theory]
    [InlineData(8, true)]
    [InlineData(10, true)]
    [InlineData(10, false)]
    public void Log_requests_carry_their_categories_into_the_breakdown(int version, bool withTable)
    {
        using var fx = new FixtureStore(version);
        if (withTable) fx.AddUsageTable();
        string Categorised(long input, string? effort, string initiator, string finish, bool filtered) => Event("session.usage_record",
            new { usage = new { model = "m", inputTokens = input, outputTokens = 1, reasoningEffort = effort, initiator, finishReason = finish, contentFilterTriggered = filtered } });
        AddLog(fx, Folder, User("one"), Categorised(10, "high", "user", "stop", false), Categorised(20, null, "sub-agent", "not a short token", true),
            Request(40, 1, 0));
        var store = new ChatStore(fx.Paths);

        var effort = store.UsageBreakdown(null, null, null, null, "effort", null);
        Assert.Equal(new[] { "high", "unknown" }, effort.Rows.Select(x => x.Effort).Order());
        Assert.Equal(1, effort.Total!.ContentFiltered);
        Assert.Equal(new[] { "sub-agent", "unknown", "user" }, store.UsageBreakdown(null, null, null, null, "initiator", null).Rows.Select(x => x.Initiator).Order());
        var finish = store.UsageBreakdown(null, null, null, null, "finish_reason", null);
        Assert.Equal(new[] { "other", "stop", "unknown" }, finish.Rows.Select(x => x.FinishReason).Order());
        Assert.Null(finish.Rows.Single(x => x.FinishReason == "unknown").ContentFiltered); // the log did not record the flag
    }

    [Fact]
    public void Database_only_figures_are_unchanged_by_other_folder_chats()
    {
        using var fx = new FixtureStore(10);
        fx.AddSession(Indexed);
        fx.AddUsageTable();
        fx.AddUsage(Indexed, 0, "m", 100, 10, nanoAiu: 5);
        var before = new ChatStore(fx.Paths).Usage(Indexed, byTurn: true);
        AddLog(fx, Folder, User("one"), Request(1, 1, 1));

        var after = new ChatStore(fx.Paths).Usage(Indexed, byTurn: true);

        Assert.Equal(before.Total, after.Total);
        Assert.Equal((null, Caps.Coverage), (after.Source, after.Coverage));
    }

    [Fact]
    public void Files_come_from_successful_edit_tools_as_paths_only()
    {
        using var fx = new FixtureStore(10);
        var events = new List<string> { User("one") };
        events.AddRange(Tool("1", "create_file", new { filePath = @"src\new.cs", content = "SECRET CONTENT" }));
        events.AddRange(Tool("2", "multi_replace_string_in_file", new { replacements = new[] { new { filePath = @"src\a.cs", newString = "SECRET" } } }));
        events.AddRange(Tool("3", "vs_apply_patch", "*** Begin Patch\n*** Update File: src\\b.cs\n+SECRET\n*** End Patch"));
        events.AddRange(Tool("4", "create_file", new { filePath = @"src\failed.cs" }, success: false));
        events.AddRange(Tool("5", "get_file", new { filePath = @"src\read.cs" }));
        AddLog(fx, Folder, events.ToArray());
        var store = new ChatStore(fx.Paths);

        var r = store.Files(Folder, null);

        Assert.Equal(new[] { @"src\a.cs", @"src\b.cs", @"src\new.cs" }, r.Files.Select(f => f.FilePath).Order());
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(r.Files));
        Assert.Contains("edit tools only", r.Note);
        Assert.Equal(Folder, store.FilesByPath("new.cs", null).Sessions.Single().SessionId);
    }
}
