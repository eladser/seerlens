# Changelog

Notable changes per release. Dates are in 2026.

## 1.8.0 - 12-10

- The run diff has a verdict line above the totals, for example `score 83% → 74% (-11%) · cost -40% → tradeoff`. Two eval cases are compared on score and cost, any other pair of runs on cost and errors, plus unchecked edits when either side has some, and a change under 1% of A counts as no change. The label is `tie`, `improvement`, `regression` or `tradeoff`, and the line is colored to match. `/api/diff` returns it as `verdict` (the label, plus each metric's A, B, relative change and direction), with `scoreA` and `scoreB` set for eval case refs. `seerlens eval --baseline` prints the same line when the baseline has a cost; the exit code still comes from `--min`, `--tolerance` and `--max-cost-increase`.
- Unchecked edits. When a trace has code files edited after its last test, build, type check or lint run, or with none run at all, the trace detail shows a warning with those files, the last check command and, when the model's text was captured (Claude Code's detailed mode), the sentence where it said the work was done. Trace list rows get a count badge. The API has `unchecked { files, lastCheck, claim }` on `/api/traces/{id}` and `uncheckedEdits` on each `/api/traces` row. Edits are Claude Code's `Write`, `Edit`, `MultiEdit` and `NotebookEdit` on a file with a code extension, and checks are `Bash` or `PowerShell` commands such as `npm test`, `pytest`, `go test`, `cargo build` or `dotnet test`.
- OpenCode traces. With OpenCode's experimental tracing pointed at Seerlens (the README has the setup), each prompt is a trace named `opencode {agent}` with its model calls, their tokens and cost, and its tool calls, a failed call showing OpenCode's error. Cost is the figure OpenCode reports, or the price table when that's 0. OpenCode sends about 170 internal spans per prompt; only the run, its steps, the model calls and the tool calls are stored.
- Goose traces. Each prompt is a trace named `goose` with its model calls, their tokens and cost, and its tool calls. A tool call with `error.type` set counts as failed. The `stream_response_from_provider` spans, which repeat each model call's tokens, are dropped at ingest.
- `gen_ai.response.finish_reasons` sent as a JSON-encoded string, as Goose does, is read as an array, so the run diff compares it the same way as other exporters'.

## 1.7.2 - 12-02

- Prices for the Gemini 4 models: `gemini-4-carbon`, `gemini-4-argon`, `gemini-4-neon` and `gemini-4-hydrogen`. Carbon and Argon went from $2 / $10 to $4 / $20 per million tokens on 2026-12-01, when their introductory rates ended, so spans from before that date keep the old price.
- Price for `gemini-2.5-flash-lite`.

## 1.7.1 - 12-01

- A trace's model is the model that cost the most in it, not the first one called. Claude Code opens each prompt with a small call that names the session, so a Sonnet or Opus session showed as Claude Haiku in the trace list, the diff header and the Cost tab's spend by model.
- Claude Code model calls are named `chat {model}` (for example `chat claude-sonnet-5-5`) instead of `claude_code.llm_request`. Traces stored by 1.7.0 are updated when the collector opens the file, so old and new sessions line up in a diff.
- The run diff lists each model on its own line, so a name like `claude-sonnet-5-5` no longer wraps at a hyphen.

## 1.7.0 - 12-01

- Claude Code traces. With Claude Code's beta tracing pointed at Seerlens (the README has the env block), each prompt is a trace named after the prompt, its model calls carry tokens and cost, and each tool call has its input and output. Before, these traces had no tokens, cost $0, showed tool-execution and permission spans as extra model calls, and were often named `claude_code.llm_request`.
- Sessions. A trace keeps its `session.id` (or `gen_ai.conversation.id`). The trace list shows it as a label that filters the list, `/api/traces?session=` lists a session's traces, and a `session:{id}` ref diffs a whole session as one run.
- 1-hour cache writes are priced at 2x input, or at `cacheWrite1h` from the pricing file. Claude Code's cache writes are counted as 1-hour writes.
- A trace is named after its root span even when the root arrives in a later export batch than its children. Before, the first batch's span name stuck. This applies to every exporter.
- In the run diff, a Claude Code tool step shows the error from its `tool.execution` child, and a call the user or a permission rule rejected shows `rejected (source)`. A rejection isn't counted as an error.
- Docker image `ghcr.io/eladser/seerlens` for linux/amd64 and linux/arm64, and a `seerlens` command in the Python package (`uvx seerlens`, `pipx run seerlens`) that downloads the matching release build, checks it against the release's `SHA256SUMS` and starts it. Release assets now include `SHA256SUMS`.

