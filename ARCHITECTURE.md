# Noah — How the Business Central Harness Works

A high-level walkthrough of the Noah agent harness: its architecture, components,
configuration, and runtime behavior. For build/test/quick-start, see
[`README.md`](README.md); for the design philosophy, see
[`minimal-agent-spec.md`](minimal-agent-spec.md).

---

## 1. Mental model

Noah is a thin, streaming wrapper around an LLM, specialized at the composition
edge for Business Central AL development. It is not an opinionated
"agent platform": the core provides **primitives** (a loop, a context engine, a
session tree, a tool registry, extension points, a lifecycle) and every
higher-level behavior is either a tool, an extension, a skill, or a user-space
pattern.

```
     TUI / JSON / RPC / SDK ── modes the user drives ──►
                      │
              ┌───────▼────────┐
              │    Agent loop    │  1. gather context
              │  (per turn)      │  2. stream one LLM call
              └───────┬──────────┘  3. run any tool calls produced
                      │             4. repeat until the model stops
        ┌─────────────┼────────────────────┐
        ▼             ▼                    ▼
  ContextEngine   ToolRegistry        SessionTree
  (system layer,  (fs_*, shell_exec,   (branchable history
   compaction,     skill_load, ...)     persisted to .json)
   transformers)
        │
   ┌────▼───────────────────────────────┐
   │ Noah.LLM providers                 │
   │ openai-compatible · azure · ollama │
   │ anthropic · gemini (streaming/SSE, │
   │ tool use)                          │
   └────────────────────────────────────┘
```

---

## 2. Components

| Component | Project | Responsibility |
| --- | --- | --- |
| **Contracts (SDK)** | `Noah.Sdk` | `ChatMessage`, `ToolSchema`, `ToolCall`, `ToolResult`, `ITool`, `IExtension`, `IUserInterface` (`ctx.ui.*`), lifecycle hooks, context compactor/transformer interfaces, `IAgent`, `NoahJson`. **SDK consumers and extensions reference only this.** |
| **Agent loop** | `Noah.Core` | The turn pipeline — see §3. |
| **Context engine** | `Noah.Core` | Builds the layered system prompt, applies dynamic context transformers, triggers compaction near the token ceiling. |
| **Session tree** | `Noah.Core` | Hierarchical conversation store: every turn is a node; `/branch` forks a path and preserves siblings. Persisted to `.noah/session.json` (with `.irl/session.json` fallback). |
| **Tool registry** | `Noah.Core` | Name-keyed `ITool` store; the only way the model touches the host. |
| **Lifecycle hooks** | `Noah.Core` | `session_start`, `session_shutdown`, `tool_call` (intercept), `tool_result` (augment). |
| **Guards** | `Noah.Core` | Off-by-default safety rail (`/yolo`). Intercepts `tool_call` to block path escapes and destructive shell verbs. See §7. |
| **Extension host** | `Noah.Core` | Loads `IExtension` assemblies and `.csx` scripts into a live session. |
| **RPC server** | `Noah.Core` | JSON-RPC 2.0 over stdio (`message/send`, `message/cancel`, `session/*`, `tools/list`, …). |
| **Providers** | `Noah.LLM` | OpenAI-compatible, Azure OpenAI, Anthropic, Google Gemini, and native Ollama streaming clients. |
| **Model catalog** | `Noah.Sdk` | Named provider profiles with a lazy per-profile client cache, plus a consult-role registry that extensions extend; powers `/model`, `consult_model` and `switch_model`. |
| **Scripting** | `Noah.Scripting` | C# script (`*.csx`) extension loader (Roslyn). |
| **Built-in tools** | `Noah.Extensions.Builtin` | `shell_exec`, `fs_read`, `fs_write`, `fs_edit`, `fs_list`, `fs_glob`, `fs_search`. |
| **Business Central extension** | `Noah.Extensions.BusinessCentral` | AL project scaffolding, intent-routed change/debug workflows, object and dependency-symbol inspection, and compiler invocation (`al_init`, `al_workflow`, `al_project`, `al_objects`, `al_symbolsearch`, `al_build`). |
| **CLI** | `Noah.Cli` | `noah`: TUI / JSON / RPC mode dispatch, config loading, Spectre UI. |

---

## 3. The agent loop (one `SendAsync`)

