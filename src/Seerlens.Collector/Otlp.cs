using System.Globalization;
using System.Text.Json.Nodes;

namespace Seerlens.Collector;

// Minimal view of an OTLP/HTTP JSON trace export. We only read the fields we need
// to pull GenAI spans out; everything else in the payload is ignored.
public record OtlpRequest(List<OtlpResourceSpans>? ResourceSpans);
public record OtlpResourceSpans(List<OtlpScopeSpans>? ScopeSpans, OtlpResource? Resource = null);
public record OtlpResource(List<OtlpAttribute>? Attributes);
public record OtlpScopeSpans(List<OtlpSpan>? Spans);

public record OtlpSpan(
    string? TraceId,
    string? SpanId,
    string? ParentSpanId,
    string? Name,
    long? StartTimeUnixNano,
    long? EndTimeUnixNano,
    List<OtlpAttribute>? Attributes,
    OtlpStatus? Status,
    List<OtlpSpanEvent>? Events);

// A span event, e.g. gen_ai.client.inference.operation.details, carrying the same
// kind of attributes as the span itself.
public record OtlpSpanEvent(string? Name, List<OtlpAttribute>? Attributes);

public record OtlpAttribute(string Key, OtlpValue? Value);

// AnyValue from the OTLP wire format. ArrayValue/KvlistValue let gen_ai.input.messages
// and gen_ai.output.messages carry structured message arrays instead of a flat string.
public record OtlpValue(
    string? StringValue,
    long? IntValue,
    double? DoubleValue,
    bool? BoolValue,
    OtlpArrayValue? ArrayValue,
    OtlpKvlistValue? KvlistValue);

public record OtlpArrayValue(List<OtlpValue>? Values);
public record OtlpKvlistValue(List<OtlpAttribute>? Values);
public record OtlpStatus(int Code, string? Message);

// Maps OTLP spans that follow the OpenTelemetry GenAI conventions into our own
// trace model. This is what lets any instrumented app (Python, JS, ...) show up
// without the Seerlens SDK.
public static class Otlp
{
    record Mapped(IngestSpan Span, string? System, string? Session = null, string? Name = null);

    public static List<IngestTrace> ToTraces(OtlpRequest req)
    {
        var raw = (req.ResourceSpans ?? [])
            .SelectMany(r => (r.ScopeSpans ?? []).SelectMany(s => s.Spans ?? []), (r, s) => (Span: s, Service: Service(r)))
            .Where(x => x.Span.TraceId is not null && x.Span.StartTimeUnixNano is not null && !Dropped(x.Span, x.Service));

        var traces = new List<IngestTrace>();
        foreach (var group in raw.GroupBy(x => x.Span.TraceId!))
        {
            var items = group.Select(x => Map(x.Span, x.Service)).OrderBy(m => m.Span.StartedAt).ToList();
            if (items.Count == 0) continue;

            var spans = items.Select(m => m.Span).ToList();
            var root = group.Select(x => x.Span).FirstOrDefault(s => string.IsNullOrEmpty(s.ParentSpanId));
            var rootItem = items.FirstOrDefault(m => m.Span.ParentId is null);
            var llm = items.FirstOrDefault(m => m.Span.Kind == "llm");
            var start = spans.Min(s => s.StartedAt);
            var end = spans.Max(s => s.StartedAt + (long)s.DurationMs);

            traces.Add(new IngestTrace(
                group.Key,
                // OpenCode's root doesn't carry the agent name, its steps do, so a name from a step wins
                items.FirstOrDefault(m => m.Span.ParentId is not null && m.Name is not null)?.Name
                    ?? rootItem?.Name ?? root?.Name ?? spans[0].Name,
                start,
                end - start,
                llm?.System ?? Provider(llm?.Span.Model),
                llm?.Span.Model,
                spans.Any(s => s.Error is not null) ? "error" : "ok",
                spans,
                root is not null,
                items.Select(m => m.Session).FirstOrDefault(x => x is not null)));
        }
        return traces;
    }

    static string? Service(OtlpResourceSpans r) =>
        r.Resource?.Attributes?.LastOrDefault(a => a.Key == "service.name")?.Value?.StringValue;

