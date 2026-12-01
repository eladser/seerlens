using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Seerlens.Collector;

namespace Seerlens.Collector.Tests;

public class SessionTests : IClassFixture<ClaudeCodeTests.Factory>
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    const string A = "29b35fcc14bfc43fd257c4ea1cb62ef4";
    readonly HttpClient _c;

    public SessionTests(ClaudeCodeTests.Factory f) => _c = f.CreateClient();

    async Task<List<TraceSummary>> List(string q = "") =>
        (await _c.GetFromJsonAsync<List<TraceSummary>>("/api/traces?limit=100" + q, Web))!;

    async Task<(string Session, List<TraceSummary> Traces)> Two()
    {
        var all = await List();
        var sid = all.GroupBy(t => t.SessionId).Single(g => g.Key is not null && g.Count() == 2).Key!;
        return (sid, all.Where(t => t.SessionId == sid).OrderBy(t => t.StartedAt).ToList());
    }

    [Fact]
    public async Task Two_prompts_in_one_process_share_a_session_id()
    {
        var (sid, ts) = await Two();
        Assert.Equal(["create hello.txt containing hi", "now read hello.txt back"], ts.Select(t => t.Name));
        var only = await List("&session=" + sid);
        Assert.Equal(2, only.Count);
        Assert.Empty(await List("&session=nope"));
        Assert.True((await List()).Count > 2);
    }

    [Fact]
    public async Task Session_ref_is_one_run_with_merged_totals()
    {
        var (sid, ts) = await Two();
        var d = await _c.GetFromJsonAsync<DiffResponse>($"/api/diff?a=session:{sid}&b={A}", Web);

        Assert.Equal("session:" + sid, d!.A.Id);
        Assert.Equal(sid, d.A.SessionId);
        Assert.Equal(ts[0].StartedAt, d.A.StartedAt);
        Assert.Equal(ts.Sum(t => t.DurationMs), d.A.DurationMs, 3);
        Assert.Equal(ts.Sum(t => t.DurationMs), d.TotalsA.DurationMs, 3);
        Assert.Equal(ts.Sum(t => t.CostUsd!.Value), d.A.CostUsd!.Value, 9);
        Assert.Equal(ts.Sum(t => t.CostUsd!.Value), d.TotalsA.CostUsd!.Value, 9);
        Assert.Equal(ts.Sum(t => t.PromptTokens!.Value), d.A.PromptTokens);
        Assert.Equal(ts.Sum(t => t.CompletionTokens!.Value), d.A.CompletionTokens);
        Assert.Equal(2, d.TotalsA.ToolCalls);
        Assert.Equal(6, d.TotalsA.Steps);
        Assert.Equal(["Write", "Read"], d.ToolsA);
    }

    [Fact]
    public async Task Session_refs_diff_against_each_other_and_serve_step_text()
    {
        var (sid, _) = await Two();
        var aSid = (await List()).Single(t => t.Id == A).SessionId!;
        var d = await _c.GetFromJsonAsync<DiffResponse>($"/api/diff?a=session:{sid}&b=session:{aSid}", Web);
        Assert.Equal(6, d!.TotalsA.Steps);
        var write = d.Steps.First(s => s.Name == "Write");

        var step = await _c.GetFromJsonAsync<StepDiffResponse>(
            $"/api/diff/step?a=session:{sid}&b=session:{aSid}&sa={write.A!.SpanId}&sb={write.B!.SpanId}", Web);
        Assert.NotNull(step);
    }

    [Fact]
    public async Task Bad_session_refs()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await _c.GetAsync($"/api/diff?a=session:&b={A}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _c.GetAsync($"/api/diff?a=session:nope&b={A}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _c.GetAsync($"/api/diff/step?a={A}&b=session:&sa=x")).StatusCode);
    }
}

public class TraceNameAndMigrationTests : IDisposable
{
    readonly string _path = Path.Combine(Path.GetTempPath(), $"seerlens-name-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_path); } catch { }
    }

