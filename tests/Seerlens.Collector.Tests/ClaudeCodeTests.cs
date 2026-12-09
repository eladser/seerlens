using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Proto.Trace.V1;

namespace Seerlens.Collector.Tests;

// Real Claude Code 2.1.330 exports (scrubbed), posted file by file the way the CLI sends them.
public class ClaudeCodeTests : IClassFixture<ClaudeCodeTests.Factory>
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly HttpClient _c;

    public ClaudeCodeTests(Factory f) => _c = f.CreateClient();

    static string Path_(string dir, string file) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-code", dir, file);

    static string Raw(string dir, string file) => File.ReadAllText(Path_(dir, file));

    static OtlpRequest Load(string dir, string file) => JsonSerializer.Deserialize<OtlpRequest>(Raw(dir, file), Web)!;

    // OTLP JSON carries ids as hex, proto3 JSON expects base64
    internal static TracesData Proto(string json)
    {
        var fixd = Regex.Replace(json, "\"(traceId|spanId|parentSpanId)\":\\s*\"([0-9a-f]+)\"",
            m => $"\"{m.Groups[1].Value}\":\"{Convert.ToBase64String(Convert.FromHexString(m.Groups[2].Value))}\"");
        return new JsonParser(JsonParser.Settings.Default.WithIgnoreUnknownFields(true)).Parse<TracesData>(fixd);
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        readonly string _db = Path.Combine(Path.GetTempPath(), $"seerlens-cc-{Guid.NewGuid():N}.db");
        readonly string _evalsDir = Path.Combine(Path.GetTempPath(), $"seerlens-cc-evals-{Guid.NewGuid():N}");

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // own evals dir: several of these start at once and would all seed ~/.seerlens/evals
            builder.ConfigureHostConfiguration(c =>
                c.AddInMemoryCollection(new Dictionary<string, string?> { ["SEERLENS_DB"] = _db, ["SEERLENS_EVALS_DIR"] = _evalsDir }));
            return base.CreateHost(builder);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            try { File.Delete(_db); } catch { }
            try { Directory.Delete(_evalsDir, true); } catch { }
        }

        public Factory()
        {
            var c = CreateClient();
            void Json(string dir, params string[] files)
            {
                foreach (var f in files)
                {
                    var body = new StringContent(Raw(dir, f), System.Text.Encoding.UTF8, "application/json");
                    c.PostAsync("/v1/traces", body).GetAwaiter().GetResult().EnsureSuccessStatusCode();
                }
            }

            void Protobuf(string dir, params string[] files)
            {
                foreach (var f in files)
                {
                    var body = new ByteArrayContent(Proto(Raw(dir, f)).ToByteArray());
                    body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                    c.PostAsync("/v1/traces", body).GetAwaiter().GetResult().EnsureSuccessStatusCode();
                }
            }

            Json("session-a", "v1_traces-003.json", "v1_traces-005.json");
            Protobuf("session-b", "v1_traces-003.json", "v1_traces-005.json");
            Json("session-e-two-prompts", "v1_traces-003.json", "v1_traces-006.json");
            Json("session-g-recipe-tool-error", "v1_traces-001.json");
            Json("session-h-small-file", "v1_traces-001.json", "v1_traces-002.json");
            Protobuf("session-i-big-file", "v1_traces-003.json");
            Json("session-j-sonnet", "v1_traces-002.json", "v1_traces-003.json", "v1_traces-004.json", "v1_traces-005.json");
        }
    }

    const string A = "29b35fcc14bfc43fd257c4ea1cb62ef4";
    const string B = "3a745b";   // prefix, resolved below
    const string G = "d95b5f";
    const string H = "6a3022";
    const string I = "7f7386";
    const string J = "a2728a0c231796c076cfb684f467007b";

    async Task<List<TraceSummary>> List(string q = "") =>
        (await _c.GetFromJsonAsync<List<TraceSummary>>("/api/traces?limit=100" + q, Web))!;

    async Task<string> IdOf(string prefix) => (await List()).Single(t => t.Id.StartsWith(prefix)).Id;

    async Task<TraceDetail> Detail(string id) => (await _c.GetFromJsonAsync<TraceDetail>("/api/traces/" + id, Web))!;

    async Task<DiffResponse> Diff(string a, string b) =>
        (await _c.GetFromJsonAsync<DiffResponse>($"/api/diff?a={Uri.EscapeDataString(a)}&b={Uri.EscapeDataString(b)}", Web))!;

    [Fact]
    public async Task A_maps_to_two_llm_two_tool_four_other_one_agent()
    {
        var d = await Detail(A);
        Assert.Equal("create hello.txt containing hi, then read it back", d.Trace.Name);
        Assert.Equal(2, d.Spans.Count(s => s.Kind == "llm"));
        Assert.Equal(["Read", "Write"], d.Spans.Where(s => s.Kind == "tool").Select(s => s.Name).Order());
        Assert.Equal(4, d.Spans.Count(s => s.Kind == "other"));
        Assert.Single(d.Spans, s => s.Kind == "agent");
        Assert.Equal("claude-haiku-5-5", d.Trace.Model);
        Assert.Equal("anthropic", d.Trace.Provider);
    }

    [Fact]
    public async Task First_llm_call_stores_inclusive_input_and_the_cache_split()
    {
        var d = await Detail(A);
        var llm = d.Spans.Where(s => s.Kind == "llm").OrderBy(s => s.StartedAt).First();
        Assert.Equal(29432, llm.PromptTokens);
        Assert.Equal(274, llm.CompletionTokens);
        Assert.Equal(17421, llm.CacheReadTokens);
        Assert.Equal(12009, llm.CacheWriteTokens);
    }

    [Fact]
    public async Task Cost_matches_what_claude_code_reported()
    {
        Assert.Equal(0.003126, (await Detail(A)).Trace.CostUsd!.Value, 6);
        Assert.Equal(0.003162, (await Detail(await IdOf(B))).Trace.CostUsd!.Value, 6);
    }

    [Fact]
    public async Task Tool_step_has_its_input_and_output()
    {
        var w = (await Detail(A)).Spans.Single(s => s.Name == "Write");
        Assert.Equal("C:/work/hello.txt", w.PromptText);
        Assert.Equal("hi\n", w.CompletionText);
    }

    [Fact]
    public async Task Tool_events_and_hooks_are_not_llm_steps()
    {
        var d = await Detail(A);
        Assert.All(d.Spans.Where(s => s.Name.StartsWith("claude_code.tool.")), s => Assert.Equal("other", s.Kind));
    }

    [Fact]
    public async Task Diff_of_two_similar_runs_matches_every_step()
    {
        var d = await Diff(A, await IdOf(B));
        Assert.Equal(4, d.TotalsA.Steps);
        Assert.Equal(4, d.TotalsB.Steps);
        Assert.Equal(4, d.Steps.Count);
        Assert.DoesNotContain(d.Steps, s => s.Status is "added" or "removed");
        Assert.Equal("create hello.txt containing hi, then read it back", d.A.Name);
        Assert.Equal(0.003126, d.TotalsA.CostUsd!.Value, 6);
        Assert.Equal(0.003162, d.TotalsB.CostUsd!.Value, 6);
    }

    [Fact]
    public async Task Diff_shows_the_tool_call_that_made_the_run_expensive()
    {
        var d = await Diff(await IdOf(H), await IdOf(I));
        Assert.Equal(0.004139, d.TotalsA.CostUsd!.Value, 6);
        Assert.Equal(0.007278, d.TotalsB.CostUsd!.Value, 6);

        var afterRead = d.Steps.SkipWhile(s => s.Name != "Read").First(s => s.Kind == "llm");
        Assert.InRange(afterRead.A!.CostUsd!.Value * 1e6, 450, 550);
        Assert.InRange(afterRead.B!.CostUsd!.Value * 1e6, 3900, 4100);

        Assert.Equal("removed", d.Steps.Single(s => s.Name == "Grep").Status);
        Assert.Equal("removed", d.Steps[^1].Status);
        Assert.Equal("llm", d.Steps[^1].Kind);
    }

    [Fact]
    public async Task Rejected_bash_is_a_completion_not_an_error()
    {
        var d = await Diff(await IdOf(H), await IdOf(I));
        var bash = d.Steps.Single(s => s.Name == "Bash");
        Assert.Contains("output", bash.Changes);
        Assert.DoesNotContain("error", bash.Changes);
        Assert.Null(bash.A!.Error);
        Assert.Equal(0, d.TotalsA.Errors);
        Assert.Equal(0, d.TotalsB.Errors);

        var h = await Detail(await IdOf(H));
        Assert.Equal("ok", h.Trace.Status);
        Assert.Equal("rejected (config)", h.Spans.Single(s => s.Name == "claude_code.tool.blocked_on_user" && s.CompletionText is not null).CompletionText);
    }

    [Fact]
    public async Task Failed_read_gets_the_error_and_rejected_glob_the_note()
    {
        var id = await IdOf(G);
        var d = await Diff(id, await IdOf(H));
        var read = d.Steps.First(s => s.Name == "Read").A!;
        Assert.StartsWith("File does not exist", read.Error);
        Assert.Equal(1, d.TotalsA.Errors);

        var step = await _c.GetFromJsonAsync<StepRawResponse>($"/api/diff/step?a={id}&b={await IdOf(H)}&sa={(await Detail(id)).Spans.Single(s => s.Name == "Glob").Id}", Web);
        Assert.Equal("rejected (config)", step!.Output);
    }

    [Fact]
    public async Task Trace_model_is_the_one_that_cost_the_most()
    {
        // the first call is haiku naming the session, the work is sonnet
        var d = await Detail(J);
        Assert.Equal("claude-haiku-5-5", d.Spans.Where(s => s.Kind == "llm").MinBy(s => s.StartedAt)!.Model);
        Assert.Equal("claude-sonnet-5-5", d.Trace.Model);
        Assert.Equal(0.0775946, d.Trace.CostUsd!.Value, 6);
        Assert.Equal(["chat claude-haiku-5-5", "chat claude-sonnet-5-5"], d.Spans.Where(s => s.Kind == "llm").Select(s => s.Name).Distinct().Order());
    }

    [Fact]
    public async Task Prompt_names_the_trace_even_when_the_root_arrives_last()
    {
        var names = (await List()).ToDictionary(t => t.Id, t => t.Name);
        Assert.DoesNotContain(names.Values, n => n.StartsWith("claude_code."));
        Assert.Contains("read notes.txt and tell me how many lines it has", names.Values);
    }

    [Fact]
    public async Task Protobuf_and_json_map_the_same()
    {
        foreach (var (dir, file) in new[] { ("session-g-recipe-tool-error", "v1_traces-001.json"), ("session-i-big-file", "v1_traces-003.json") })
        {
            var fromJson = Otlp.ToTraces(Load(dir, file));
            var fromProto = Otlp.ToTraces(OtlpProto.ToRequest(Proto(Raw(dir, file))));
            Assert.Equal(fromJson.Count, fromProto.Count);
            Assert.Equal(fromJson[0].Spans, fromProto[0].Spans);
            Assert.Equal(fromJson[0].SessionId, fromProto[0].SessionId);
        }
        var i = Otlp.ToTraces(OtlpProto.ToRequest(Proto(Raw("session-i-big-file", "v1_traces-003.json"))))[0];
        Assert.StartsWith("line 1 of the test file", i.Spans.Single(s => s.Name == "Read").CompletionText);
    }

    [Fact]
    public void Redacted_or_missing_prompt_falls_back_to_the_interaction_number()
    {
        string Name(string prompt)
        {
            var req = Load("session-a", "v1_traces-005.json");
            var root = req.ResourceSpans![0].ScopeSpans![0].Spans!.Single(s => s.Name == "claude_code.interaction");
            var attrs = root.Attributes!.Where(a => a.Key != "user_prompt").ToList();
            if (prompt != "") attrs.Add(new OtlpAttribute("user_prompt", new OtlpValue(prompt, null, null, null, null, null)));
            req.ResourceSpans![0].ScopeSpans![0].Spans![req.ResourceSpans![0].ScopeSpans![0].Spans!.IndexOf(root)] = root with { Attributes = attrs };
            return Otlp.ToTraces(req)[0].Name;
        }
        Assert.Equal("Claude Code #1", Name("<REDACTED>"));
        Assert.Equal("Claude Code #1", Name(""));
        Assert.Equal(80, Name(new string('x', 200)).Length);
        Assert.Equal("first line", Name("first line\nsecond line"));
    }
}