## 1.6.1 - 12-01

- Price rows can take an optional `from` date (UTC), and a model can have several rows. A span is priced by the row in effect at its start time; a row without `from` applies from the beginning. `SEERLENS_PRICING_FILE` accepts `"from"` and an array of rows per model, and files without them read as before. `seerlens eval` and `/eval/compare` have no span time and use the price in effect now.
- Built-in prices for Gemini 3.8 Flash and 3.6 Flash ($0.75 in, $3.75 out, $0.075 cached per 1M tokens, doubling on 2027-01-01). Gemini 2.5 Pro and 2.5 Flash are billed at the Gemini 3.8 Flash and 3.5 Flash-Lite rates from 2026-12-01, as Google routes them there; spans before that date keep their old prices.

## 1.6.0 - 11-17

- Opt-in retention: set `SEERLENS_RETENTION_DAYS` and the collector drops traces (and their spans) older than that many days, at startup and then once a day. It's off unless set, and unset or `0` keeps everything. Eval runs and settings are never pruned. Month-to-date spend is summed from stored traces, so a value under 31 can undercount the budget.
- Tool spans from exporters that follow the GenAI semconv now show their result: OTLP ingest reads `gen_ai.tool.call.result`, and structured tool arguments and results render as JSON. The older `gen_ai.tool.message` key still works, and the .NET SDK sends both. A NaN or infinite number inside a structured value is kept as text instead of failing the whole batch.
- Built-in prices for Claude Fable 5/5.1/5.2, Mythos 5/5.1/5.2, Opus 5.5/5/4.6/4.5 and Sonnet 5.5/5, and for GPT-5.4 mini/nano, GPT-5.2, GPT-5.1, GPT-5, GPT-5 mini/nano and o3-pro. Existing prices are unchanged. Models priced by prompt length (Claude Haiku 5.5, GPT-6.x, GPT-5.6, GPT-5.5, GPT-5.4, GPT-5.5 Pro) are in the table too, at the higher rate for calls over their size threshold.
- OTLP/JSON ingest accepts numeric `intValue` and numeric span timestamps, which is what the default OpenTelemetry JS exporter sends. Before, a batch with them got a 400. A non-numeric string in those fields is now a 400 too instead of being skipped.
- `/eval/compare` prices each case on its own instead of the whole set as one call, so a big set no longer lands in the long-context tier. It also runs the scorer you ask for (and reports it) instead of quietly using keyword, and returns 400 for an unknown or `agent` scorer, or `embedding` with no embeddings provider. The regression webhook only compares a run against the previous run with the same scorer.
- The dashboard's Evals tab can run the consensus and embedding scorers. Saving a set from the editor keeps case ids and the tools, expected tools, rubric, patterns, schema and reference fields instead of renumbering and dropping them. The dev server proxies `/eval`.
- Eval runs now store each case's steps: the model call (model, timing, input, output, cached and reasoning tokens) and every tool call with its arguments, plus the case id. Runs saved before this have no steps and still read. `GET /api/evals/{id}` returns them, and for each case that scored under 0.8 a `baseline` pointing at the last earlier run of the same set and scorer where that case scored 0.8 or more (matched by id and input, else by exact input, within the last 50 runs).
- `seerlens eval --max-cost-increase <fraction>` fails the build when the run's cost is over the baseline's cost x (1 + fraction). `--save-baseline` now writes the cost (`costUsd`, target-model spend only); a baseline saved without it passes with a note, and the flag needs `--baseline`. Older baseline files still read.
- Run diff API: `GET /api/diff?a=&b=` lines up two runs (a trace id, or `eval:{runId}:{caseIdx}` for one stored eval case) step by step and reports totals, tool path and what changed per step. `GET /api/diff/step` returns the word-level text diff for one pair when a row is expanded. Eval runs from before 1.6 diff as answer-only.
- Costs count cached and reasoning tokens. OTLP ingest reads cache read, cache write and reasoning counts under every spelling in use (current GenAI semconv, OpenLLMetry, Vercel AI SDK) and keeps them on the span. Anthropic, OpenAI and Gemini 2.5 rows have cache read and write prices (`cachedIn` and `cacheWrite` in a pricing file), and cached tokens are priced once, whether the provider counts them inside the input or beside it. Cache prices follow the long-prompt tier. Rows without a cache price bill cached tokens at the input price, and a span with no cache data costs what it did before.
- An `invoke_agent` (or any `invoke_*`, or `create_agent`) span is stored as kind `agent`, and a trace's token and cost totals leave out an agent span when an LLM call sits below it. Before, the agent's usage and its own chat call were both added, doubling the trace. This applies to traces ingested from 1.6 on; traces stored by 1.5 keep their old totals.
- Fixed: the Vercel AI SDK's per-step container span (`agent_step`, named like "step 1") is stored as an agent span instead of an empty LLM step, so it no longer shows up as a step in diffs or adds to totals.
- Fixed: prompts sent by the .NET SDK showed a doubled role, like `user: system: ...`. The SDK now sends the messages with their roles, so they read `system: ...` and `user: ...` once. Traces already stored keep the old text.
- Fixed: `SEERLENS_RETENTION_DAYS` no longer delays startup. The first prune runs after the collector is listening and deletes in chunks.
- Fixed: `seerlens eval` printed some percentages as `100 %` and others as `80%`. They all use `100%` now.
- Fixed: the dashboard's top bar shrank when a page was taller than the window. The Evals tab sometimes opened on a sample set saying "No runs yet" when runs existed; it now opens on the set of the most recent run. The cost view's "Last 14 days" showed 15 days and now shows 14 days ending today (UTC).
- Spans also store the operation name and the request parameters (`gen_ai.request.*` plus finish reasons). Existing databases get five new span columns at startup. A 1.5.0 collector can still open a migrated file.
- `/api/cost` returns a cache hit rate for the month and per model. It's cache reads over the prompt size, capped at 100%, and blank when no span reported cache reads.
- Prices for Gemini 3.1 Pro, 3.5 Flash-Lite, 3.1 Flash-Lite and 3 Flash, and the over-200K prompt tier for Gemini 2.5 Pro. Gemini 3.8 Flash and 3.6 Flash have no row because their price changes on 2027-01-01.
- The .NET SDK and the Semantic Kernel filter send cached and reasoning token counts when the model client reports them.
- Dashboard: a run diff view at `/diff?a=&b=` (totals, tool path, aligned steps with word-level prompt and output diffs, params, swap), opened from a `diff` select mode in the trace list, "Diff with previous" on a trace, or "What changed" on a failing eval case. Cache hit rate shows per call, per trace and in the cost view, and cached and reasoning tokens show wherever tokens do.

