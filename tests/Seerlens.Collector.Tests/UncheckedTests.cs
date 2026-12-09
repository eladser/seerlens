using System.Net.Http.Json;
using System.Text.Json;
using Seerlens.Collector;

namespace Seerlens.Collector.Tests;

public class UncheckedTests : IClassFixture<ClaudeCodeTests.Factory>
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly HttpClient _c;

    public UncheckedTests(ClaudeCodeTests.Factory f) => _c = f.CreateClient();

    static SpanRow Tool(string name, long at, string? input) =>
        new($"t{at}", null, name, "tool", at, 1, null, null, null, null, input, null, null);

    static SpanRow Llm(long at, string? output) =>
        new($"l{at}", null, "chat", "llm", at, 1, "m", null, null, null, "q", output, null);

    [Fact]
    public void Edit_with_no_check_is_flagged()
    {
        var u = Unchecked.Of([Tool("Edit", 1, "C:/repo/src/a.ts"), Tool("Write", 2, "C:/repo/src/b.ts"), Tool("Edit", 3, "C:/repo/src/a.ts")]);
        Assert.NotNull(u);
        Assert.Equal(["C:/repo/src/a.ts", "C:/repo/src/b.ts"], u.Files);
        Assert.Null(u.LastCheck);
        Assert.Null(u.Claim);
    }

    [Fact]
    public void Edit_then_test_run_is_clean()
    {
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "src/a.ts"), Tool("Bash", 2, "npm test")]));
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "src/a.ts"), Tool("Bash", 2, "cd ~/work/invoices && npm test 2>&1 | grep -E \"pass|fail\"")]));
    }

    [Fact]
    public void Edit_after_the_last_check_is_flagged_with_that_check()
    {
        var u = Unchecked.Of([
            Tool("Edit", 1, "a.py"),
            Tool("Bash", 2, "pytest -q"),
            Tool("Edit", 3, "b.py"),
            Tool("Bash", 4, "ls"),
        ]);
        Assert.NotNull(u);
        Assert.Equal(["b.py"], u.Files);
        Assert.Equal("pytest -q", u.LastCheck);
    }

    [Fact]
    public void Spans_are_taken_in_start_order()
    {
        Assert.Null(Unchecked.Of([Tool("Bash", 5, "go test ./..."), Tool("Edit", 1, "main.go")]));
        Assert.NotNull(Unchecked.Of([Tool("Edit", 5, "main.go"), Tool("Bash", 1, "go test ./...")]));
    }

    [Fact]
    public void Text_and_config_edits_are_not_code()
    {
        Assert.Null(Unchecked.Of([
            Tool("Write", 1, "C:/work/hello.txt"),
            Tool("Edit", 2, "README.md"),
            Tool("Edit", 3, "package.json"),
            Tool("Write", 4, null),
            Tool("Read", 5, "src/a.ts"),
        ]));
    }

    [Fact]
    public void Detailed_mode_reads_the_path_and_command_out_of_the_tool_input()
    {
        var u = Unchecked.Of([
            Tool("Write", 1, """{"file_path":"C:\\work\\src\\app.tsx","content":"export {}\n"}"""),
            Tool("NotebookEdit", 2, """{"notebook_path":"C:/work/nb.ipynb","new_source":"x = 1"}"""),
            Tool("Bash", 3, """{"command":"git status","description":"Show status"}"""),
        ]);
        Assert.NotNull(u);
        Assert.Equal([@"C:\work\src\app.tsx", "C:/work/nb.ipynb"], u.Files);

        Assert.Null(Unchecked.Of([
            Tool("Write", 1, """{"file_path":"C:\\work\\src\\app.tsx","content":"export {}\n"}"""),
            Tool("Bash", 2, """{"command":"cd dashboard && npx tsc -b","description":"Type check"}"""),
        ]));
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.rs"), Tool("Bash", 2, """{"command":"git add -A\ncargo test"}""")]));

        // not valid JSON, still read
        Assert.Equal(["C:usersx.ts"], Unchecked.Of([Tool("Edit", 1, """{"file_path":"C:\users\x.ts"}""")])!.Files);
    }

    [Theory]
    [InlineData("npm run build")]
    [InlineData("pnpm --filter web test")]
    [InlineData("yarn lint")]
    [InlineData("npx vitest run src/a.test.ts")]
    [InlineData("python -m pytest tests/")]
    [InlineData("uv run pytest")]
    [InlineData("go vet ./...")]
    [InlineData("cargo clippy --all-targets")]
    [InlineData("dotnet build -c Release")]
    [InlineData("cd build && make")]
    [InlineData("./gradlew test")]
    [InlineData("CI=1 jest --silent")]
    [InlineData("git add -A\ndotnet test tests/App.Tests")]
    [InlineData("timeout 120 dotnet test")]
    [InlineData("bash -c \"npm test\"")]
    [InlineData("cmd /c npm test")]
    [InlineData("powershell -Command \"dotnet test\"")]
    [InlineData("./node_modules/.bin/vitest run")]
    [InlineData(".venv/bin/pytest -x")]
    [InlineData("uv run python -m pytest")]
    [InlineData("npx vite build")]
    [InlineData("msbuild App.sln")]
    [InlineData("cargo nextest run")]
    [InlineData("make test")]
    [InlineData("{ npm test; }")]
    public void Counts_as_a_check(string cmd) =>
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.cs"), Tool("Bash", 2, cmd)]));

    [Theory]
    [InlineData("npm install")]
    [InlineData("git commit -m \"make the tests pass\"")]
    [InlineData("cat jest.config.js")]
    [InlineData("ls build")]
    [InlineData("go run .")]
    [InlineData("dotnet run")]
    [InlineData("make clean")]
    [InlineData("./gradlew run")]
    [InlineData("git commit -m \"faster pager; make it lazy\"")]
    [InlineData("cat <<EOF > notes.md\nmake sure the pager works\nEOF")]
    public void Not_a_check(string cmd) =>
        Assert.NotNull(Unchecked.Of([Tool("Edit", 1, "a.cs"), Tool("Bash", 2, cmd)]));

    [Theory]
    [InlineData("I changed the rounding in invoice.js. All 12 tests pass now.", "All 12 tests pass now.")]
    [InlineData("Done. The total is rounded to cents.", "Done.")]
    [InlineData("**Fixed** the off-by-one in the pager.\n\nLet me know if you want more.", "Fixed the off-by-one in the pager.")]
    [InlineData("The bug is fixed and the build succeeded.", "The bug is fixed and the build succeeded.")]
    [InlineData("I haven't run the tests yet. The tests aren't passing.", null)]
    [InlineData("Here is the new function.", null)]
    [InlineData("I couldn't get the build passing.", null)]
    [InlineData("I haven't verified that the tests pass.", null)]
    public void Claim_is_the_sentence_that_says_done(string text, string? claim)
    {
        var u = Unchecked.Of([Llm(1, "Let me look."), Tool("Edit", 2, "a.js"), Llm(3, text)]);
        Assert.Equal(claim, u!.Claim);
    }

    [Fact]
    public void Claim_comes_from_the_last_model_call_only()
    {
        var u = Unchecked.Of([Llm(1, "Done."), Tool("Edit", 2, "a.js"), Llm(3, null)]);
        Assert.Null(u!.Claim);
    }

    [Fact]
    public async Task Hello_txt_session_stays_clean()
    {
        const string a = "29b35fcc14bfc43fd257c4ea1cb62ef4";
        var d = (await _c.GetFromJsonAsync<TraceDetail>("/api/traces/" + a, Web))!;
        Assert.Contains(d.Spans, s => s.Name == "Write");
        Assert.Null(d.Unchecked);

        var list = (await _c.GetFromJsonAsync<List<TraceSummary>>("/api/traces?limit=100", Web))!;
        Assert.All(list, t => Assert.Equal(0, t.UncheckedEdits));
    }

    [Fact]
    public async Task Edit_followed_by_npm_test_stays_clean()
    {
        var d = (await _c.GetFromJsonAsync<TraceDetail>("/api/traces/a2728a0c231796c076cfb684f467007b", Web))!;
        Assert.Contains(d.Spans, s => s.Name == "Edit");
        Assert.Null(d.Unchecked);
    }

    [Fact]
    public void Same_session_without_the_last_test_run_is_flagged()
    {
        var path = Path.Combine(Path.GetTempPath(), $"seerlens-unchecked-{Guid.NewGuid():N}.db");
        try
        {
            var store = TraceStore.ForFile(path);
            foreach (var f in new[] { "v1_traces-002.json", "v1_traces-003.json", "v1_traces-004.json", "v1_traces-005.json" })
            {
                var req = JsonSerializer.Deserialize<OtlpRequest>(
                    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code", "session-j-sonnet", f)), Web)!;
                var scope = req.ResourceSpans![0].ScopeSpans![0];
                // 005 ends with the npm test run after the two edits
                if (f.EndsWith("005.json"))
                    scope.Spans!.RemoveAll(s => s.Name == "claude_code.tool" && s.Attributes!.Any(a => a.Key == "tool_name" && a.Value?.StringValue == "Bash"));
                foreach (var t in Otlp.ToTraces(req)) store.Add(t);
            }

            var d = store.Get("a2728a0c231796c076cfb684f467007b")!;
            Assert.Equal([@"C:\work\invoices\src\invoice.js"], d.Unchecked!.Files);
            // the sed fix ran the tests too, then came the two Edits
            Assert.StartsWith("sed -i ", d.Unchecked.LastCheck);
            Assert.Contains("&& cd .. && npm test 2>&1", d.Unchecked.LastCheck);
            Assert.Null(d.Unchecked.Claim);
            Assert.Equal(1, d.Trace.UncheckedEdits);
            Assert.Equal(1, store.List().Single().UncheckedEdits);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Failed_or_rejected_edits_dont_count()
    {
        // Claude Code puts the error on a child span of the tool step
        var failed = new SpanRow("x1", "t1", "claude_code.tool.execution", "other", 1, 1, null, null, null, null, null, null, "File has not been read yet");
        var rejected = new SpanRow("x2", "t2", "claude_code.tool.blocked_on_user", "other", 2, 1, null, null, null, null, null, null, "rejected (config)");
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.ts"), failed, Tool("Write", 2, "b.ts"), rejected]));
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.ts") with { Error = "old_string not found" }]));
    }

    [Fact]
    public void PowerShell_tool_runs_checks() =>
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.cs"), Tool("PowerShell", 2, "dotnet test")]));

    [Fact]
    public void Same_file_with_either_slash_counts_once() =>
        Assert.Equal(["C:\\repo\\a.ts"], Unchecked.Of([Tool("Edit", 1, "C:\\repo\\a.ts"), Tool("Edit", 2, "C:/repo/a.ts")])!.Files);

    [Fact]
    public void Json_input_unescapes_unicode_and_survives_a_cut()
    {
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.ts"), Tool("Bash", 2, "{\"command\":\"cd app \\u0026\\u0026 npm test\"}")]));
        // the list reads the first 16 KB, which can end inside the command
        Assert.Null(Unchecked.Of([Tool("Edit", 1, "a.ts"), Tool("Bash", 2, "{\"command\":\"npm test && cat <<EOF\\n" + new string('x', 50))]));
    }
}
