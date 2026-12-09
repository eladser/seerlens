using System.Text.RegularExpressions;

namespace Seerlens.Collector;

// Code files a coding agent edited after the last test, build, type check or lint it ran in a trace,
// or with none run at all. Worked out from the tool spans; the claim is quoted only when the last
// model call kept its text (Claude Code's detailed mode).
public record Unchecked(IReadOnlyList<string> Files, string? LastCheck, string? Claim)
{
    static readonly HashSet<string> EditTools = ["Write", "Edit", "MultiEdit", "NotebookEdit"];
    static readonly HashSet<string> ShellTools = ["Bash"];
    internal static IEnumerable<string> Tools => EditTools.Concat(ShellTools);

    static readonly HashSet<string> CodeExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "csx", "fs", "fsx", "vb", "razor", "cshtml",
        "ts", "tsx", "mts", "cts", "js", "jsx", "mjs", "cjs", "vue", "svelte", "astro",
        "py", "pyi", "ipynb", "go", "rs", "java", "kt", "kts", "scala", "groovy", "clj", "cljs",
        "rb", "php", "c", "h", "cc", "cpp", "cxx", "hpp", "hh", "m", "mm", "swift", "dart", "zig",
        "lua", "ex", "exs", "erl", "hs", "ml", "jl", "r", "sql", "sh", "bash", "zsh", "ps1", "psm1",
    };

    // a test runner, build, type checker or linter at the start of the command or of one of its parts
    static readonly Regex Check = new("""
        (?:^|[;&|(]|\b(?:then|do)\s)\s*(?:\w+=\S*\s+)*(?:sudo\s+|time\s+)?
        (?:
          (?:npm|pnpm|yarn|bun)\s+(?:-\S+\s+(?:[^-\s]\S*\s+)?)*(?:run\s+)?(?:test|build|lint|typecheck|type-check|check)\b
          | (?:(?:npx|pnpx|bunx|yarn|pnpm(?:\s+exec)?|bun\s+x|uv\s+run|poetry\s+run|python3?\s+-m)\s+)?
            (?:vitest|jest|mocha|tsc|vue-tsc|eslint|biome|pytest|unittest|tox|nox|ruff|mypy|pyright|flake8|pylint
              |phpunit|rspec|ctest|make|cmake|ninja|(?:\./)?mvnw?|(?:\./)?gradlew?)\b
          | node\s+--test\b
          | go\s+(?:test|build|vet)\b
          | cargo\s+(?:test|build|check|clippy)\b
          | dotnet\s+(?:test|build)\b
          | swift\s+(?:test|build)\b
          | deno\s+(?:test|check|lint)\b
          | (?:mix|rake)\s+test\b
          | bundle\s+exec\s+rspec\b
        )
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Multiline);

    static readonly Regex Said = new("""
        ^(?:done|fixed|finished|all\ set)\b
        | \b(?:is|are|['’]s|now|all|been|I|I['’]ve|I\ have)\s+(?:done|fixed|completed?|finished|working)\b
        | \b(?:tests?|specs?|build|checks?)\s+(?:(?:now|all|should|will|are)\s+)*(?:pass(?:es|ed)?|passing|succeed(?:s|ed)?)\b
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase);

    public static Unchecked? Of(IEnumerable<SpanRow> spans)
    {
        var ordered = spans.OrderBy(s => s.StartedAt).ToList();
        var files = new List<string>();
        string? last = null;
        foreach (var s in ordered.Where(s => s.Kind == "tool"))
        {
            if (ShellTools.Contains(s.Name) && Field(s.PromptText, "command") is { } cmd && Check.IsMatch(cmd))
            {
                last = cmd;
                files.Clear();
            }
            else if (EditTools.Contains(s.Name)
                && (Field(s.PromptText, "file_path") ?? Field(s.PromptText, "notebook_path")) is { } p
                && CodeExts.Contains(Path.GetExtension(p).TrimStart('.'))
                && !files.Contains(p))
                files.Add(p);
        }
        if (files.Count == 0) return null;

        var text = ordered.LastOrDefault(s => s.Kind == "llm")?.CompletionText;
        return new Unchecked(files, last, text is null ? null : Quote(text));
    }

    // Detailed mode stores the whole tool input JSON as the prompt text; otherwise it's the bare
    // path or command. Read by pattern so a cut-off JSON still gives up its first field, and
    // unescaped by hand so a bad escape from some exporter can't throw out of the trace list.
    static string? Field(string? text, string key)
    {
        if (text is null || !text.TrimStart().StartsWith('{')) return text;
        var m = Regex.Match(text, $"\"{key}\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
        if (!m.Success) return null;
        return Regex.Replace(m.Groups[1].Value, @"\\(.)", e => e.Groups[1].Value switch
        {
            "n" => "\n",
            "t" => "\t",
            "r" => "\r",
            var c => c,
        });
    }

    static string? Quote(string text)
    {
        foreach (var raw in Regex.Split(text, @"(?<=[.!?])\s+|\n+"))
        {
            var s = raw.Replace("**", "").Trim().TrimStart('-', '*', '#', '>', ' ');
            if (Said.IsMatch(s)) return s.Length > 300 ? s[..300] : s;
        }
        return null;
    }
}