## 1.5.0 - 09-30

- Trace totals (tokens, cost, duration) now accumulate across a trace's spans on every insert, so a trace split across several OTLP batches keeps the full total instead of the last batch overwriting it.
- OTLP ingest also reads the current GenAI semconv keys: `gen_ai.provider.name`, `gen_ai.input.messages`/`gen_ai.output.messages` (structured message arrays, rendered as readable text), and the `gen_ai.client.inference.operation.details` span event. The older `gen_ai.system`/`gen_ai.prompt`/`gen_ai.completion` keys still work.
- The .NET, Python, and JS SDKs now emit `gen_ai.provider.name` and structured `gen_ai.input.messages`/`gen_ai.output.messages`, and still send the older keys so collectors on 1.4 and earlier keep working.
- `/v1/traces` accepts OTLP/HTTP protobuf (`Content-Type: application/x-protobuf`) as well as JSON, gzip-compressed or not. Payloads that can't be decoded get a 400.
- Scheduled evals persist their last-run date, so a restart around the scheduled time doesn't trigger a second run the same day.
- The budget alert now fires right after ingest when spend crosses the cap, not only when the cost view is opened.
- Golden sets default to `~/.seerlens/evals`, seeded from the bundled sample sets the first time it's empty. `SEERLENS_EVALS_DIR` still overrides it.
- `/api/traces` clamps `limit` to 1000. Failed alert webhook calls are logged instead of dropped.
- The Docker image builds on .NET 10 again and keeps settings and golden sets in the `/data` volume.
- Dependency updates: Microsoft.Extensions.AI.* to 10.10.1, Microsoft.SemanticKernel.Abstractions to 1.80.1, Microsoft.Data.Sqlite to 10.0.12, SQLitePCLRaw.bundle_e_sqlite3 to 3.0.5, JsonSchema.Net to 9.4.0, and minor npm bumps for the dashboard.

## 1.4.0 - 06-23