```text
SendAsync(messages)
  ├─ start: prepend the new user message to the session-tree history
  │
  └─ repeat until the model emits no tool calls (max 40 iterations):
      1. Compaction check   token estimate > context window → run compactors
      2. Prepare context    [system layer] + transformers(history)
      3. Call provider      stream one response (text + tool calls)
      4. Sanitize tool names (provider schema-safe: [a-zA-Z0-9_-])
      5. If tool calls:
           for each:
             tool_call hook   → inspect / rewrite / block (guards live here)
             resolve tool     → execute, or "not registered" error
             tool_result hook → augment the result
             append tool result to history
           repeat from (1)
      6. Else: final assistant message → return
  └─ persist the turn into the session tree
```

Design points:

- **Tools never throw to the model.** Execution errors become `ToolResult.Fail`
  text the model can read and recover from. Cancellation propagates via the
  `CancellationToken` passed to `ExecuteAsync`.
- **Blocked calls are recoverable.** The guard rerroutes a blocked tool call to
  a `guard_blocked` tool that returns an error the model can adapt to.
- **Streaming everywhere.** Providers yield content deltas (and reasoning
  deltas) through a single `streamFn` boundary; the TUI renders them live with
  animations, while JSON/RPC emit structured events.

---

## 4. Context engineering

Each LLM call gets a layered prompt:

```text
1. Minimal system prompt baseline        (or SYSTEM.md / config systemPrompt / #replace)
2. Project instructions                   nearest AGENTS.md (walk-up discovery)
3. On-demand capabilities catalog         .noah/skills/*/SKILL.md — name+description only (with .irl/skills fallback)
4. Message history                        compacted when it approaches the window
```

- **Progressive disclosure**: full skill instructions are only loaded when the
  model asks, via the `skill_load` tool.
- **Compaction is hook-driven** (`IContextCompactor`): a summarizing compactor
  is preferred (it asks the model to compress the oldest half), a truncating
  compactor is the fallback. When the model's hard limit is known, repeated tool
  results are dropped first, then history is compacted to about half the limit.
  The summary request is itself shortened to fit, and a failed summary is
  reported to the model instead of passing silently.
- **Dynamic context hooks** (`IContextTransformer`) can inject RAG/memory/
  synthetic context before a turn.
- Because the system layer, tool schemas, and history prefix are deterministic
  across turns, provider prompt caches (OpenAI/Azure/DeepSeek automatic,
  Anthropic `cache_control` breakpoints, Ollama KV) hit effectively.

---

## 5. Configuration & settings

### 5.1 Resolution order

```text
built-in defaults
  <  .noah/config.json      (project — working directory; fallback .irl/config.json)
  <  ~/.noah/config.json    (user-level fallback; fallback ~/.irl/config.json)
  <  --config <file>
  <  environment (NOAH_*, fallback IRL_*)
  <  CLI flags
```

A config file is self-documenting; see `.noah/config.json.example`. The value of
`apiKeyEnv` names an environment variable that holds the actual secret — keys
are never required to live in files.

### 5.2 Settings reference

| Setting | Config key / flag | Meaning |
| --- | --- | --- |
| Provider | `provider` / `--provider` | `openai-compatible`, `azure`, `anthropic`, `gemini`, `ollama` |
| Model | `model` / `--model` / `NOAH_MODEL` | model id, deployment or profile name (or `IRL_MODEL`) |
| Model profiles | `models` | named provider overrides, switchable at runtime with `/model` |
| Consult model | `consultModel` / `--consult-model` | default profile for `consult_model` |
| Endpoint | `baseUrl` / `--base-url` / `NOAH_BASE_URL` | provider base URL (or `IRL_BASE_URL`) |
| Key | `apiKey` / `apiKeyEnv` / `--api-key` / `NOAH_API_KEY` | secret source (or `IRL_API_KEY`) |
| Azure API version | `azureApiVersion` / `--azure-api-version` | Azure wire version |
| Temperature | `temperature` / `--temperature` | sampling temperature |
| Max output tokens | `maxTokens` / `--max-tokens` | per-call cap |
| Context window | `contextWindow` / `--context-window` | compaction trigger |
| Context limit | `contextLimit` / `--context-limit` | model's hard limit, prompt plus output; caps the window |
| Timeout | `timeoutSeconds` / `--timeout` | provider timeout |
| Tools exposure | `tools: false` / `--no-tools` | withhold tool schemas (advice-only) |
| System prompt override | `systemPrompt` / `--system-prompt` | replace baseline |
| Session file | `--tree <path>` | default `<cwd>/.noah/session.json` (fallback `.irl/session.json`) |
| Skills root | `--skill-root` | default `<cwd>/.noah/skills` (fallback `.irl/skills`) |
| Extensions | `--extensions <dir>` | DLL `IExtension` load dirs (repeatable) |
| Scripts | `--scripts <dir>` | `.csx` load dirs (repeatable) |
| Working dir | `--cwd <dir>` | anchor directory (tools, discovery, session) |

