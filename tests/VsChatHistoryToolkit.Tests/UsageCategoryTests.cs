using VsChatHistoryToolkit;

namespace VsChatHistoryToolkit.Tests;

public class UsageCategoryTests
{
    private const string A = "11111111-1111-1111-1111-111111111111";

    private static FixtureStore Store(int version)
    {
        var fx = new FixtureStore(schemaVersion: version);
        fx.AddSession(A, summary: null, repo: null, cwd: null, branch: null);
        fx.AddUsageTable();
        fx.AddUsage(A, 1, "1", 10, 1);
        fx.AddUsage(A, 2, "1", 20, 2);
        fx.AddUsage(A, 3, "1", 40, 4);
        return fx;
    }

    [Fact]
    public void Categories_group_with_unknown_and_other_labels_and_count_content_filtered()
    {
        using var fx = Store(10);
        fx.Exec("UPDATE assistant_usage_events SET reasoning_effort='high', initiator='user', finish_reason='stop', content_filter_triggered=0 WHERE turn_index=1");
        fx.Exec("UPDATE assistant_usage_events SET reasoning_effort='', finish_reason='some free text here', content_filter_triggered=1 WHERE turn_index=2");
        var store = new ChatStore(fx.Paths);

        var effort = store.UsageBreakdown(null, null, null, null, "effort", null);
        Assert.Equal(new[] { "high", "unknown" }, effort.Rows.Select(x => x.Effort).Order());
        Assert.Equal(60, effort.Rows.Single(x => x.Effort == "unknown").InputTokens);
        Assert.All(effort.Rows, x => Assert.Null(x.Model));
        Assert.Equal(1, effort.Total!.ContentFiltered);

        var finish = store.UsageBreakdown(null, null, null, null, "finish_reason", null);
        Assert.Equal(new[] { "other", "stop", "unknown" }, finish.Rows.Select(x => x.FinishReason).Order());
        var json = JsonOut.Serialize(finish);
        Assert.DoesNotContain("free text", json);
        Assert.Equal(1, finish.Rows.Single(x => x.FinishReason == "other").ContentFiltered);
        Assert.Null(finish.Rows.Single(x => x.FinishReason == "unknown").ContentFiltered); // no value recorded, not zero

        var both = store.UsageBreakdown(null, null, null, null, "initiator,model", null);
        Assert.Equal(new[] { "initiator", "model" }, both.GroupBy.Order());
        Assert.Equal(3, both.Rows.Sum(x => x.Requests));
    }

    [Theory]
    [InlineData(8)]
    [InlineData(10)]
    public void Missing_or_empty_category_data_is_unknown_and_the_filter_count_is_omitted(int version)
    {
        using var fx = Store(version);

        var result = new ChatStore(fx.Paths).UsageBreakdown(null, null, null, null, "effort,initiator,finish_reason", null);

        var row = Assert.Single(result.Rows);
        Assert.Equal(("unknown", "unknown", "unknown"), (row.Effort, row.Initiator, row.FinishReason));
        Assert.Null(result.Total!.ContentFiltered);
        Assert.DoesNotContain("content_filtered", JsonOut.Serialize(result));
    }
}