    static IngestTrace Batch(string name, bool root, params IngestSpan[] spans) =>
        new("t1", name, 1000, 100, null, null, "ok", spans, root);

    static IngestSpan Span(string id, string? parent, long at = 1000) =>
        new(id, parent, id, "llm", at, 10, "gpt-4o", 10, 5, null, null, null);

    [Fact]
    public void Root_in_the_first_batch_keeps_the_name()
    {
        var s = TraceStore.ForFile(_path);
        s.Add(Batch("root name", true, Span("r", null), Span("c", "r")));
        s.Add(Batch("late child", false, Span("d", "r", 1100)));
        Assert.Equal("root name", s.Get("t1")!.Trace.Name);
    }

    [Fact]
    public void Root_in_the_last_batch_names_the_trace_and_a_third_batch_does_not_undo_it()
    {
        var s = TraceStore.ForFile(_path);
        s.Add(Batch("child", false, Span("c", "r", 1100)));
        s.Add(Batch("root name", true, Span("r", null)));
        Assert.Equal("root name", s.Get("t1")!.Trace.Name);
        s.Add(Batch("another child", false, Span("d", "r", 1200)));
        Assert.Equal("root name", s.Get("t1")!.Trace.Name);
    }

    [Fact]
    public void Trace_without_a_root_keeps_the_first_batch_name()
    {
        var s = TraceStore.ForFile(_path);
        s.Add(Batch("first", false, Span("a", "r")));
        s.Add(Batch("second", false, Span("b", "r", 1100)));
        Assert.Equal("first", s.Get("t1")!.Trace.Name);
    }

    [Fact]
    public void Ingest_without_has_root_behaves_as_before()
    {
        var s = TraceStore.ForFile(_path);
        s.Add(new IngestTrace("t1", "one", 1000, 10, null, null, "ok", [Span("a", null)]));
        s.Add(new IngestTrace("t1", "two", 1000, 10, null, null, "ok", [Span("b", null)]));
        Assert.Equal("one", s.Get("t1")!.Trace.Name);
    }

    [Fact]
    public void Generic_semconv_trace_in_two_batches_is_named_after_the_root()
    {
        string Batch(string spanId, string parent, string name, long start) => $$$"""
        {"resourceSpans":[{"scopeSpans":[{"spans":[
          {"traceId":"t9","spanId":"{{{spanId}}}","parentSpanId":"{{{parent}}}","name":"{{{name}}}",
           "startTimeUnixNano":"{{{start}}}","endTimeUnixNano":"{{{start + 1_000_000}}}",
           "attributes":[{"key":"gen_ai.request.model","value":{"stringValue":"gpt-4o"}}]}
        ]}]}]}
        """;
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var s = TraceStore.ForFile(_path);
        foreach (var json in new[] { Batch("c", "r", "chat gpt-4o", 1_700_000_000_000_000_000), Batch("r", "", "answer question", 1_700_000_000_500_000_000) })
            foreach (var t in Otlp.ToTraces(JsonSerializer.Deserialize<OtlpRequest>(json, web)!))
                s.Add(t);
        Assert.Equal("answer question", s.Get("t9")!.Trace.Name);
    }

    [Fact]
    public void Session_id_sticks_once_set()
    {
        var s = TraceStore.ForFile(_path);
        s.Add(Batch("n", false, Span("a", "r")) with { SessionId = "s-1" });
        var sum = s.Add(Batch("n", true, Span("r", null)));
        Assert.Equal("s-1", sum.SessionId);
        Assert.Equal("s-1", s.List(10, "s-1").Single().SessionId);
        Assert.Empty(s.List(10, "other"));
    }

