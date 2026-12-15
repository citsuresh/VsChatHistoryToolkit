using System.Text.Json;
using VsChatHistoryToolkit;
using VsChatHistoryToolkit.Cli;

namespace VsChatHistoryToolkit.Tests;

public class CliTests
{
    private const string A = "11111111-1111-1111-1111-111111111111";

    private static (int Exit, string Out, string Err) Run(FixtureStore fx, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = CliRunner.Run(args, o, e, new CliEnvironment(fx.Root, fx.LogDir, () => FixtureStore.Now));
        return (exit, o.ToString().TrimEnd(), e.ToString().TrimEnd());
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    [Fact]
    public void Schema_diagnostic_is_metadata_only_bounded_and_works_on_an_unknown_version()
    {
        using var fx = new FixtureStore(schemaVersion: 11);
        fx.AddSession(A, summary: null, repo: null, cwd: null, branch: null);
        fx.Exec("CREATE TABLE unrelated(secret TEXT)");
        var before = File.ReadAllBytes(fx.DbPath);

        var (exit, output, error) = Run(fx, "schema");

        Assert.Equal(0, exit);
        Assert.Empty(error);
        Assert.Equal(before, File.ReadAllBytes(fx.DbPath));
        Assert.DoesNotContain(A, output);
        Assert.DoesNotContain("unrelated", output);
        var result = Json(output);
        Assert.Equal(11, result.GetProperty("schema_version").GetInt64());
        Assert.Equal(8, result.GetProperty("tables").GetArrayLength());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.Contains("schema: 11", Run(fx, "schema", "--text").Out);
        Assert.Equal(1, Run(fx, "schema", "extra").Exit);
        Assert.Equal(3, Run(fx, "stats").Exit);
    }

    [Fact]
    public void Schema10_numeric_breakdown_contract_and_incomplete_counter_error()
    {
        using var fx = new FixtureStore(schemaVersion: 10);
        fx.AddSession(A, summary: null, repo: null, cwd: null, branch: null);
        fx.AddUsageTable();
        fx.AddUsage(A, 4, "1", 10, 2, nanoAiu: 5, multiplier: 0.33);
        fx.AddUsage(A, 8, "1", 20, 3, nanoAiu: 7, multiplier: 1);

        var (exit, output, _) = Run(fx, "usage-breakdown", "--group-by", "day");
        Assert.Equal(0, exit);
        var total = Json(output).GetProperty("total");
        Assert.Equal(2, total.GetProperty("requests").GetInt64());
        Assert.Equal(30, total.GetProperty("input_tokens").GetInt64());
        Assert.Equal(12, total.GetProperty("nano_aiu").GetInt64());
        Assert.Equal(1.33, total.GetProperty("credits").GetDouble());
        Assert.DoesNotContain(A, output);

        // Partial policy: a NULL counter is never summed as zero; the sum covers only requests that have it and is flagged.
        fx.Exec("UPDATE assistant_usage_events SET input_tokens=NULL WHERE turn_index=8");
        var partial = Run(fx, "usage-breakdown", "--group-by", "day");
        Assert.Equal(0, partial.Exit);
        var partialTotal = Json(partial.Out).GetProperty("total");
        Assert.Equal(2, partialTotal.GetProperty("requests").GetInt64());
        Assert.Equal(10, partialTotal.GetProperty("input_tokens").GetInt64());
        Assert.Equal(5, partialTotal.GetProperty("output_tokens").GetInt64());
        Assert.Equal(1, partialTotal.GetProperty("incomplete_requests").GetInt64());
        Assert.Contains("lack an input or output token counter", Json(partial.Out).GetProperty("note").GetString());
        Assert.Contains("1 incomplete", Run(fx, "usage-breakdown", "--group-by", "day", "--text").Out);

        // No request has the counter: unavailable (null), never 0.
        fx.Exec("UPDATE assistant_usage_events SET input_tokens=NULL");
        var none = Json(Run(fx, "usage-breakdown", "--group-by", "day").Out).GetProperty("total");
        Assert.False(none.TryGetProperty("input_tokens", out _)); // null properties are omitted by the contract
        Assert.Equal(2, none.GetProperty("incomplete_requests").GetInt64());
        Assert.Contains("in unavailable", Run(fx, "usage-breakdown", "--group-by", "day", "--text").Out);
        Assert.DoesNotContain(A, partial.Out);
    }

    [Theory]
    [InlineData("model", "opus")]
    [InlineData("group-by", "day")]
    public void Breakdown_only_options_are_usage_errors_on_other_commands(string option, string value)
    {
        using var fx = new FixtureStore();
        foreach (var command in new[]
        {
            "search", "sessions", "show", "turns", "checkpoints", "usage", "usage-top", "events",
            "activity", "rollup", "files", "stats", "doctor", "rename", "undo-rename",
        })
        {
            foreach (var args in new[]
            {
                new[] { command, "--" + option, value },
                new[] { "--" + option, value, command },
                new[] { command, "--" + option + "=" + value },
            })
            {
                var (exit, output, _) = Run(fx, args);
                Assert.Equal(ExitCodes.Usage, exit);
                var error = Json(output).GetProperty("error");
                Assert.Equal("usage", error.GetProperty("code").GetString());
                Assert.Contains("only supported by usage-breakdown", error.GetProperty("message").GetString());
            }
        }
    }

    [Theory]
    [InlineData("model", "opus")]
    [InlineData("group-by", "day")]
    public void Breakdown_options_still_parse_before_or_after_their_command(string option, string value)
    {
        foreach (var args in new[]
        {
            new[] { "usage-breakdown", "--" + option, value },
            new[] { "--" + option, value, "usage-breakdown" },
            new[] { "usage-breakdown", "--" + option + "=" + value },
        })
        {
            var parsed = ParsedArgs.Parse(args);
            Assert.Equal("usage-breakdown", parsed.Command);
            Assert.Equal(value, parsed.Option(option));
        }
    }

    [Fact]
    public void Every_json_result_carries_coverage_and_truncated()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        fx.AddCheckpoint(A, 1, "cp");

        foreach (var args in new[]
        {
            new[] { "search", "hello" },
            new[] { "sessions" },
            new[] { "show", A },
            new[] { "turns", A },
            new[] { "checkpoints", A },
            new[] { "files", A },
            new[] { "files", "--path", "repo" },
            new[] { "usage-top" },
            new[] { "usage-breakdown" },
            new[] { "doctor" },
            new[] { "events", A },
            new[] { "activity" },
            new[] { "stats" },
        })
        {
            var (exit, output, _) = Run(fx, args);
            Assert.Equal(0, exit);
            var json = Json(output);
            Assert.True(json.GetProperty("ok").GetBoolean());
            Assert.Equal("session-store.db only", json.GetProperty("coverage").GetString());
            Assert.Equal(JsonValueKind.False, json.GetProperty("truncated").ValueKind);
            Assert.Equal(args[0], json.GetProperty("command").GetString());
        }
    }

