using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Seerlens.Collector.Tests;

// Real OpenCode 2.4.6 exports against Ollama qwen3:0.6b (scrubbed), posted batch by batch the way
// `opencode serve` sends them. The root span is in the last batch.
public class OpenCodeTests : IClassFixture<OpenCodeTests.Factory>
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly HttpClient _c;

    public OpenCodeTests(Factory f) => _c = f.CreateClient();

    static string Raw(string dir, string file) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "opencode", dir, file));

    static OtlpRequest Parse(string json) => JsonSerializer.Deserialize<OtlpRequest>(json, Web)!;

    public sealed class Factory : WebApplicationFactory<Program>
    {
        readonly string _db = Path.Combine(Path.GetTempPath(), $"seerlens-oc-{Guid.NewGuid():N}.db");

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(c =>
                c.AddInMemoryCollection(new Dictionary<string, string?> { ["SEERLENS_DB"] = _db }));
            return base.CreateHost(builder);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_db); } catch { }
        }

        public Factory()
        {
            var c = CreateClient();
            foreach (var (dir, files) in new[] { ("tools", 3), ("chat", 2) })
                for (var i = 1; i <= files; i++)
                {
                    var body = new StringContent(Raw(dir, $"batch-0{i}.json"), System.Text.Encoding.UTF8, "application/json");
                    c.PostAsync("/v1/traces", body).GetAwaiter().GetResult().EnsureSuccessStatusCode();
                }
        }
    }

    const string Tools = "08dd7442e89fca450d8959e40762da7a";
    const string Chat = "b1beac3c77ba77faa5780fdb07cc6af0";

    async Task<TraceDetail> Detail(string id) => (await _c.GetFromJsonAsync<TraceDetail>("/api/traces/" + id, Web))!;

    [Fact]
    public async Task Tools_run_has_five_model_calls_and_eight_tool_calls()
    {
        var d = await Detail(Tools);
        Assert.Equal("opencode build", d.Trace.Name);
        Assert.Equal(5, d.Spans.Count(s => s.Kind == "llm"));
        Assert.All(d.Spans.Where(s => s.Kind == "llm"), s => Assert.Equal("chat qwen3:0.6b", s.Name));
        Assert.Equal(["execute", "read", "edit", "read", "edit", "read", "edit", "edit"],
            d.Spans.Where(s => s.Kind == "tool").Select(s => s.Name));
        Assert.Equal(5, d.Spans.Count(s => s.Name == "SessionRunner.runStep" && s.Kind == "other"));
        Assert.Equal("SessionRunner.drain", Assert.Single(d.Spans, s => s.Kind == "agent").Name);
        Assert.Equal("ollama", d.Trace.Provider);
        Assert.Equal("qwen3:0.6b", d.Trace.Model);
        Assert.Equal("ses_da663d55bffedSqdpXFvK8MjWM", d.Trace.SessionId);
    }

    [Fact]
    public async Task Tokens_are_the_sum_of_the_model_calls()
    {
        var d = await Detail(Tools);
        Assert.Equal(16197 + 16981 + 17658 + 18402 + 19070, d.Trace.PromptTokens);
        Assert.Equal(374 + 326 + 391 + 573 + 365, d.Trace.CompletionTokens);
        Assert.Null(d.Trace.CostUsd); // Ollama reports 0 and qwen3 isn't in the price table
    }

    [Fact]
    public async Task Failed_tool_calls_carry_the_status_message()
    {
        var d = await Detail(Tools);
        var failed = d.Spans.Where(s => s.Error is not null).ToList();
        Assert.Equal(5, failed.Count);
        Assert.All(failed, s => Assert.Equal("tool", s.Kind));
        Assert.StartsWith("Invalid arguments for tool \"execute\":", failed.Single(s => s.Name == "execute").Error);
        Assert.All(d.Spans.Where(s => s.Name == "read"), s => Assert.Null(s.Error));
        Assert.Equal("error", d.Trace.Status);
    }

    [Fact]
    public async Task Internal_spans_are_dropped()
    {
        var d = await Detail(Tools);
        Assert.Equal(1 + 5 + 5 + 8, d.Spans.Count);
        Assert.DoesNotContain(d.Spans, s => s.Name == "LLM.stream");

        // the chat run's first batch is all internal spans, so it makes no trace on its own
        Assert.Empty(Otlp.ToTraces(Parse(Raw("chat", "batch-01.json"))));
        var list = (await _c.GetFromJsonAsync<List<TraceSummary>>("/api/traces", Web))!;
        Assert.Equal([Tools, Chat], list.Select(t => t.Id).Order());
    }

    [Fact]
    public async Task Chat_run_is_one_model_call()
    {
        var d = await Detail(Chat);
        Assert.Equal("opencode build", d.Trace.Name);
        var llm = Assert.Single(d.Spans, s => s.Kind == "llm");
        Assert.Equal(16178, llm.PromptTokens);
        Assert.Equal(287, llm.CompletionTokens);
        Assert.Equal("""{"finish_reasons":["stop"]}""", llm.Params);
        Assert.DoesNotContain(d.Spans, s => s.Kind == "tool");
        Assert.Equal(3, d.Spans.Count);
        Assert.Equal("ok", d.Trace.Status);
        Assert.Equal("ses_da666c44affe7JiOU3OBku8A4Q", d.Trace.SessionId);
    }

    [Fact]
    public async Task Diff_of_tools_and_chat_runs()
    {
        var d = (await _c.GetFromJsonAsync<DiffResponse>($"/api/diff?a={Tools}&b={Chat}", Web))!;
        Assert.Equal("opencode build", d.A.Name);
        Assert.Equal(13, d.TotalsA.Steps);
        Assert.Equal(1, d.TotalsB.Steps);
        Assert.Equal(8, d.TotalsA.ToolCalls);
        Assert.Equal(5, d.TotalsA.Errors);
        Assert.Equal(0, d.TotalsB.Errors);
        Assert.Equal(88308, d.TotalsA.InputTokens);
        Assert.Equal(16178, d.TotalsB.InputTokens);

        // both open with a model call; one asked for tools, the other stopped
        var first = d.Steps[0];
        Assert.Equal("changed", first.Status);
        Assert.Equal(["finish"], first.Changes);
        Assert.Equal(12, d.Steps.Count(s => s.Status == "removed"));
    }

    [Theory]
    [InlineData("qwen3:0.6b", 0.0042, 0.0042)]
    [InlineData("claude-sonnet-5-5", 0.0042, 0.0042)]
    [InlineData("claude-sonnet-5-5", 0, 0.04179)]   // 19070 in, 365 out at $2 / $10
    [InlineData("qwen3:0.6b", 0, null)]
    public void Reported_cost_wins_and_zero_falls_back_to_the_price_table(string model, double reported, double? expected)
    {
        var json = Raw("tools", "batch-03.json")
            .Replace("\"qwen3:0.6b\"", $"\"{model}\"")
            .Replace("""{"key": "opencode.usage.cost_usd", "value": {"intValue": 0}}""",
                """{"key": "opencode.usage.cost_usd", "value": {"doubleValue": """ + reported.ToString(CultureInfo.InvariantCulture) + "}}");
        var path = Path.Combine(Path.GetTempPath(), $"seerlens-oc-cost-{Guid.NewGuid():N}.db");
        try
        {
            var sum = TraceStore.ForFile(path).Add(Otlp.ToTraces(Parse(json)).Single());
            if (expected is null) Assert.Null(sum.CostUsd);
            else Assert.Equal(expected.Value, sum.CostUsd!.Value, 6);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(path); } catch { }
        }
    }
}
