using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Seerlens.Collector.Tests;

// A real Goose 1.62.0 session against Ollama qwen3:0.6b with RUST_LOG=goose::state_machine=debug
// (scrubbed, converted from protobuf). Posted as protobuf, which is all Goose sends.
public class GooseTests : IClassFixture<GooseTests.Factory>
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly HttpClient _c;

    public GooseTests(Factory f) => _c = f.CreateClient();

    static string Raw(string file) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "goose", "tools", file));

    static readonly string[] Batches = ["batch-01.json", "batch-02.json", "batch-03.json"];

    public sealed class Factory : WebApplicationFactory<Program>
    {
        readonly string _db = Path.Combine(Path.GetTempPath(), $"seerlens-goose-{Guid.NewGuid():N}.db");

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
            foreach (var f in Batches)
            {
                var body = new ByteArrayContent(ClaudeCodeTests.Proto(Raw(f)).ToByteArray());
                body.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
                c.PostAsync("/v1/traces", body).GetAwaiter().GetResult().EnsureSuccessStatusCode();
            }
        }
    }

    const string Id = "e173436fcf352c7a8a46c08140b4bb32";

    async Task<TraceDetail> Detail() => (await _c.GetFromJsonAsync<TraceDetail>("/api/traces/" + Id, Web))!;

    [Fact]
    public async Task Session_has_four_model_calls_and_six_tool_calls()
    {
        var d = await Detail();
        Assert.Equal("goose", d.Trace.Name);
        Assert.Equal(4, d.Spans.Count(s => s.Kind == "llm"));
        Assert.All(d.Spans.Where(s => s.Kind == "llm"), s => Assert.Equal("chat qwen3:0.6b", s.Name));
        Assert.Equal(Enumerable.Repeat("shell", 6), d.Spans.Where(s => s.Kind == "tool").Select(s => s.Name));
        Assert.Equal("reply", Assert.Single(d.Spans, s => s.Kind == "agent").Name);
        Assert.Equal(11, d.Spans.Count);
        Assert.DoesNotContain(d.Spans, s => s.Name == "stream_response_from_provider");
        Assert.Equal("20261209_5", d.Trace.SessionId);
        Assert.Equal("ollama", d.Trace.Provider);
    }

    [Fact]
    public async Task Totals_are_the_chat_calls_not_the_reply_on_top()
    {
        var d = await Detail();
        Assert.Equal(13270 + 14001 + 14639 + 15321, d.Trace.PromptTokens);
        Assert.Equal(725 + 274 + 447 + 327, d.Trace.CompletionTokens);

        // reply reports the same total on its own span
        var reply = d.Spans.Single(s => s.Kind == "agent");
        Assert.Equal(57231, reply.PromptTokens);
        Assert.Equal(1773, reply.CompletionTokens);
    }

    [Fact]
    public async Task Tool_error_type_marks_the_call_failed()
    {
        var d = await Detail();
        var tools = d.Spans.Where(s => s.Kind == "tool").ToList();
        Assert.Equal(4, tools.Count(s => s.Error == "tool_error"));
        Assert.Equal(2, tools.Count(s => s.Error is null));
        Assert.Equal("error", d.Trace.Status);
    }

    [Fact]
    public async Task Finish_reasons_string_is_read_as_an_array()
    {
        var d = await Detail();
        Assert.Equal(
            [
                """{"finish_reasons":["tool_calls"]}""",
                """{"finish_reasons":["tool_calls"]}""",
                """{"finish_reasons":["tool_calls"]}""",
                """{"finish_reasons":["stop"]}""",
            ],
            d.Spans.Where(s => s.Kind == "llm").Select(s => s.Params));
    }

    [Fact]
    public void Protobuf_and_json_map_the_same()
    {
        foreach (var f in Batches)
        {
            var fromJson = Otlp.ToTraces(JsonSerializer.Deserialize<OtlpRequest>(Raw(f), Web)!);
            var fromProto = Otlp.ToTraces(OtlpProto.ToRequest(ClaudeCodeTests.Proto(Raw(f))));
            Assert.Equal(fromJson[0].Name, fromProto[0].Name);
            Assert.Equal(fromJson[0].Spans, fromProto[0].Spans);
        }
    }
}