- Scheduled evals: a golden set can run on its own once a day, set the time from the Settings page (or the `/api/schedules` endpoint). The run is scored and stored like a manual one, and a quality drop fires the existing regression webhook, so regressions surface without anyone remembering to look.
- Consensus scorer: `consensus` runs the LLM judge several times and averages, steadier than one verdict, and warns when the votes disagree past a threshold so a flaky judgement doesn't pass as a confident one.
- Embedding-similarity scorer: `embedding` scores cosine similarity between the answer and a case's new `reference` field. Embeddings default to the chat provider; point them elsewhere with `SEERLENS_EMBED_BASE_URL`/`_KEY`/`_MODEL` when the judge provider has no embeddings.

## 1.3.0 - 06-08

- Semantic Kernel integration: a new `Seerlens.SemanticKernel` package adds a kernel filter that traces every SK function automatically. Prompt calls become `llm` spans (model, tokens, and cost read from the connector); native functions become `tool` spans; all grouped per top-level invocation. Wire it with one line, `builder.AddSeerlens("http://localhost:5005")`, no `SeerlensTrace` calls in your code. The model is resolved from the kernel's chat service when the result metadata doesn't carry it. Multi-targets net8.0/net9.0/net10.0. See `samples/SkSample`.
- DI extension: `services.AddSeerlens(url)` on `IServiceCollection` configures the collector once at app startup. Added to `Seerlens.Sdk`.

## 1.2.0 - 06-07

- Rubric judging: the `rubric` scorer grades each criterion in a case's rubric on its own and averages them, instead of one holistic verdict.
- Two more scorers: `regex` (fraction of patterns matched, offline) and `json-schema` (the answer must parse as JSON and validate against a schema, for structured output). Available from the Evals tab and the CLI (`--scorer`).
- Moved to .NET 10. The `Seerlens` dotnet tool now requires the .NET 10 runtime (or use a self-contained binary). The `Seerlens.Sdk` package multi-targets net8.0/net9.0/net10.0, so apps on .NET 8, 9, or 10 can all use it. Older releases (1.1.0 and earlier) stay available for anyone on .NET 9.

## 1.1.0 - 06-07

- Agent evals: a third scorer, `agent`, that gives the model a case's tools, lets it call them (canned results from the golden set), and scores the call sequence against what you expected. Runs from the Evals tab or the CLI (`--scorer agent`), so you can gate CI on tool behavior.
- Refreshed model pricing and provider detection to the current lineup: OpenAI GPT-5.x and o-series, Anthropic Claude 4 family, Google Gemini 2.5, xAI Grok 4, DeepSeek, and Llama on Groq. Anything missing is one line in a `SEERLENS_PRICING_FILE`.

## 1.0.0 - 06-06

First stable release. Went from a local trace and eval viewer to a tool you can gate builds on.

- Evals in CI: `seerlens eval <set>` with a score floor, regression-vs-baseline gating, JUnit and JSON output, a `--quiet` mode, and a copy-paste GitHub Action.
- Model and prompt comparison, quality next to cost and latency.
- Author golden sets in the dashboard, and promote a real trace into a test case.
- Cost you can act on: a monthly budget with an over-budget alert, spend by model and by day, and a pricing override file.
- Agent and MCP runs shown as a step tree, with recorded-run tool-sequence scoring.
- Webhook alerts (Slack-compatible) on regression and over-budget, and JSON export of any trace or run.
- The .NET SDK now emits OTLP like the Python and JS ones.

## 0.2.0 - 06-05

- Spend by provider and model on the Traces landing view.
- Security pass: no API keys in the Docker layer, loopback-only Docker example, fixes for two malformed-input crashes with regression tests.
- Rewrote the evals docs and added a roadmap.

## 0.1.2 - 06-05

- Python and JavaScript SDKs, both over OTLP.
- Run evals from the dashboard against any OpenAI-compatible provider, scored by keyword or an LLM judge.
- Fixed the Docker image failing to start; bumped CI actions; fixed NuGet README images.

## 0.1.1 - 06-05

- OpenTelemetry (OTLP) ingest at `/v1/traces`, so any instrumented app works with no SDK.
- Eval engine: score a golden set and watch quality over time as a trend.
- Streaming responses recorded as their own span; automated NuGet publishing on release.

## 0.1.0 - 06-05

- First release. .NET SDK (`.UseSeerlens()`), the collector (SQLite, live feed, serves the dashboard), and the dashboard (trace list, waterfall, cost/tokens/latency, prompts and completions).
- Shipped as a dotnet tool and self-contained binaries, with CI and a release pipeline.