    // OpenCode sends about 170 spans per prompt, nearly all internal. Its LLM.stream has the model
    // but no tokens and would count as a second model call. Goose repeats each chat's usage on a
    // stream_response_from_provider child.
    static bool Dropped(OtlpSpan s, string? service) => service switch
    {
        "opencode" => s.Name is not ("SessionRunner.drain" or "SessionRunner.runStep" or "SessionStep.attempt" or "Tool.execute"),
        "goose" => s.Name == "stream_response_from_provider",
        _ => false,
    };

    const string InferenceDetailsEvent = "gen_ai.client.inference.operation.details";

    static Mapped Map(OtlpSpan span, string? service)
    {
        // last value wins; an exporter sending a key twice shouldn't crash ingest
        var attr = new Dictionary<string, OtlpValue?>(StringComparer.Ordinal);
        foreach (var a in span.Attributes ?? [])
            attr[a.Key] = a.Value;

        // Some instrumentation keeps the message content off the span itself and puts it
        // on a gen_ai.client.inference.operation.details event instead; fall back to that
        // without letting it override anything the span already has.
        foreach (var ev in span.Events ?? [])
        {
            if (ev.Name != InferenceDetailsEvent) continue;
            foreach (var a in ev.Attributes ?? [])
                attr.TryAdd(a.Key, a.Value);
        }

        var model = Str(attr, "gen_ai.response.model") ?? Str(attr, "gen_ai.request.model");
        var inTokens = Long(attr, "gen_ai.usage.input_tokens") ?? Long(attr, "gen_ai.usage.prompt_tokens");
        var outTokens = Long(attr, "gen_ai.usage.output_tokens") ?? Long(attr, "gen_ai.usage.completion_tokens");
        var operation = Str(attr, "gen_ai.operation.name");

        var startMs = Nanos(span.StartTimeUnixNano);
        var endMs = Nanos(span.EndTimeUnixNano);
        var kind = Kind(attr, model, operation);
        var claude = span.Name?.StartsWith("claude_code.", StringComparison.Ordinal) == true;
        if (claude)
            kind = span.Name switch
            {
                "claude_code.interaction" => "agent",
                "claude_code.llm_request" => "llm",
                "claude_code.tool" => "tool",
                _ => "other",
            };
        else if (service == "opencode")
            kind = span.Name switch
            {
                "SessionRunner.drain" => "agent",
                "SessionStep.attempt" => "llm",
                "Tool.execute" => "tool",
                _ => "other",
            };

        // For tool and MCP spans the interesting text is the call arguments and the
        // result, so map those into the prompt/completion slots the UI already shows.
        // gen_ai.tool.message is what Seerlens SDKs 1.5.0 and older sent for the result.
        var toolName = Str(attr, "gen_ai.tool.name") ?? Str(attr, "mcp.tool.name") ?? Str(attr, "mcp.method.name");
        var prompt = kind is "tool" or "mcp"
            ? Text(attr, "gen_ai.tool.call.arguments") ?? Text(attr, "mcp.request.params")
            : RenderMessages(attr, "gen_ai.input.messages") ?? Str(attr, "gen_ai.prompt");
        var completion = kind is "tool" or "mcp"
            ? Text(attr, "gen_ai.tool.call.result") ?? Text(attr, "gen_ai.tool.message") ?? Text(attr, "mcp.response.result")
            : RenderMessages(attr, "gen_ai.output.messages") ?? Str(attr, "gen_ai.completion");

        var s = new IngestSpan(
            span.SpanId ?? Guid.NewGuid().ToString("N"),
            string.IsNullOrEmpty(span.ParentSpanId) ? null : span.ParentSpanId,
            toolName ?? span.Name ?? "span",
            kind,
            startMs,
            Math.Max(0, endMs - startMs),
            model,
            inTokens,
            outTokens,
            prompt,
            completion,
            span.Status?.Code == 2 ? span.Status.Message ?? "error" : null,
            Long(attr, CacheReadKeys),
            Long(attr, CacheWriteKeys),
            Long(attr, ReasoningKeys),
            operation,
            Params(attr));

        string? traceName = null;
        if (claude) s = ClaudeCode(span, attr, s, out traceName);
        else if (service == "opencode") s = OpenCode(span, attr, s, out traceName);
        else if (service == "goose") s = Goose(span, attr, s, out traceName);

        return new Mapped(s, Str(attr, "gen_ai.provider.name") ?? Str(attr, "gen_ai.system"),
            Str(attr, "session.id") ?? Str(attr, "gen_ai.conversation.id"), traceName);
    }