### 5.3 Per-project conventions

```text
<project>/
  AGENTS.md            project instructions (walk-up from the working dir)
  SYSTEM.md            local system-prompt override; prefix content with "#replace" to replace baseline
  .noah/config.json    provider/settings (or legacy .irl/config.json)
  .noah/session.json   the session tree (auto-persisted; or legacy .irl/session.json)
  .noah/skills/<name>/SKILL.md   on-demand skill packages (or legacy .irl/skills/...)
```

---

## 6. Interface modes

| Mode | Invocation | Notes |
| --- | --- | --- |
| **TUI** | `noah` | Interactive, animated streaming, a persistent bottom text-entry area with output scrolling above it, slash commands, `/yolo` guards, async steering (`Esc` cancels). |
| **JSON** | `noah -p "…" --mode json` | JSONL event stream on stdout (`sessionstart`, `initialprompt`, `modelrequest`, `modelreasoning`, `modeldelta`, `toolcalldelta`, `modelmessage`, `toolcall`, `toolresult`, `compaction`, `error`, `turnstats`, `providerchunk`, `sessionshutdown`, `response`). |
| **RPC** | `noah --mode rpc` | JSON-RPC 2.0 over stdio; concurrent dispatch so `message/cancel` can interrupt `message/send`. |
| **Ralph** | `noah --mode ralph` | Bounded continuation of an approved BC implementation plan across fresh sessions. |
| **SDK** | `AgentBuilder` + `IAgent` | Embed the harness as a library (see README example). |

TUI slash commands: `/help /status /model [name] /tree /branch [id] /new /tasks [file] /current /history /tools /skills
/BusinessCentral /export [path] /save /config /cancel /yolo /exit`.

---

## 7. Guards & safety

**Off by default.** The spec explicitly keeps permission layers out of the core;
safety defaults to process containment. When enabled with `/yolo`, a
`tool_call` interceptor blocks:

- `shell_exec` commands that use destructive verbs (`del`, `rd`, `rmdir`, `rm`,
  `Remove-Item`, `format`, `wipe`, …) — deletes are refused.
- any `shell_exec` `cwd` that resolves outside the session directory.
- `fs_read`/`fs_write`/`fs_edit`/`fs_list`/`fs_glob`/`fs_search` paths that escape the working
  directory (absolute or `..`).

Blocked calls reroute to the `guard_blocked` tool, so the agent sees a
recoverable error. `/yolo` toggles on/off and reports status; guard state also
shows in the startup banner and `/config`. JSON/RPC/session behavior is
unaffected.

For hard containment, run Noah inside Docker/WSL/sandbox — no guard code is
needed at all.

---

## 8. Extending

- **Tools**: implement `ITool` (name must match `[a-zA-Z0-9_-]`), register via
  an extension or script.
- **DLL extensions**: implement `IExtension` against `Noah.Sdk`; load with
  `--extensions <dir>` or embed via `AgentBuilder`.
- **Script extensions**: `.csx` files loaded with `--scripts <dir>`, using
  `ScriptGlobals.Current.AddTool(...)` to reach the harness.
- **Skills**: add `.noah/skills/<name>/SKILL.md` (or `.irl/skills/<name>/SKILL.md`); discovered on demand.
- **Hooks**: `OnToolCall` (inspect/rewrite/block), `OnToolResult` (augment),
  `OnSessionStart/Shutdown`.

## 9. Non-features (by design)

No MCP, sub-agent orchestrator, plan mode, todo tracking, or background job
system in the core. Those are user-space patterns: extensions, scripts, skills,
standard OS process management, and the hooks above.

The `/tasks` command is one of those patterns: `Noah.Extensions.Builtin/Tasks` holds
the file format, state and `task_complete` tool, and the TUI drives fresh sessions.
A `tool_result` hook tells the model to start writing when a task only reads.
The core knows nothing about tasks.
