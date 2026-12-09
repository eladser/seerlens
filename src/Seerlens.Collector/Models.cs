namespace Seerlens.Collector;

// What an SDK posts to /ingest. One trace = one AI interaction.
public record IngestTrace(
    string Id,
    string Name,
    long StartedAt,            // unix ms
    double DurationMs,
    string? Provider,
    string? Model,
    string Status,             // "ok" | "error"
    IReadOnlyList<IngestSpan> Spans,
    bool HasRoot = false,      // the batch held the parentless span, so Name is the real root's
    string? SessionId = null);

public record IngestSpan(
    string Id,
    string? ParentId,
    string Name,
    string Kind,               // "llm" | "tool" | "other"
    long StartedAt,
    double DurationMs,
    string? Model,
    long? PromptTokens,
    long? CompletionTokens,
    string? PromptText,
    string? CompletionText,
    string? Error,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    string? Operation = null,
    string? Params = null,
    long? CacheWrite1h = null,    // part of CacheWriteTokens written at the 1h TTL
    double? CostUsd = null);      // what the exporter reported; overrides the price table

// Row shown in the trace list. No big text fields so the list stays cheap.
public record TraceSummary(
    string Id,
    string Name,
    long StartedAt,
    double DurationMs,
    string? Provider,
    string? Model,
    string Status,
    long? PromptTokens,
    long? CompletionTokens,
    double? CostUsd,
    string? SessionId = null,
    int UncheckedEdits = 0);   // files in Unchecked; filled by List, Get and Add

public record TraceDetail(TraceSummary Trace, IReadOnlyList<SpanRow> Spans, Unchecked? Unchecked = null)
{
    // Spans are already in execution order (eval case steps, whose ms timestamps tie),
    // so the diff takes them as they are instead of sorting and grouping by start time.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool InOrder { get; init; }

    // the stored score when this trace is an eval case
    [System.Text.Json.Serialization.JsonIgnore]
    public double? Score { get; init; }
}

public record SpanRow(
    string Id,
    string? ParentId,
    string Name,
    string Kind,
    long StartedAt,
    double DurationMs,
    string? Model,
    long? PromptTokens,
    long? CompletionTokens,
    double? CostUsd,
    string? PromptText,
    string? CompletionText,
    string? Error,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    long? ReasoningTokens = null,
    string? Operation = null,
    string? Params = null);

public record Stats(int Traces, double TotalCostUsd, double AvgDurationMs);

// Spend rollups for the cost view: month-to-date and all-time totals, plus
// breakdowns by model and by day.
public record Spend(
    double MonthToDateUsd,
    double TotalUsd,
    IReadOnlyList<ModelSpend> ByModel,
    IReadOnlyList<DaySpend> Daily,
    double? CacheHitRate = null);   // month to date; null when no span reported cache reads

public record ModelSpend(string Model, double CostUsd, int Calls, long Tokens, double? CacheHitRate = null);

public record DaySpend(string Date, double CostUsd);

// What the cost view gets: the rollups, the configured budget, and whether spend
// has crossed the line so the dashboard can shout about it.
public record CostReport(Spend Spend, Budget Budget, bool OverBudget, double? BudgetUsedFraction);