    // Claude Code keeps its usage and text under plain keys, and the tool result on a tool.output
    // event whose file_path/content keys would collide with the span's own, so it's read apart.
    static IngestSpan ClaudeCode(OtlpSpan span, Dictionary<string, OtlpValue?> attr, IngestSpan s, out string? traceName)
    {
        traceName = null;
        switch (span.Name)
        {
            case "claude_code.interaction":
                var p = Str(attr, "user_prompt");
                if (string.IsNullOrWhiteSpace(p) || p == "<REDACTED>") p = null;
                traceName = p is null
                    ? Long(attr, "interaction.sequence") is { } n ? $"Claude Code #{n}" : "Claude Code"
                    : Clip(p.Trim().Split('\n', 2)[0].TrimEnd('\r'), 80);
                return s with { PromptText = p };

            case "claude_code.llm_request":
                // input_tokens leaves the cache out; store the inclusive form the semconv uses
                var cr = Long(attr, "cache_read_tokens");
                var cw = Long(attr, "cache_creation_tokens");
                return s with
                {
                    // named like other exporters' model calls, so steps read "chat claude-sonnet-5-5"
                    Name = s.Model is null ? s.Name : $"{s.Operation ?? "chat"} {s.Model}",
                    PromptTokens = Long(attr, "input_tokens") is { } i ? i + (cr ?? 0) + (cw ?? 0) : null,
                    CompletionTokens = Long(attr, "output_tokens"),
                    CacheReadTokens = cr,
                    CacheWriteTokens = cw,
                    CacheWrite1h = cw,
                    PromptText = Str(attr, "new_context"),
                    CompletionText = Str(attr, "response.model_output"),
                };

            case "claude_code.tool":
                var ev = new Dictionary<string, OtlpValue?>(StringComparer.Ordinal);
                foreach (var e in (span.Events ?? []).Where(e => e.Name == "tool.output"))
                    foreach (var a in e.Attributes ?? [])
                        ev[a.Key] = a.Value;
                return s with
                {
                    PromptText = Unwrap(Str(attr, "tool_input"), "[TOOL INPUT: ") ?? Str(attr, "full_command") ?? Str(attr, "file_path"),
                    CompletionText = Str(ev, "output") ?? Str(ev, "content") ?? Str(ev, "diff")
                        ?? Unwrap(Str(attr, "new_context"), "[TOOL RESULT: "),
                };

            case "claude_code.tool.blocked_on_user" when Str(attr, "decision") == "reject":
                return s with { CompletionText = $"rejected ({Str(attr, "source")})" };
        }
        return s;
    }

    static IngestSpan OpenCode(OtlpSpan span, Dictionary<string, OtlpValue?> attr, IngestSpan s, out string? traceName)
    {
        traceName = Str(attr, "gen_ai.agent.name") is { } agent ? $"opencode {agent}" : null;
        if (span.Name == "SessionRunner.drain") traceName ??= "opencode";
        if (span.Name != "SessionStep.attempt") return s;

        // opencode.usage.cost_usd is 0 when the provider has no price (Ollama), so fall back to the table
        var cost = Num(attr, "opencode.usage.cost_usd");
        return s with
        {
            Name = s.Model is null ? s.Name : $"chat {s.Model}",
            CostUsd = cost > 0 ? cost : null,
        };
    }

