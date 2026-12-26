using System.Text.Json;
using VsChatHistoryToolkit;

namespace VsChatHistoryToolkit.Tests;

/// <summary>Chats that exist only in session-state folders, and merging them with the database. Synthetic data only.</summary>
public sealed class FolderChatTests
{
    private const string Indexed = "11111111-1111-1111-1111-111111111111";
    private const string Folder = "22222222-2222-2222-2222-222222222222";
    private const string Empty = "33333333-3333-3333-3333-333333333333";

    private static string User(string text, string time = "2026-02-01T10:00:00.000Z", string? agent = null) =>
        Event("user.message", time, text, agent);

    private static string Reply(string text, string? agent = null) => Event("assistant.message", "2026-02-01T10:00:01.000Z", text, agent);

    private static string Event(string type, string time, string content, string? agent)
    {
        var o = new Dictionary<string, object> { ["type"] = type, ["timestamp"] = time, ["data"] = new { content } };
        if (agent is not null) o["agentId"] = agent;
        return JsonSerializer.Serialize(o);
    }

    private static void AddFolderChat(FixtureStore fx, string id = Folder, string? name = "Folder chat", params string[] events)
    {
        fx.WriteYaml(id, FixtureStore.SampleYaml(id, name));
        fx.WriteEvents(id, events.Length > 0 ? events : new[]
        {
            """{"type":"session.start","data":{}}""",
            User("tell me about zebras"),
            Reply("thinking about it"),
            Reply("subagent aardvark", agent: "a1"),
            Reply("zebras have stripes"),
            """{"type":"something.new","data":null}""",
            User("internal agent prompt", agent: "a1"),
            User("and giraffes", "2026-02-02T10:00:00.000Z"),
            Reply("they are tall"),
            """{"type":"assistant.message","data":{"content":"half wri""",
        });
    }

    [Fact]
    public void Sessions_merges_folder_only_chats_with_database_rows()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        AddFolderChat(fx);
        fx.WriteYaml(Empty, FixtureStore.SampleYaml(Empty, null));
        Directory.CreateDirectory(Path.Combine(fx.SessionStateDir, "files"));
        Directory.CreateDirectory(Path.Combine(fx.SessionStateDir, ".session-operation-locks"));

        var r = new ChatStore(fx.Paths).Sessions(new(null, null, null, null, null, null));

