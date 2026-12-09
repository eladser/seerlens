using System.Text.RegularExpressions;

namespace Seerlens.Collector;

// Code files a coding agent edited after the last test, build, type check or lint it ran in a trace,
// or with none run at all. Worked out from the tool spans; the claim is quoted only when the last
// model call kept its text (Claude Code's detailed mode).
public record Unchecked(IReadOnlyList<string> Files, string? LastCheck, string? Claim)
{
    static readonly HashSet<string> EditTools = ["Write", "Edit", "MultiEdit", "NotebookEdit"];
    static readonly HashSet<string> ShellTools = ["Bash", "PowerShell"];
    internal static IEnumerable<string> Tools => EditTools.Concat(ShellTools);

    static readonly HashSet<string> CodeExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "cs", "csx", "fs", "fsx", "vb", "razor", "cshtml",
        "ts", "tsx", "mts", "cts", "js", "jsx", "mjs", "cjs", "vue", "svelte", "astro",
        "py", "pyi", "ipynb", "go", "rs", "java", "kt", "kts", "scala", "groovy", "clj", "cljs",
        "rb", "php", "c", "h", "cc", "cpp", "cxx", "hpp", "hh", "m", "mm", "swift", "dart", "zig",
        "lua", "ex", "exs", "erl", "hs", "ml", "jl", "r", "sql", "sh", "bash", "zsh", "ps1", "psm1",
    };

    // a test runner, build, type checker or linter at the start of the command or of one of its parts,
    // also behind env vars, sudo/time/timeout, a `sh -c` / `cmd /c` / `powershell -Command` wrapper or a path
    static readonly Regex Check = new("""
        (?:^|[;&|({]|\b(?:then|do)\s)\s*(?:\w+=\S*\s+)*(?:(?:sudo|time|env|nice)\s+|timeout\s+\S+\s+)*
        (?:(?:ba|z)?sh\s+-c\s+|cmd(?:\.exe)?\s+/c\s+|(?:pwsh|powershell)(?:\.exe)?\s+(?:-\w+\s+)*?-[cC](?:ommand)?\s+)?["']?
        (?:
          (?:npm|pnpm|yarn|bun)\s+(?:-\S+\s+(?:[^-\s]\S*\s+)?)*(?:run\s+)?(?:test|build|lint|typecheck|type-check|check)\b
          | (?:(?:npx|pnpx|bunx|yarn|pnpm(?:\s+exec)?|bun\s+x|uv\s+run|poetry\s+run|python3?\s+-m)\s+)*(?:\S*[/\\])?
            (?:
              (?:vitest|jest|mocha|tsc|vue-tsc|eslint|biome|pytest|unittest|tox|nox|ruff|mypy|pyright|flake8|pylint
                |phpunit|rspec|ctest|ninja|msbuild)\b
              | (?:vite|next|nuxt|astro|ng|turbo)\s+(?:build|test|lint)\b
              | make(?:\s+-\S+)*(?:\s+(?:tests?|check|build|all|lint|ci)\b|\s*(?:$|[;&|)}"']))
              | cmake\s+--build\b
              | mvnw?(?:\s+\S+)*?\s+(?:test|verify|package|compile|install)\b
              | gradlew?(?:\s+-\S+)*\s+(?:test|build|check|assemble)\b
            )
          | node\s+--test\b
          | go\s+(?:test|build|vet)\b
          | cargo\s+(?:test|build|check|clippy|nextest)\b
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

    static readonly Regex Negated = new(@"n['’]t\b|\b(?:not|never|cannot|unable)\b", RegexOptions.IgnoreCase);

    public static Unchecked? Of(IEnumerable<SpanRow> spans)
    {
        var ordered = spans.OrderBy(s => s.StartedAt).ToList();
        // Claude Code puts a failed or rejected call's error on a child span of the tool step
        var failed = ordered.Where(s => s.Error is not null && s.ParentId is not null).Select(s => s.ParentId!).ToHashSet();
        var files = new List<string>();
        string? last = null;
        foreach (var s in ordered.Where(s => s.Kind == "tool"))
        {
            if (ShellTools.Contains(s.Name) && Field(s.PromptText, "command") is { } cmd && Check.IsMatch(cmd))
            {
                last = cmd;
                files.Clear();
            }
            else if (EditTools.Contains(s.Name) && s.Error is null && !failed.Contains(s.Id)
                && (Field(s.PromptText, "file_path") ?? Field(s.PromptText, "notebook_path")) is { } p
                && CodeExts.Contains(Path.GetExtension(p).TrimStart('.'))
                && !files.Any(f => Same(f, p)))
                files.Add(p);
        }
        if (files.Count == 0) return null;

        var text = ordered.LastOrDefault(s => s.Kind == "llm")?.CompletionText;
        return new Unchecked(files, last, text is null ? null : Quote(text));
    }

    static bool Same(string a, string b) =>
        string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // Detailed mode stores the whole tool input JSON as the prompt text; otherwise it's the bare
    // path or command. Read by pattern so a cut-off JSON (the list reads 16 KB) still gives up its
    // first field, and unescaped by hand so a bad escape can't throw out of the trace list.
    static string? Field(string? text, string key)
    {
        if (text is null || !text.TrimStart().StartsWith("{\"")) return text;
        var m = Regex.Match(text, $"\"{key}\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)");
        if (!m.Success) return null;
        return Regex.Replace(m.Groups[1].Value, @"\\(u[0-9a-fA-F]{4}|.)", e => e.Groups[1].Value switch
        {
            "n" => "\n",
            "t" => "\t",
            "r" => "\r",
            { Length: 5 } u => ((char)Convert.ToInt32(u[1..], 16)).ToString(),
            var c => c,
        });
    }

    static string? Quote(string text)
    {
        foreach (var raw in Regex.Split(text, @"(?<=[.!?])\s+|\n+"))
        {
            var s = raw.Replace("**", "").Trim().TrimStart('-', '*', '#', '>', ' ');
            if (Said.IsMatch(s) && !Negated.IsMatch(s)) return s.Length > 300 ? s[..300] : s;
        }
        return null;
    }
}