    static IngestSpan Goose(OtlpSpan span, Dictionary<string, OtlpValue?> attr, IngestSpan s, out string? traceName)
    {
        traceName = span.Name == "reply" ? "goose" : null;
        return span.Name switch
        {
            "chat" when s.Model is not null => s with { Name = $"{s.Operation ?? "chat"} {s.Model}" },
            // a failed tool call keeps status 0 and only sets error.type
            "execute_tool" => s with { Error = s.Error ?? Str(attr, "error.type") },
            _ => s,
        };
    }

    static string Clip(string s, int max) => s.Length > max ? s[..max] : s;

    // "[TOOL INPUT: Write]\n{...}" -> "{...}"
    static string? Unwrap(string? s, string tag)
    {
        if (s is null || !s.StartsWith(tag, StringComparison.Ordinal)) return s;
        var i = s.IndexOf("]\n", StringComparison.Ordinal);
        return i < 0 ? s : s[(i + 2)..];
    }

    // Usage attributes have been renamed more than once; the first key present wins, newest first.
    static readonly string[] CacheReadKeys =
    [
        "gen_ai.usage.cache_read.input_tokens",
        "gen_ai.usage.cache_read_input_tokens",
        "ai.usage.inputTokenDetails.cacheReadTokens",
        "ai.usage.cachedInputTokens",
    ];

    static readonly string[] CacheWriteKeys =
    [
        "gen_ai.usage.cache_write.input_tokens",
        "gen_ai.usage.cache_creation.input_tokens",
        "gen_ai.usage.cache_creation_input_tokens",
        "ai.usage.inputTokenDetails.cacheWriteTokens",
    ];

    static readonly string[] ReasoningKeys =
    [
        "gen_ai.usage.reasoning.output_tokens",
        "gen_ai.usage.reasoning_tokens",
        "llm.usage.reasoning_tokens",
        "ai.usage.outputTokenDetails.reasoningTokens",
        "ai.usage.reasoningTokens",
    ];

    const string RequestPrefix = "gen_ai.request.";

    // Every gen_ai.request.* except the model, prefix dropped, plus the finish reasons.
    // Keys are sorted so the same settings always give the same text.
    static string? Params(Dictionary<string, OtlpValue?> attr)
    {
        var found = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
        foreach (var (key, v) in attr)
        {
            if (!key.StartsWith(RequestPrefix, StringComparison.Ordinal) || key == "gen_ai.request.model") continue;
            if (key.Length > RequestPrefix.Length && ToNode(v) is { } node)
                found[key[RequestPrefix.Length..]] = node;
        }
        if (attr.TryGetValue("gen_ai.response.finish_reasons", out var fr) && Reasons(fr) is { } reasons)
            found["finish_reasons"] = reasons;

        if (found.Count == 0) return null;
        var obj = new JsonObject();
        foreach (var (k, node) in found) obj[k] = node;
        return obj.ToJsonString();
    }

    // Goose sends the array JSON-encoded: "[\"tool_calls\"]"
    static JsonNode? Reasons(OtlpValue? v)
    {
        if (v?.StringValue is { } s && s.StartsWith('['))
        {
            try { return JsonNode.Parse(s); }
            catch { return JsonValue.Create(s); }
        }
        return ToNode(v);
    }

    static string Kind(Dictionary<string, OtlpValue?> attr, string? model, string? operation)
    {
        // MCP tool calls get their own kind so the agent view can call them out.
        if (attr.Keys.Any(k => k.StartsWith("mcp.", StringComparison.Ordinal))
            || Str(attr, "rpc.system") == "mcp"
            || Str(attr, "gen_ai.tool.type") == "mcp")
            return "mcp";
        if (operation == "execute_tool" || attr.ContainsKey("gen_ai.tool.name"))
            return "tool";
        // the AI SDK wraps each model call in a "step N" container span; it has no model of its own
        if (operation is "agent_step" or "step") return "agent";
        // an agent span reports the usage of the model calls under it, so it isn't an llm step
        if (operation is not null && (operation.StartsWith("invoke_", StringComparison.Ordinal) || operation == "create_agent"))
            return "agent";
        if (model is not null || attr.Keys.Any(k => k.StartsWith("gen_ai.", StringComparison.Ordinal)))
            return "llm";
        return "other";
    }