        Assert.Equal(new[] { Folder, Indexed, Empty }.Order(), r.Sessions.Select(s => s.Id).Order());
        Assert.Equal(Folder, r.Sessions[0].Id);
        Assert.Equal((2, "folder", "Folder chat", "2026-02-02T10:00:00.000Z"),
            (r.Sessions[0].TurnCount, r.Sessions[0].Source, r.Sessions[0].Title, r.Sessions[0].End));
        Assert.Equal("db", r.Sessions.Single(s => s.Id == Indexed).Source);
        Assert.Equal(Caps.FolderCoverage, r.Coverage);
    }

    [Fact]
    public void Sessions_filters_folder_chats_and_titles_them_from_the_first_message()
    {
        using var fx = new FixtureStore(10);
        AddFolderChat(fx, name: null);
        var store = new ChatStore(fx.Paths);

        var hit = store.Sessions(new("ORG/rep", null, null, "2026-02-02", "2026-02-02", null));

        Assert.Equal(("tell me about zebras", "first_message"), (hit.Sessions.Single().Title, hit.Sessions.Single().TitleSource));
        Assert.Empty(store.Sessions(new("other", null, null, null, null, null)).Sessions);
        Assert.Empty(store.Sessions(new(null, null, null, "2026-03-01", null, null)).Sessions);
        Assert.Empty(store.Sessions(new(null, null, null, null, "2026-02-01", null)).Sessions);
    }

    [Fact]
    public void Turns_and_show_read_a_folder_only_chat_without_subagent_messages()
    {
        using var fx = new FixtureStore(10);
        AddFolderChat(fx);
        var store = new ChatStore(fx.Paths);

        var turns = store.Turns(Folder, null, null, null);
        var show = store.Show(Folder);

        Assert.Equal(2, turns.TotalTurns);
        Assert.Equal(new[] { "zebras have stripes", "they are tall" }, turns.Turns.Select(t => t.AssistantResponse));
        Assert.Equal("folder", turns.Source);
        Assert.Equal((2, "folder", "Folder chat"), (show.Session.TurnCount, show.Session.Source, show.Session.Title));
    }

    [Fact]
    public void A_database_row_with_fewer_turns_than_the_log_is_read_from_the_log()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        fx.WriteEvents(Indexed, new[] { User("hello"), Reply("hi there"), User("later question about walruses"), Reply("answer") }, old: false);
        var store = new ChatStore(fx.Paths);

        var turns = store.Turns(Indexed, 1, null, null);
        var hit = Assert.Single(store.Search("walruses", null).Hits);

        Assert.Equal((2, "later question about walruses", "both"), (turns.TotalTurns, turns.Turns.Single().UserMessage, turns.Source));
        Assert.Equal((1, "folder"), (hit.TurnIndex, hit.Source));
        Assert.Equal(2, store.Show(Indexed).Session.TurnCount);
    }

    [Fact]
    public void Search_matches_whole_words_in_every_main_agent_message()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        AddFolderChat(fx);
        var store = new ChatStore(fx.Paths);

        var r = store.Search("THINKING about", null);

        var hit = Assert.Single(r.Hits);
        Assert.Equal((Folder, "turn", "0"), (hit.SessionId, hit.SourceType, hit.SourceId));
        Assert.Contains("[thinking]", hit.Snippet);
        Assert.Empty(store.Search("zebra", null).Hits);
        Assert.Empty(store.Search("aardvark", null).Hits);
    }

    [Fact]
    public void Search_stops_at_the_time_budget_and_says_what_it_skipped()
    {
        using var fx = new FixtureStore(10);
        AddFolderChat(fx);
        var now = FixtureStore.Now;

        var r = new ChatStore(fx.Paths, () => now = now.AddSeconds(Caps.FolderScanMaxSeconds)).Search("zebras", null);

        Assert.True(r.Truncated);
        Assert.Equal(1, r.ChatsSkipped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_or_unsupported_database_falls_back_to_folders(bool unsupported)
    {
        using var fx = unsupported ? new FixtureStore(99) : new FixtureStore(createDb: false);
        AddFolderChat(fx);
        var store = new ChatStore(fx.Paths);

        var r = store.Sessions(new(null, null, null, null, null, null));

        Assert.Equal(Folder, r.Sessions.Single().Id);
        Assert.Contains("session-store.db was not read", r.Warning);
        Assert.Single(store.Search("giraffes", null).Hits);
        Assert.Equal(1, store.Doctor().UnindexedChats);
    }

    [Fact]
    public void Oversized_lines_and_unrecognised_logs_are_reported()
    {
        using var fx = new FixtureStore(10);
        AddFolderChat(fx, events: new[] { User("short one"), User(new string('x', Caps.SessionLogMaxLineBytes)) });
        AddFolderChat(fx, Empty, events: new[] { "not an event log" });
        var store = new ChatStore(fx.Paths);

        var big = store.Turns(Folder, null, null, null);

        Assert.True(big.Truncated);
        Assert.Equal(1, big.TotalTurns);
        Assert.NotNull(store.Turns(Empty, null, null, null).Warning);
    }

    [Fact]
    public void Checkpoints_come_from_the_folder_with_titles_from_the_index()
    {
        using var fx = new FixtureStore(10);
        AddFolderChat(fx);
        var dir = Directory.CreateDirectory(Path.Combine(fx.SessionDir(Folder), "checkpoints")).FullName;
        File.WriteAllText(Path.Combine(dir, "index.md"), "| # | Title | File |\n|---|---|---|\n| 1 | First step | 001-first-step.md |\n");
        File.WriteAllText(Path.Combine(dir, "001-first-step.md"), "<overview>\nabout narwhals\n</overview>\n<next_steps>\nswim\n</next_steps>\n");
        var store = new ChatStore(fx.Paths);

        var brief = store.Checkpoints(Folder, full: false).Checkpoints.Single();
        var full = store.Checkpoints(Folder, full: true).Checkpoints.Single();

        Assert.Equal((1, "First step", "about narwhals", null), (brief.Number, brief.Title, brief.Overview, brief.NextSteps));
        Assert.Equal("swim", full.NextSteps);
        Assert.Equal("First step", store.Show(Folder).Checkpoints.Single().Title);
        Assert.Equal("checkpoint", store.Search("narwhals", null).Hits.Single().SourceType);
    }

    [Fact]
    public void Rollup_includes_folder_only_chats()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        AddFolderChat(fx);

        var r = new ChatStore(fx.Paths).Rollup(null, null, null);

        Assert.Equal((2L, Caps.FolderCoverage), ((long)r.ChatsConsidered, r.Coverage));
        Assert.Contains(r.EventCounts, e => e.Type == "something.new");
    }

    [Fact]
    public void A_turn_added_seconds_after_the_last_stored_turn_is_read_from_the_log()
    {
        using var fx = new FixtureStore(10);
        var stored = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        fx.AddSession(Indexed);
        fx.AddTurn(Indexed, 0, "hello", "hi there", "2026-10-01T12:00:00.000Z");
        fx.WriteEvents(Indexed, new[] { User("hello"), Reply("hi there"), User("quick follow up about otters") }, old: false);
        File.SetLastWriteTimeUtc(fx.EventsPath(Indexed), stored.AddSeconds(20));
        var store = new ChatStore(fx.Paths);

        Assert.Equal(2, store.Turns(Indexed, null, null, null).TotalTurns);
        Assert.Equal(2, store.Show(Indexed).Session.TurnCount);
        Assert.Equal(1, Assert.Single(store.Search("otters", null).Hits).TurnIndex);
    }

    [Fact]
    public void Search_finds_checkpoint_files_the_database_does_not_have()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        fx.AddCheckpoint(Indexed, 1, "First step", "about pelicans");
        var dir = Directory.CreateDirectory(Path.Combine(fx.SessionDir(Indexed), "checkpoints")).FullName;
        File.WriteAllText(Path.Combine(dir, "001-first-step.md"), "<overview>\nabout pelicans\n</overview>\n");
        File.WriteAllText(Path.Combine(dir, "002-later-step.md"), "<overview>\nabout puffins\n</overview>\n");
        var store = new ChatStore(fx.Paths);

        var later = Assert.Single(store.Search("puffins", null).Hits);
        var earlier = Assert.Single(store.Search("pelicans", null).Hits);

        Assert.Equal(("checkpoint", "2", "folder"), (later.SourceType, later.SourceId, later.Source));
        Assert.Null(earlier.Source);
    }

    [Fact]
    public void Stats_and_usage_include_folder_only_chats()
    {
        using var fx = new FixtureStore(10);
        fx.AddIdleSession(Indexed);
        AddFolderChat(fx);
        var stdout = new StringWriter();

        var exit = Cli.CliRunner.Run(new[] { "stats" }, stdout, new StringWriter(), new(fx.Root, fx.LogDir));
        var usage = new ChatStore(fx.Paths).Usage(Folder, false);

        Assert.Equal(0, exit);
        var root = JsonDocument.Parse(stdout.ToString()).RootElement;
        Assert.Equal(2, root.GetProperty("total_sessions").GetInt32());
        Assert.Equal(Caps.FolderCoverage, root.GetProperty("coverage").GetString());
        Assert.False(usage.Recorded);
    }
}