    [Fact]
    public void Old_database_without_session_id_is_migrated_and_keeps_its_rows()
    {
        using (var db = new SqliteConnection($"Data Source={_path}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                create table traces (id text primary key, name text not null, started_at integer not null,
                    duration_ms real not null, provider text, model text, status text not null,
                    prompt_tokens integer, completion_tokens integer, cost_usd real);
                create table spans (id text primary key, trace_id text not null, parent_id text, name text not null,
                    kind text not null, started_at integer not null, duration_ms real not null, model text,
                    prompt_tokens integer, completion_tokens integer, cost_usd real, prompt_text text,
                    completion_text text, error text);
                insert into traces values ('old', 'old run', 500, 10, null, 'gpt-4o', 'ok', 1, 1, 0.5);
                insert into spans values ('os', 'old', null, 'chat', 'llm', 500, 10, 'gpt-4o', 1, 1, 0.5, null, null, null);
                """;
            cmd.ExecuteNonQuery();
        }

        var s = TraceStore.ForFile(_path);
        var old = s.Get("old")!;
        Assert.Equal("old run", old.Trace.Name);
        Assert.Null(old.Trace.SessionId);
        Assert.Single(old.Spans);

        s.Add(new IngestTrace("new", "new run", 600, 10, null, null, "ok", [Span("ns", null, 600)], true, "sess"));
        Assert.Equal(["new"], s.List(10, "sess").Select(t => t.Id));
        Assert.Equal(2, s.List().Count);

        using var chk = new SqliteConnection($"Data Source={_path}");
        chk.Open();
        using var q = chk.CreateCommand();
        q.CommandText = "select count(*) from pragma_index_list('traces') where name = 'ix_traces_session'";
        Assert.Equal(1L, q.ExecuteScalar());

        TraceStore.ForFile(_path); // opening it again must not fail on the added column
    }

    [Fact]
    public void Claude_code_trace_from_1_7_0_gets_step_names_and_model_by_spend()
    {
        var s = TraceStore.ForFile(_path);
        using (var db = new SqliteConnection($"Data Source={_path}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                insert into traces (id, name, started_at, duration_ms, model, status) values ('cc', 'fix it', 500, 10, 'claude-haiku-5-5', 'ok');
                insert into spans (id, trace_id, name, kind, started_at, duration_ms, model, cost_usd) values
                    ('t', 'cc', 'claude_code.llm_request', 'llm', 500, 1, 'claude-haiku-5-5', 0.0001),
                    ('m1', 'cc', 'claude_code.llm_request', 'llm', 501, 1, 'claude-sonnet-5-5', 0.03),
                    ('m2', 'cc', 'claude_code.llm_request', 'llm', 502, 1, 'claude-sonnet-5-5', 0.01),
                    ('b', 'cc', 'Bash', 'tool', 503, 1, null, null);
                update spans set operation = 'text_completion' where id = 't';
                pragma user_version = 0;
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        var cc = TraceStore.ForFile(_path).Get("cc")!;
        Assert.Equal("claude-sonnet-5-5", cc.Trace.Model);
        Assert.Equal(["text_completion claude-haiku-5-5", "chat claude-sonnet-5-5", "chat claude-sonnet-5-5", "Bash"],
            cc.Spans.OrderBy(x => x.StartedAt).Select(x => x.Name));
    }

    [Fact]
    public void Unpriced_models_without_tokens_keep_the_first_one_called()
    {
        static IngestSpan Llm(string id, string model, long at) => new(id, null, id, "llm", at, 10, model, null, null, null, null, null);
        var s = TraceStore.ForFile(_path);
        s.Add(Batch("run", true, Llm("a", "zeta-local", 1000), Llm("b", "alpha-local", 1001)));
        Assert.Equal("zeta-local", s.Get("t1")!.Trace.Model);
    }
}

public class CacheWrite1hPricingTests
{
    static Pricing.Rate Flat => new(1.00, 5.00, CachedIn: 0.10, CacheWrite: 1.25);
    static Pricing.Rate Tiered => new(0.10, 0.50, 100_000, 0.50, 2.50, 0.01, 0.125);

    // Claude Code's first call in the capture, stored inclusive
    static TokenUsage Call(long? w1h) => new(2 + 17421 + 12009, 274, 17421, 12009, null, w1h);

    [Fact]
    public void One_hour_writes_default_to_twice_the_input_price()
    {
        var expect = (2 * 1.0 + 17421 * 0.10 + 12009 * 2.0 + 274 * 5.0) / 1_000_000;
        Assert.Equal(expect, Pricing.CostAt(Flat, Call(12009)), 9);
    }

    [Fact]
    public void Rate_cacheWrite1h_wins_over_the_default()
    {
        var r = Pricing.ParseOverrides("""{ "m": { "in": 1.0, "out": 5.0, "cachedIn": 0.1, "cacheWrite": 1.25, "cacheWrite1h": 3.0 } }""")!["m"][0];
        Assert.Equal(3.0, r.CacheWrite1h);
        var expect = (2 * 1.0 + 17421 * 0.10 + 12009 * 3.0 + 274 * 5.0) / 1_000_000;
        Assert.Equal(expect, Pricing.CostAt(r, Call(12009)), 9);
    }

    [Fact]
    public void Row_without_cacheWrite1h_parses_to_null()
    {
        var r = Pricing.ParseOverrides("""{ "m": { "in": 1.0, "out": 5.0 } }""")!["m"][0];
        Assert.Null(r.CacheWrite1h);
    }

    [Fact]
    public void Split_prices_each_part_and_clamps_the_one_hour_share()
    {
        var half = (2 * 1.0 + 17421 * 0.10 + 6000 * 1.25 + 6009 * 2.0 + 274 * 5.0) / 1_000_000;
        Assert.Equal(half, Pricing.CostAt(Flat, Call(6009)), 9);

        var all = Pricing.CostAt(Flat, Call(12009));
        Assert.Equal(all, Pricing.CostAt(Flat, Call(50_000)), 12);
        var none = Pricing.CostAt(Flat, Call(null));
        Assert.Equal(none, Pricing.CostAt(Flat, Call(-5)), 12);
        Assert.Equal(none, Pricing.CostAt(Flat, Call(0)), 12);
    }

    [Fact]
    public void No_one_hour_share_prices_as_before()
    {
        var old = (2 * 1.0 + 17421 * 0.10 + 12009 * 1.25 + 274 * 5.0) / 1_000_000;
        Assert.Equal(old, Pricing.CostAt(Flat, new TokenUsage(2 + 17421 + 12009, 274, 17421, 12009)), 9);
        Assert.Equal(2.5 / 1_000_000 * 1000 + 10.0 / 1_000_000 * 500, Pricing.CostFor("gpt-4o", 1000, 500)!.Value, 9);
    }

    [Fact]
    public void Tiered_row_uses_the_tiered_input_price_once()
    {
        // 130k prompt is over the 100k line: in 0.50, cache read 0.01 * 5, 5m write 0.125 * 5, 1h write 2 * 0.50
        var u = new TokenUsage(130_000, 1000, 100_000, 20_000, null, 8_000);
        var expect = (10_000 * 0.50 + 100_000 * 0.05 + 12_000 * 0.625 + 8_000 * 1.0 + 1000 * 2.5) / 1_000_000;
        Assert.Equal(expect, Pricing.CostAt(Tiered, u), 9);
    }

    [Fact]
    public void Inclusive_storage_never_takes_the_exclusive_branch()
    {
        // 2 fresh tokens, a lot cached: read as exclusive it would add the cache on top and cost more
        var u = Call(null);
        var fresh = 2 * 1.0 + 17421 * 0.10 + 12009 * 1.25 + 274 * 5.0;
        Assert.Equal(fresh / 1_000_000, Pricing.CostAt(Flat, u), 9);

        // input_tokens of 0 is still inclusive: cache + 0 is not bigger than cache
        Assert.Equal((17421 * 0.10 + 12009 * 1.25) / 1_000_000, Pricing.CostAt(Flat, new TokenUsage(17421 + 12009, 0, 17421, 12009)), 9);
    }
}
