using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Seerlens.Collector;

public sealed class TraceStore
{
    readonly string _conn;

    public TraceStore(string connectionString)
    {
        _conn = connectionString;
        Init();
    }

    public static TraceStore ForFile(string path) =>
        new($"Data Source={path}");

    void Init()
    {
        using var db = Open();
        Exec(db, "pragma journal_mode=wal;");
        Exec(db, """
            create table if not exists traces (
                id text primary key,
                name text not null,
                started_at integer not null,
                duration_ms real not null,
                provider text,
                model text,
                status text not null,
                prompt_tokens integer,
                completion_tokens integer,
                cost_usd real
            );
            create table if not exists spans (
                id text primary key,
                trace_id text not null,
                parent_id text,
                name text not null,
                kind text not null,
                started_at integer not null,
                duration_ms real not null,
                model text,
                prompt_tokens integer,
                completion_tokens integer,
                cost_usd real,
                prompt_text text,
                completion_text text,
                error text
            );
            create index if not exists ix_spans_trace on spans(trace_id);
            """);
        Migrate(db);
    }

    static readonly (string Name, string Type)[] SpanColumns =
    [
        ("cache_read_tokens", "integer"),
        ("cache_write_tokens", "integer"),
        ("reasoning_tokens", "integer"),
        ("operation", "text"),
        ("params", "text"),
    ];

    static readonly (string Name, string Type)[] TraceColumns =
    [
        ("session_id", "text"),
    ];

    // Adds columns that older files don't have. begin immediate takes the write lock up
    // front, so two collectors opening one file can't both see a column missing and add it twice.
    static void Migrate(SqliteConnection db)
    {
        Exec(db, "begin immediate;");
        try
        {
            AddColumns(db, "spans", SpanColumns);
            AddColumns(db, "traces", TraceColumns);
            Exec(db, "create index if not exists ix_traces_session on traces(session_id);");
            // 1.7.0 kept Claude Code model calls as claude_code.llm_request and gave the trace the
            // session-title model; rename them so old and new sessions line up in a diff. It scans
            // every span, so user_version makes it a one-time step.
            using (var v = db.CreateCommand())
            {
                v.CommandText = "pragma user_version;";
                if (Convert.ToInt64(v.ExecuteScalar()) < 1)
                    Exec(db, $"""
                        update traces set model = ({TopModel("traces.id")})
                        where id in (select trace_id from spans where name = 'claude_code.llm_request' and model is not null);
                        update spans set name = coalesce(operation, 'chat') || ' ' || model
                        where name = 'claude_code.llm_request' and model is not null;
                        pragma user_version = 1;
                        """);
            }
            Exec(db, "commit;");
        }
        catch
        {
            try { Exec(db, "rollback;"); } catch { }
            throw;
        }
    }

    // the model that cost the most in a trace (then the most input tokens); ties go to the one called first
    static string TopModel(string trace) => $"""
        select model from spans where trace_id = {trace} and kind = 'llm' and model is not null
        group by model order by sum(coalesce(cost_usd, 0)) desc, sum(coalesce(prompt_tokens, 0)) desc, min(started_at) limit 1
        """;

