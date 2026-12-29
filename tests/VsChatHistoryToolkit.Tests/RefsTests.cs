using System.Text.Json;
using VsChatHistoryToolkit;

namespace VsChatHistoryToolkit.Tests;

public sealed class RefsTests
{
    private const string A = "22222222-2222-2222-2222-222222222222";
    private const string B = "33333333-3333-3333-3333-333333333333";
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    private static string Event(string type, object data) =>
        JsonSerializer.Serialize(new { type, timestamp = "2026-02-01T10:00:00.000Z", data });

    private static FixtureStore Store()
    {
        var fx = new FixtureStore(10);
        fx.WriteYaml(A, FixtureStore.SampleYaml(A, "First chat"));
        fx.WriteEvents(A, new[]
        {
            Event("session.start", new { context = new { headCommit = Head, branch = "feature/x", baseCommit = "ffffffffffffffffffffffffffffffffffffffff" } }),
            Event("tool.execution_start", new { toolName = "t", arguments = new { workItemId = 42, secret = "do-not-return" } }),
        });
        fx.WriteYaml(B, FixtureStore.SampleYaml(B, "Second chat"));
        fx.WriteEvents(B, new[] { Event("session.context_changed", new { headCommit = "abcdefabcdefabcdefabcdefabcdefabcdefabcd", branch = "main" }) });
        return fx;
    }

    [Fact]
    public void One_chat_lists_its_branches_head_commits_and_work_items_only()
    {
        using var fx = Store();

        var r = new ChatStore(fx.Paths).Refs(A);

        Assert.Equal(new[] { "feature/x" }, r.Branches);
        Assert.Equal(new[] { Head }, r.Commits);
        Assert.Equal(new[] { 42L }, r.WorkItems);
        Assert.DoesNotContain("do-not-return", JsonOut.Serialize(r));
    }

    [Fact]
    public void Chats_are_found_by_commit_prefix_or_work_item()
    {
        using var fx = Store();
        var store = new ChatStore(fx.Paths);

        Assert.Equal(A, Assert.Single(store.FindByRef("0123456", null, null).Sessions).SessionId);
        Assert.Equal(A, Assert.Single(store.FindByRef(null, 42, null).Sessions).SessionId);
        Assert.Equal(B, Assert.Single(store.FindByRef("ABCDEFA", null, null).Sessions).SessionId);
        Assert.Empty(store.FindByRef("fffffff", null, null).Sessions); // the base commit is not what the chat worked on
    }

    [Theory]
    [InlineData("abc", null)]
    [InlineData("not-hex-at-all", null)]
    [InlineData(null, 0L)]
    [InlineData(null, null)]
    [InlineData("0123456", 42L)]
    public void Bad_arguments_are_usage_errors(string? commit, long? workItem)
    {
        using var fx = Store();
        Assert.Equal(ErrorKind.Usage, Assert.Throws<ToolkitException>(() => new ChatStore(fx.Paths).FindByRef(commit, workItem, null)).Kind);
    }
}