    static string? Provider(string? model)
    {
        if (model is null) return null;
        var m = model.ToLowerInvariant();
        if (m.StartsWith("gpt") || m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("o4")) return "openai";
        if (m.Contains("claude")) return "anthropic";
        if (m.Contains("gemini")) return "google";
        if (m.Contains("grok")) return "xai";
        if (m.Contains("deepseek")) return "deepseek";
        if (m.Contains("llama")) return "meta";
        if (m.Contains("mistral") || m.Contains("mixtral")) return "mistral";
        return null;
    }

    static string? Str(Dictionary<string, OtlpValue?> attr, string key) =>
        attr.TryGetValue(key, out var v) ? v?.StringValue : null;

    // Tool arguments and results may come as structured values; show those as JSON.
    static string? Text(Dictionary<string, OtlpValue?> attr, string key) =>
        attr.TryGetValue(key, out var v) ? v?.StringValue ?? ToNode(v)?.ToJsonString() : null;

    static long? Long(Dictionary<string, OtlpValue?> attr, string[] keys)
    {
        foreach (var k in keys)
            if (Long(attr, k) is { } n) return n;
        return null;
    }

    static long? Long(Dictionary<string, OtlpValue?> attr, string key)
    {
        if (!attr.TryGetValue(key, out var v) || v is null) return null;
        if (v.IntValue is { } n) return n;
        if (v.DoubleValue is { } d && double.IsFinite(d)) return (long)d;
        return null;
    }

    static double? Num(Dictionary<string, OtlpValue?> attr, string key) =>
        attr.TryGetValue(key, out var v) ? v?.DoubleValue ?? v?.IntValue : null;

    static long Nanos(long? value) => (value ?? 0) / 1_000_000;

    // gen_ai.input.messages / gen_ai.output.messages carry a chat-history array (see the
    // GenAI semconv). Exporters put that either as structured arrayValue/kvlistValue
    // attributes, or as a plain JSON-encoded string - support both and flatten it into
    // the same readable transcript text the old gen_ai.prompt/completion strings gave us.
    static string? RenderMessages(Dictionary<string, OtlpValue?> attr, string key)
    {
        if (!attr.TryGetValue(key, out var v) || v is null) return null;

        var node = ToNode(v);
        if (node is JsonValue str && str.TryGetValue<string>(out var raw))
        {
            try { node = JsonNode.Parse(raw); }
            catch { return raw; }
        }
        if (node is not JsonArray messages) return node?.ToJsonString();

        var lines = new List<string>();
        foreach (var msg in messages)
        {
            var role = msg?["role"]?.GetValue<string>() ?? "?";
            if (msg?["parts"] is not JsonArray parts)
            {
                lines.Add($"{role}: {msg?.ToJsonString()}");
                continue;
            }
            foreach (var part in parts)
            {
                var type = part?["type"]?.GetValue<string>();
                var text = type switch
                {
                    "text" => part?["content"]?.GetValue<string>(),
                    "tool_call" => $"call {part?["name"]?.GetValue<string>()}({part?["arguments"]?.ToJsonString()})",
                    "tool_call_response" => $"-> {part?["response"]?.ToJsonString()}",
                    _ => part?.ToJsonString(),
                };
                lines.Add($"{role}: {text}");
            }
        }
        return string.Join('\n', lines);
    }

    static JsonNode? ToNode(OtlpValue? v)
    {
        if (v is null) return null;
        if (v.StringValue is not null) return JsonValue.Create(v.StringValue);
        if (v.IntValue is { } n) return JsonValue.Create(n);
        if (v.DoubleValue is { } d) return double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString(CultureInfo.InvariantCulture));
        if (v.BoolValue is { } b) return JsonValue.Create(b);
        if (v.ArrayValue?.Values is { } items)
        {
            var arr = new JsonArray();
            foreach (var item in items) arr.Add(ToNode(item));
            return arr;
        }
        if (v.KvlistValue?.Values is { } fields)
        {
            var obj = new JsonObject();
            foreach (var f in fields) obj[f.Key] = ToNode(f.Value);
            return obj;
        }
        return null;
    }
}