    static void AddColumns(SqliteConnection db, string table, (string Name, string Type)[] cols)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"select name from pragma_table_info('{table}');";
            using var r = cmd.ExecuteReader();
            while (r.Read()) have.Add(r.GetString(0));
        }
        foreach (var (name, type) in cols)
            if (!have.Contains(name))
                Exec(db, $"alter table {table} add column {name} {type};");
    }

    // Stores the trace and its spans, pricing each llm span. BatchSpanProcessor can split
    // one trace across several OTLP exports, so trace-level totals are recomputed from every
    // span on file for the id, not just the ones in this call - otherwise the last batch in
    // wins and earlier tokens/cost/duration just vanish.
    public TraceSummary Add(IngestTrace t)
    {
        var src = t.Spans ?? []; // a body that omits "spans" shouldn't NRE
        var spans = new List<SpanRow>(src.Count);
        foreach (var s in src)
        {
            // agent spans are priced too, but trace totals skip the ones that have llm children
            var spanCost = s.CostUsd ?? (s.Kind is "llm" or "agent"
                ? Pricing.CostFor(s.Model ?? t.Model,
                    new TokenUsage(s.PromptTokens, s.CompletionTokens, s.CacheReadTokens, s.CacheWriteTokens, s.ReasoningTokens, s.CacheWrite1h), s.StartedAt)
                : null);

            spans.Add(new SpanRow(s.Id, s.ParentId, s.Name, s.Kind, s.StartedAt, s.DurationMs,
                s.Model, s.PromptTokens, s.CompletionTokens, spanCost, s.PromptText, s.CompletionText, s.Error,
                s.CacheReadTokens, s.CacheWriteTokens, s.ReasoningTokens, s.Operation, s.Params));
        }

        using var db = Open();
        using var tx = db.BeginTransaction(); // rolls back if a span insert throws before Commit

        // status isn't touched on conflict. A later batch renames the trace only when it holds the
        // root span (it ends last, so it's usually in the last batch); provider/model and the
        // session fill in from later batches if the first one didn't have them yet.
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                insert into traces
                (id, name, started_at, duration_ms, provider, model, status, prompt_tokens, completion_tokens, cost_usd, session_id)
                values ($id, $name, $started, $dur, $provider, $model, $status, null, null, null, $session)
                on conflict(id) do update set
                    name = case when $root then excluded.name else traces.name end,
                    started_at = min(traces.started_at, excluded.started_at),
                    provider = coalesce(traces.provider, excluded.provider),
                    model = coalesce(traces.model, excluded.model),
                    session_id = coalesce(traces.session_id, excluded.session_id);
                """;
            Bind(cmd, "$id", t.Id);
            Bind(cmd, "$name", t.Name);
            Bind(cmd, "$started", t.StartedAt);
            Bind(cmd, "$dur", t.DurationMs);
            Bind(cmd, "$provider", t.Provider);
            Bind(cmd, "$model", t.Model);
            Bind(cmd, "$status", t.Status);
            Bind(cmd, "$session", t.SessionId);
            Bind(cmd, "$root", t.HasRoot ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        foreach (var s in spans)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                insert or replace into spans
                (id, trace_id, parent_id, name, kind, started_at, duration_ms, model,
                 prompt_tokens, completion_tokens, cost_usd, prompt_text, completion_text, error,
                 cache_read_tokens, cache_write_tokens, reasoning_tokens, operation, params)
                values ($id, $trace, $parent, $name, $kind, $started, $dur, $model,
                 $pt, $ct, $cost, $prompt, $completion, $error,
                 $cr, $cw, $rs, $op, $params);
                """;
            Bind(cmd, "$id", s.Id);
            Bind(cmd, "$trace", t.Id);
            Bind(cmd, "$parent", s.ParentId);
            Bind(cmd, "$name", s.Name);
            Bind(cmd, "$kind", s.Kind);
            Bind(cmd, "$started", s.StartedAt);
            Bind(cmd, "$dur", s.DurationMs);
            Bind(cmd, "$model", s.Model);
            Bind(cmd, "$pt", s.PromptTokens);
            Bind(cmd, "$ct", s.CompletionTokens);
            Bind(cmd, "$cost", s.CostUsd);
            Bind(cmd, "$prompt", s.PromptText);
            Bind(cmd, "$completion", s.CompletionText);
            Bind(cmd, "$error", s.Error);
            Bind(cmd, "$cr", s.CacheReadTokens);
            Bind(cmd, "$cw", s.CacheWriteTokens);
            Bind(cmd, "$rs", s.ReasoningTokens);
            Bind(cmd, "$op", s.Operation);
            Bind(cmd, "$params", s.Params);
            cmd.ExecuteNonQuery();
        }

        using (var cmd = db.CreateCommand())
        {
            // An agent span's usage is the total of the model calls under it, so it's left out of
            // the token and cost sums when any llm span sits below it (up walks the ancestors of
            // llm spans). Duration and errors still look at every span. The trace's model is the one
            // that cost the most, not the first one called: Claude Code opens every prompt with a
            // small model naming the session.
            cmd.CommandText = $"""
                with recursive up(pid) as (
                    select parent_id from spans where trace_id = $id and kind = 'llm' and parent_id is not null
                    union
                    select s.parent_id from spans s join up on s.id = up.pid where s.trace_id = $id and s.parent_id is not null
                ),
                counted as (
                    select * from spans
                    where trace_id = $id and not (kind = 'agent' and id in (select pid from up))
                )
                update traces set
                    duration_ms = coalesce((select max(started_at + duration_ms) - min(started_at) from spans where trace_id = $id), duration_ms),
                    prompt_tokens = (select sum(prompt_tokens) from counted),
                    completion_tokens = (select sum(completion_tokens) from counted),
                    cost_usd = (select sum(cost_usd) from counted),
                    model = coalesce(({TopModel("$id")}), model),
                    status = case when exists(select 1 from spans where trace_id = $id and error is not null) then 'error' else status end
                where id = $id;
                """;
            Bind(cmd, "$id", t.Id);
            cmd.ExecuteNonQuery();
        }

        TraceSummary summary;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select id, name, started_at, duration_ms, provider, model, status,
                       prompt_tokens, completion_tokens, cost_usd, session_id
                from traces where id = $id;
                """;
            Bind(cmd, "$id", t.Id);
            using var r = cmd.ExecuteReader();
            r.Read();
            summary = ReadSummary(r);
        }
        summary = summary with { UncheckedEdits = UncheckedCounts(db, [t.Id]).GetValueOrDefault(t.Id) };

        tx.Commit();
        return summary;
    }

    public List<TraceSummary> List(int limit = 200, string? session = null)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            select id, name, started_at, duration_ms, provider, model, status,
                   prompt_tokens, completion_tokens, cost_usd, session_id
            from traces where ($session is null or session_id = $session)
            order by started_at desc limit $limit;
            """;
        Bind(cmd, "$limit", limit);
        Bind(cmd, "$session", session);

        var rows = new List<TraceSummary>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add(ReadSummary(r));
        var counts = UncheckedCounts(db, rows.Select(t => t.Id));
        return rows.Select(t => t with { UncheckedEdits = counts.GetValueOrDefault(t.Id) }).ToList();
    }

    // Only edit and shell spans plus any span with an error (a failed edit's error sits on a child),
    // cut at 16 KB: a detailed-mode Write carries the whole file, and the path comes first in its JSON.
    static Dictionary<string, int> UncheckedCounts(SqliteConnection db, IEnumerable<string> ids)
    {
        var tools = new Dictionary<string, List<SpanRow>>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select trace_id, id, parent_id, name, kind, started_at, substr(prompt_text, 1, 16384), error from spans
                where trace_id in (select value from json_each($ids))
                  and (kind = 'tool' and name in (select value from json_each($names)) or error is not null)
                order by started_at;
                """;
            Bind(cmd, "$ids", JsonSerializer.Serialize(ids));
            Bind(cmd, "$names", JsonSerializer.Serialize(Unchecked.Tools));
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!tools.TryGetValue(r.GetString(0), out var list)) tools[r.GetString(0)] = list = [];
                list.Add(new SpanRow(r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4),
                    r.GetInt64(5), 0, null, null, null, null, r.IsDBNull(6) ? null : r.GetString(6), null,
                    r.IsDBNull(7) ? null : r.GetString(7)));
            }
        }
        return tools.ToDictionary(kv => kv.Key, kv => Unchecked.Of(kv.Value)?.Files.Count ?? 0);
    }

    public TraceDetail? Get(string id)
    {
        using var db = Open();

        TraceSummary? trace = null;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select id, name, started_at, duration_ms, provider, model, status,
                       prompt_tokens, completion_tokens, cost_usd, session_id
                from traces where id = $id;
                """;
            Bind(cmd, "$id", id);
            using var r = cmd.ExecuteReader();
            if (r.Read()) trace = ReadSummary(r);
        }
        if (trace is null) return null;

        var spans = new List<SpanRow>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select id, parent_id, name, kind, started_at, duration_ms, model,
                       prompt_tokens, completion_tokens, cost_usd, prompt_text, completion_text, error,
                       cache_read_tokens, cache_write_tokens, reasoning_tokens, operation, params
                from spans where trace_id = $id order by started_at;
                """;
            Bind(cmd, "$id", id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                spans.Add(new SpanRow(
                    r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.GetString(3),
                    r.GetInt64(4), r.GetDouble(5), r.IsDBNull(6) ? null : r.GetString(6),
                    Long(r, 7), Long(r, 8), Dbl(r, 9),
                    r.IsDBNull(10) ? null : r.GetString(10),
                    r.IsDBNull(11) ? null : r.GetString(11),
                    r.IsDBNull(12) ? null : r.GetString(12),
                    Long(r, 13), Long(r, 14), Long(r, 15),
                    r.IsDBNull(16) ? null : r.GetString(16),
                    r.IsDBNull(17) ? null : r.GetString(17)));
            }
        }

        var u = Unchecked.Of(spans);
        return new TraceDetail(trace with { UncheckedEdits = u?.Files.Count ?? 0 }, spans, u);
    }

    // Every trace of a session as one run: spans together, cost and tokens summed, duration the
    // sum of the traces (the gaps between prompts aren't run time).
    public TraceDetail? GetSession(string sessionId)
    {
        var traces = List(1000, sessionId).OrderBy(t => t.StartedAt).ToList();
        if (traces.Count == 0) return null;

        var spans = new List<SpanRow>();
        foreach (var t in traces)
            if (Get(t.Id) is { } d) spans.AddRange(d.Spans);

        var first = traces[0];
        var name = traces.Count > 1 ? $"{first.Name} (+{traces.Count - 1} more)" : first.Name;
        var sum = new TraceSummary(
            "session:" + sessionId, name, first.StartedAt, traces.Sum(t => t.DurationMs),
            traces.Select(t => t.Provider).FirstOrDefault(p => p is not null),
            traces.Select(t => t.Model).FirstOrDefault(m => m is not null),
            traces.Any(t => t.Status == "error") ? "error" : "ok",
            Sum(traces, t => t.PromptTokens), Sum(traces, t => t.CompletionTokens),
            traces.Any(t => t.CostUsd is not null) ? traces.Sum(t => t.CostUsd ?? 0) : null,
            sessionId);
        return new TraceDetail(sum, spans);
    }

    static long? Sum(List<TraceSummary> ts, Func<TraceSummary, long?> f) =>
        ts.Any(t => f(t) is not null) ? ts.Sum(t => f(t) ?? 0) : null;

    public void Delete(string id)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Run(db, "delete from spans where trace_id = $id", id);
        Run(db, "delete from traces where id = $id", id);
        tx.Commit();
    }

    public void Clear()
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        Exec(db, "delete from spans;");
        Exec(db, "delete from traces;");
        tx.Commit();
    }

    // Drops traces that started before the cutoff (unix ms), spans first, and returns
    // how many traces went.
    // Deletes in chunks, one transaction each, so a big backlog doesn't hold the write lock for long.
    public int DeleteOlderThan(long cutoffMs, int chunk = 5000)
    {
        using var db = Open();
        var total = 0;
        while (true)
        {
            using var tx = db.BeginTransaction();
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    delete from spans where trace_id in
                        (select id from traces where started_at < $cutoff order by started_at limit $chunk);
                    """;
                Bind(cmd, "$cutoff", cutoffMs);
                Bind(cmd, "$chunk", chunk);
                cmd.ExecuteNonQuery();
            }

            int n;
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    delete from traces where id in
                        (select id from traces where started_at < $cutoff order by started_at limit $chunk);
                    """;
                Bind(cmd, "$cutoff", cutoffMs);
                Bind(cmd, "$chunk", chunk);
                n = cmd.ExecuteNonQuery();
            }
            tx.Commit();
            total += n;
            if (n < chunk) return total;
        }
    }

    static void Run(SqliteConnection db, string sql, string id)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        Bind(cmd, "$id", id);
        cmd.ExecuteNonQuery();
    }

    // A cheap month-to-date total, for checking the budget right after an ingest
    // without paying for the full SpendReport breakdown.
    public double MonthToDateCost(long monthStartMs)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "select coalesce(sum(cost_usd), 0) from traces where started_at >= $month;";
        Bind(cmd, "$month", monthStartMs);
        return Convert.ToDouble(cmd.ExecuteScalar()); // sum() with no rows comes back as an integer 0
    }

    public Stats Stats()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "select count(*), coalesce(sum(cost_usd), 0), coalesce(avg(duration_ms), 0) from traces;";
        using var r = cmd.ExecuteReader();
        r.Read();
        return new Stats(r.GetInt32(0), r.GetDouble(1), r.GetDouble(2));
    }

    // Spend rollups for the cost view. monthStart bounds month-to-date; daily
    // covers the window from sinceMs to now, bucketed by day.
    public Spend SpendReport(long monthStartMs, long sinceMs)
    {
        using var db = Open();

        double mtd, total;
        double? mtdHit;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select coalesce(sum(case when started_at >= $month then cost_usd end), 0),
                       coalesce(sum(cost_usd), 0)
                from traces;
                """;
            Bind(cmd, "$month", monthStartMs);
            using var r = cmd.ExecuteReader();
            r.Read();
            mtd = r.GetDouble(0);
            total = r.GetDouble(1);
        }

        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                select {HitRateSql} from spans s join traces t on t.id = s.trace_id
                where t.started_at >= $month and s.kind = 'llm' and s.cache_read_tokens is not null;
                """;
            Bind(cmd, "$month", monthStartMs);
            var v = cmd.ExecuteScalar();
            mtdHit = v is double d ? d : null;
        }

        // same grouping key as the by-model query below, so the rows line up
        var hitByModel = new Dictionary<string, double>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"""
                select coalesce(t.model, 'unknown'), {HitRateSql}
                from spans s join traces t on t.id = s.trace_id
                where s.kind = 'llm' and s.cache_read_tokens is not null
                group by coalesce(t.model, 'unknown');
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(1)) hitByModel[r.GetString(0)] = r.GetDouble(1);
        }

        var byModel = new List<ModelSpend>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select coalesce(model, 'unknown'), coalesce(sum(cost_usd), 0), count(*),
                       coalesce(sum(coalesce(prompt_tokens,0) + coalesce(completion_tokens,0)), 0)
                from traces group by model order by sum(cost_usd) desc;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                byModel.Add(new ModelSpend(r.GetString(0), r.GetDouble(1), r.GetInt32(2), r.GetInt64(3),
                    hitByModel.TryGetValue(r.GetString(0), out var hit) ? hit : null));
        }

        var daily = new List<DaySpend>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                select date(started_at / 1000, 'unixepoch') as day, coalesce(sum(cost_usd), 0)
                from traces where started_at >= $since
                group by day order by day;
                """;
            Bind(cmd, "$since", sinceMs);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                daily.Add(new DaySpend(r.GetString(0), r.GetDouble(1)));
        }

        return new Spend(mtd, total, byModel, daily, mtdHit);
    }

    // Cache reads over the prompt size, using the same inclusive/exclusive rule as Pricing:
    // when cache reads + writes exceed input, input left the cache out, so it's added back.
    // That keeps the rate at or under 1. The nullif makes an all-zero denominator null.
    const string HitRateSql = """
        sum(s.cache_read_tokens) * 1.0 / nullif(sum(case
            when coalesce(s.cache_read_tokens, 0) + coalesce(s.cache_write_tokens, 0) > coalesce(s.prompt_tokens, 0)
                then coalesce(s.prompt_tokens, 0) + coalesce(s.cache_read_tokens, 0) + coalesce(s.cache_write_tokens, 0)
            else coalesce(s.prompt_tokens, 0) end), 0)
        """;

    static TraceSummary ReadSummary(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), r.GetInt64(2), r.GetDouble(3),
        r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5),
        r.GetString(6), Long(r, 7), Long(r, 8), Dbl(r, 9), r.IsDBNull(10) ? null : r.GetString(10));

    static long? Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
    static double? Dbl(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDouble(i);

    SqliteConnection Open()
    {
        var db = new SqliteConnection(_conn);
        db.Open();
        return db;
    }

    static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    static void Bind(SqliteCommand cmd, string name, object? value) =>
        cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
}