    [Fact]
    public void Search_json_shape()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);

        var json = Json(Run(fx, "search", "hello").Out);

        var hit = json.GetProperty("hits")[0];
        Assert.Equal(A, hit.GetProperty("session_id").GetString());
        Assert.Equal("turn", hit.GetProperty("source_type").GetString());
        Assert.True(hit.TryGetProperty("snippet", out _));
        Assert.Equal(1, json.GetProperty("count").GetInt32());
    }

    [Fact]
    public void Text_mode_neutralises_escape_sequences_and_fake_lines_from_chat_text()
    {
        using var fx = new FixtureStore();
        fx.AddSession(A, summary: "title \u001b[31mred\u001b[0m");
        fx.AddTurn(A, 0, "hello\u001b]0;pwned\u0007 \u009b2J\r\nFAKE LINE: ok\rOVERWRITE", "reply \u202Ereversed", "2026-01-05T10:00:00.000Z");

        foreach (var args in new[] { new[] { "turns", A, "--text" }, new[] { "sessions", "--text" }, new[] { "search", "hello", "--text" } })
        {
            var (exit, output, _) = Run(fx, args);

            Assert.Equal(0, exit);
            Assert.DoesNotContain('\u001b', output);
            Assert.DoesNotContain('\u0007', output);
            Assert.DoesNotContain('\u009b', output);
            Assert.DoesNotContain('\u202E', output);
            Assert.DoesNotContain('\r' , output.Replace("\r\n", "\n"));
            Assert.DoesNotContain(output.Split('\n'), l => l.TrimStart().StartsWith("FAKE LINE", StringComparison.Ordinal));
        }

        // JSON output is unaffected: the text is escaped by the serializer and round-trips.
        var json = Json(Run(fx, "turns", A).Out);
        Assert.Contains("\u001b", json.GetProperty("turns")[0].GetProperty("user_message").GetString());
    }

    [Fact]
    public void Text_mode_errors_are_cleaned_too()
    {
        using var fx = new FixtureStore();
        var esc = ((char)0x1B).ToString();
        var o = new StringWriter();
        var e = new StringWriter();

        var exit = CliRunner.Run(new[] { "stats", "--text", "--root", @"C:\no-such" + esc + "[31mstore" + "\nFAKE: line" }, o, e,
            new CliEnvironment(null, fx.LogDir, () => FixtureStore.Now));

        Assert.Equal(3, exit);
        var err = e.ToString();
        Assert.False(err.Contains(esc, StringComparison.Ordinal), "escape character reached stderr");
        Assert.DoesNotContain(err.Split('\n'), l => l.TrimStart().StartsWith("FAKE", StringComparison.Ordinal));
        Assert.Contains("no-such", err);
    }

    [Fact]
    public void Text_mode_prints_coverage_line()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        var (exit, output, _) = Run(fx, "sessions", "--text");
        Assert.Equal(0, exit);
        Assert.Contains("coverage: session-store.db only", output);
    }

    [Theory]
    [InlineData(1, new[] { "bogus" })]
    [InlineData(1, new[] { "search" })]
    [InlineData(1, new[] { "show" })]
    [InlineData(1, new[] { "sessions", "--limit", "abc" })]
    [InlineData(1, new[] { "sessions", "--nope" })]
    [InlineData(1, new[] { "turns", "11111111-1111-1111-1111-111111111111", "--range", "5" })]
    [InlineData(1, new[] { "rename", "11111111-1111-1111-1111-111111111111" })]
    [InlineData(1, new[] { "rename", "11111111-1111-1111-1111-111111111111", "   " })]
    [InlineData(2, new[] { "show", "99999999-9999-9999-9999-999999999999" })]
    [InlineData(2, new[] { "undo-rename", "99999999-9999-9999-9999-999999999999" })]
    public void Errors_use_stable_exit_codes_and_json_errors(int expectedExit, string[] args)
    {
        using var fx = new FixtureStore();
        var (exit, output, _) = Run(fx, args);
        Assert.Equal(expectedExit, exit);
        var json = Json(output);
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.Equal("session-store.db only", json.GetProperty("coverage").GetString());
        Assert.False(string.IsNullOrEmpty(json.GetProperty("error").GetProperty("code").GetString()));
    }

    [Fact]
    public void Schema_mismatch_exit_code_3_and_names_version()
    {
        using var fx = new FixtureStore(schemaVersion: 6);
        var (exit, output, _) = Run(fx, "stats");
        Assert.Equal(3, exit);
        Assert.Equal("schema_mismatch", Json(output).GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("6", output);
    }

    [Fact]
    public void Text_mode_errors_go_to_stderr()
    {
        using var fx = new FixtureStore();
        var (exit, output, err) = Run(fx, "show", "99999999-9999-9999-9999-999999999999", "--text");
        Assert.Equal(2, exit);
        Assert.Equal("", output);
        Assert.Contains("not_found", err);
    }

    [Fact]
    public void Rename_active_session_exits_4_and_force_succeeds()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        File.SetLastWriteTimeUtc(fx.YamlPath(A), FixtureStore.Now.UtcDateTime.AddMinutes(-1));

        Assert.Equal(4, Run(fx, "rename", A, "New name").Exit);

        var (exit, output, _) = Run(fx, "rename", A, "New name", "--force");
        Assert.Equal(0, exit);
        var json = Json(output);
        Assert.True(json.GetProperty("applied").GetBoolean());
        Assert.True(json.GetProperty("forced").GetBoolean());
        Assert.Equal(SessionRenamer.RestartNote, json.GetProperty("note").GetString());
    }

    [Fact]
    public void Rename_text_output_ends_with_restart_note_and_undo_works()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        var original = File.ReadAllBytes(fx.YamlPath(A));

        var (exit, output, _) = Run(fx, "rename", A, "Title with: colon", "--text");
        Assert.Equal(0, exit);
        Assert.EndsWith(SessionRenamer.RestartNote, output);

        var undo = Run(fx, "undo-rename", A, "--text");
        Assert.Equal(0, undo.Exit);
        Assert.EndsWith(SessionRenamer.RestartNote, undo.Out);
        Assert.Equal(original, File.ReadAllBytes(fx.YamlPath(A)));
    }

    [Fact]
    public void Rename_dry_run_reports_plan()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        var json = Json(Run(fx, "rename", A, "Planned", "--dry-run").Out);
        Assert.True(json.GetProperty("dry_run").GetBoolean());
        Assert.False(json.GetProperty("applied").GetBoolean());
        Assert.Equal("Planned", json.GetProperty("new_title").GetString());
    }

    [Fact]
    public void Title_starting_with_dashes_needs_double_dash_separator()
    {
        using var fx = new FixtureStore();
        fx.AddIdleSession(A);
        Assert.Equal(1, Run(fx, "rename", A, "--bad title").Exit);
        Assert.Equal(0, Run(fx, "rename", A, "--dry-run", "--", "--bad title").Exit);
    }

    [Fact]
    public void Help_exits_zero()
    {
        using var fx = new FixtureStore();
        var (exit, output, _) = Run(fx, "--help");
        Assert.Equal(0, exit);
        Assert.Contains("chathistory", output);
        Assert.Contains("events <id>", output);
        Assert.Contains("activity [--from DATE]", output);
    }
}
