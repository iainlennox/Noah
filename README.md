# Noah — Minimalist Business Central AL Agent Harness

Deep dive into components, configuration, and runtime behavior:
[`ARCHITECTURE.md`](ARCHITECTURE.md).

Noah is specialized for building Microsoft Dynamics 365 Business Central
extensions in AL. It remains a developer-centric agent harness for C#/.NET 10
built around the philosophy in
[`minimal-agent-spec.md`](minimal-agent-spec.md): **primitives, not features**.
It is a low-overhead streaming wrapper around an LLM with four interface modes,
progressive context engineering, branchable session trees, and two extension
models — no plan modes, sub-agents, permission layers, or baked-in workflows.

The specialization is deliberately thin: a Business Central system prompt, a
bundled AL workflow skill, and an `IExtension` containing AL project primitives.
The provider, loop, SDK and session machinery remain vendor- and domain-neutral.

## Capabilities

- **Streaming agent loop** — streams model output token-by-token, runs tool
  calls in a bounded loop (up to 40 iterations), and feeds results back until
  the model answers.
- **Four interface modes** — interactive TUI, machine-readable JSONL, JSON-RPC
  2.0 over stdio, and an in-process SDK (`IAgent`).
- **Streaming providers** — OpenAI-compatible, Ollama, Azure OpenAI, Anthropic
  and Google Gemini, all translated through one normalized `ChatMessage` model.
- **Reasoning & usage awareness** — reasoning/thinking deltas are surfaced
  live, and the TUI header reports provider-reported context tokens and prompt
  cache hits per turn.
- **Branchable session trees** — every turn is a node; fork from any historical
  node without disturbing siblings, render the tree, or export it as JSON/HTML.
- **Layered context engineering** — system baseline, `AGENTS.md`, `SYSTEM.md`
  overrides, on-demand skills, and hook-driven compaction when the context
  window is exceeded.
- **Skills** — instruction-only capabilities advertised by name + description
  and loaded on demand through `skill_load`.
- **Extensions** — assembly (`IExtension`) and `.csx` script extensions, plus
  `session_*` / `tool_call` / `tool_result` lifecycle hooks and a
  surface-agnostic `ctx.ui.*`.
- **Business Central agent** — scaffold, inspect, specify, review, implement and
  verify AL extensions with downloaded symbols, language-server symbol search,
  compiler diagnostics and Microsoft Learn evidence.
- **Host tools** — shell execution and filesystem read/write/list/glob.
- **Optional guardrails** — an opt-in sandbox that blocks path escapes and
  destructive shell verbs, plus a repetition guard against generation loops.
- **Autocomplete TUI** — typing `/` lists slash commands and offers inline
  completion; the header mascot animates while a request is running.
- **Plain-language activity status** — the persistent footer and tool events say
  what is happening now, such as reading AL symbols, researching Microsoft Learn,
  drafting a specification, planning, implementing, compiling or verifying.

## Business Central agent features

Run `/BusinessCentral` in the interactive TUI to activate an AL-focused agent
that carries extension work from an initial request to reviewed, compile-verified
source while keeping environment-changing operations under developer control.

- **New-project bootstrap** — in an empty directory, optionally creates a
  conservative AL extension, initializes Git, applies a target Business Central
  version and object ID range, and writes VS Code build/launch configuration.
- **Compile-ready environment check** — downloads Microsoft and AppSource
  symbols from global sources, then offers to build the starter project. The
  compiler is resolved from explicit configuration, `AL_COMPILER_PATH`, installed
  AL Language VS Code extensions, or `PATH`.
- **Project and object discovery** — reads `app.json`, workspace configuration,
  source counts and symbol-package availability, and inventories existing AL
  objects, IDs, names and extension targets before making changes.
- **Dependency-aware symbol search** — searches project and downloaded dependency
  symbols through the AL language server, with focused filters for object/member
  kind, namespace, accessibility, obsolete state and exact signatures.
- **Intent-routed existing-project work** — loads an evidence-first debugging
  workflow for reported symptoms and a specification-first workflow for defined
  features, improvements, upgrades, refactors and confirmed fixes.
- **Specification-first delivery** — for defined changes, records the original request, asks at most
  five material scope questions, produces `Docs/extension-spec.md`, and requires
  explicit review before planning implementation.
- **Visible sequential plan** — creates a reviewed implementation plan of up to
  ten independently verifiable tasks and shows live task state in the TUI while
  completing one task at a time.
- **Documentation completion gate** — appends README and changelog maintenance
  to every implementation plan and prevents workflow completion until both root
  documents reflect the implemented feature or fix.
- **Human-reviewed changes** — opens proposed source, configuration and
  documentation changes as VS Code diffs with accept/reject controls. Terminal
  confirmation remains available when the companion extension is unavailable.
- **Version-aware documentation research** — searches and fetches current
  Microsoft Learn pages before relying on unfamiliar or version-sensitive AL
  APIs, retaining the fetched material as local evidence.
- **Build and audit evidence** — compiles with structured diagnostics and can
  generate `Docs/verification-report.md`, separating documented, compiled,
  tested and unverified conclusions. Audit claims must cite an exact quotation
  from host-recorded documentation evidence.
- **Repository-confined development** — treats the current Git repository as the
  exclusive source boundary, blocks neighboring-project evidence and prevents
  shell-based edits from bypassing interactive review.
- **Up-to-date change workflows** — before work begins on an existing extension,
  requires a clean `main` or `master` branch with an upstream and performs a
  fast-forward-only pull, then creates a unique `noah/<scope>-<workflow-id>` work
  branch so specifications and source changes never land directly on the primary branch.
  If uncommitted files prevent this, Noah asks the developer to deal with them and
  blocks common shell commands that would delete, stash or commit them.
- **Safe deployment boundary** — ordinary agent work never publishes, installs,
  synchronizes schemas or upgrades data. Those Business Central environment
  changes require an explicit developer request.

## Cross-platform

Noah runs on **Windows, macOS and Linux**. It is pure managed code on `net10.0`
with no native dependencies or P/Invoke, so the same build works everywhere —
only the .NET 10 runtime is required. The default shell tool adapts to the host:
`cmd.exe` on Windows, `/bin/sh` on macOS and Linux, which is the one place where
behavior intentionally differs by OS.

## Build & test

```powershell
dotnet build Noah.slnx
dotnet test Noah.slnx
```

The CLI binary is `src/Noah.Cli/bin/Debug/net10.0/noah` (`noah.exe` on Windows; project `Noah.Cli`).

## Quick start

```powershell
# interactive TUI
noah --provider openai-compatible --model gpt-4o --api-key $env:NOAH_API_KEY

# Google Gemini (API key from Google AI Studio)
noah --provider gemini --model gemini-3.5-flash --api-key $env:GEMINI_API_KEY

# one-shot, machine-readable JSONL event stream
noah -p "summarize this repo" --mode json

# JSON-RPC 2.0 over stdio (embedding, IDE extensions, other languages)
'{"jsonrpc":"2.0","id":1,"method":"system/ping","params":{}}' | noah --mode rpc

# list the registered tool catalog
noah --list-tools
```

Run Noah from an AL extension directory (or a workspace containing one). It
can inspect `app.json`, local project instructions, `.alpackages` and AL source;
the `/BusinessCentral` command loads its bundled `business-central-al` skill.
To compile, Noah first honors `compilerPath` and `AL_COMPILER_PATH`, then looks for
`alc` in installed AL Language VS Code extensions before falling back to `PATH`.

## Business Central primitives

| Tool | Purpose |
| --- | --- |
| `al_init` | Provision a conservative starter AL project without overwriting existing files |
| `al_project` | Find an AL project and return its full manifest, source count, symbol packages and workspace configuration |
| `al_objects` | Inventory object kinds, IDs, names, extension targets and source locations; optionally filter by kind |
| `al_downloadsymbols` | Launch the installed AL MCP server and download dependencies into `.alpackages` |
| `al_symbolsearch` | Search objects and members across project source and downloaded dependencies through the AL language server |
| `al_build` | Invoke `alc`, `alc.exe` or `alc.dll` without shell interpolation and return compiler diagnostics |
| `al_test` | Run selected AL test codeunits with Microsoft `altool`, optionally publish exact packages after confirmation, record source-binding evidence, and surface results in VS Code |
| `microsoft_docs_search` | Search current official Microsoft Learn documentation through its public MCP service |
| `microsoft_docs_fetch` | Fetch an official Learn page and record host-generated citation evidence |
| `al_audit` | Write `Docs/verification-report.md` from fetched evidence and the latest recorded compiler result |

These tools do not install, upgrade or change production environments. `al_test`
can publish explicitly selected packages with `Synchronize` to a configured sandbox
or on-premises test target only after interactive developer confirmation. Other
environment-changing operations remain explicit user-space workflows.
Documentation evidence is stored locally under `.noah/evidence/` (with legacy fallback to `.irl/evidence/`); the generated
verification report is project documentation and can be committed for review.
Each audit claim must pair a fetched evidence ID with an exact supporting
quotation. `al_audit` refuses to write the report unless every quotation occurs
verbatim in the corresponding host-recorded document.

In the TUI, run `/BusinessCentral` to load the bundled shared AL skill and
switch the session to the Business Central development posture. It routes defined
changes through `business-central-change` and reported symptoms through
`business-central-debug`. Read-only reviews and upgrade-readiness assessments use
`business-central-inspect`; actual application, platform, runtime, dependency or
compatibility upgrades use the material-change-only `business-central-upgrade`
workflow. If VS Code is not
detected running, Noah asks whether to launch VS Code for the current workspace.
If the working directory is empty, Noah asks whether to provision an empty extension
and prompts for its target Business Central application version and object ID range. The
selected application version is also used for the platform target. The template includes a project `README.md` and
`CHANGELOG.md`. When application/platform versions are selected, Noah immediately
tries to download Microsoft/AppSource symbols from global sources, without a
tenant sign-in. A failed download leaves the generated project intact and reports
how to retry through `al_downloadsymbols` or VS Code. After a successful download,
Noah asks whether to compile the initial project with the AL build tools. A successful
build confirms that the local development environment is ready; declining leaves
the project and downloaded symbols intact without claiming build verification.
Non-empty directories are never modified by this flow.

When the working directory contains a root `app.json`, Noah identifies it as an
existing AL project and prompts for what to change or investigate. Clear requests
route without an extra mode question. Debugging remains read-only while gathering
evidence and does not initialize a change workflow merely for a reported symptom.
Once a defect is confirmed and the developer requests a fix, the debugging
workflow transitions into the reviewed change workflow and records the finding
with `al_bug` on the work branch.

Diagnosis and review responses distinguish scope, observed and expected behaviour,
evidence, execution path, competing explanations, conclusion and confidence,
missing evidence, and the smallest recommended next action. They remain
conversation-only unless the developer explicitly requests a persisted report;
that report is then proposed for review under `Docs/investigations/` and does not
authorize source changes.

Business Central posture treats the Git repository containing the working
directory as its exclusive local source boundary. Structured file access and AL
project tools reject paths into parent directories, neighboring repositories or
other extensions, even when the general safety guards are disabled. This keeps
unrelated implementation examples out of the model's evidence and convention
selection. When no Git repository is present, the working directory is the
boundary.

In the interactive Business Central posture, direct `fs_write` calls are routed
through `vscode_review`, and common shell-based file mutation commands are
blocked, as is `fs_edit`. Small, unambiguous edits skip specification planning but still require
approval of the exact VS Code diff before application. Material changes retain
the specification and implementation-plan workflow, followed by review of each
human-authored file. Dedicated tools continue to manage workflow state and
generated verification reports directly.

Named customer environments can be stored in the reusable user config at
`~/.noah/config.json` (with fallback to `~/.irl/config.json` or a config passed with `--config`) under
`businessCentral.environments`. When profiles are present, `/BusinessCentral`
offers a numbered selection and uses it to populate the manifest target,
publisher, runtime, default ID range and VS Code launch connection. See
`.noah/config.json.example` for the full shape.
When a customer profile does not declare `application`, provisioning asks for
the target BC version and writes both `application` and `platform`; these
dependencies tell **AL: Download Symbols** which Microsoft packages to fetch.
Use the version shown by the target environment's **Help & Support** page; Noah
derives the corresponding AL runtime from its major version.

Business Central authoring style is configured under `businessCentral.authoring`.
`codeunitHeader` accepts `project` (the default), `concise`, or `consultant`.
`requireCopyright` and `requireXmlDocumentation` independently control the
copyright banner and XML documentation requirements. The `project` profile
follows an existing repository's conventions and falls back to the concise
profile when no convention exists.

Repository workflow policy is configured under `businessCentral.git`. When
`baseBranch` is omitted, Noah derives it from the configured remote's default
branch. `pullBeforeWork` controls fast-forward synchronization, while
`allowOffline` permits a clean local base branch to proceed when its remote or
upstream is unavailable. The workflow records its base revision and prevents
reviewed writes or completion from a different branch.

Each task of an approved plan runs in a fresh conversation and is committed to the work
branch when it completes. The next conversation gets the specification, the plan and a short
summary of each finished task, and the review rules stay on. Noah continues by itself; after
a cancelled turn or a restart, type `continue`. Commits are local, include every change in the
repository (your own edits too) and leave out `.noah`, `.alpackages` and `.app` files. A failed
commit is reported and does not stop the work. Turn either off under `businessCentral.tasks`
with `"freshContext": false` or `"commit": false`.

New extension work follows a specification-first workflow. The agent records
the original request in `Docs/extension-spec.md`, asks no more than five scope
questions, and waits for explicit confirmation of the resulting specification.
It then creates `Docs/implementation-plan.md` with at most ten ordered tasks.
Both documents must pass an interactive confirm-or-request-changes review loop
before implementation can begin.
The TUI keeps that checklist in a persistent right-hand pane and updates its
markers in place as `al_workflow` starts and completes each task sequentially,
without repeating the complete list in the conversation transcript.

When the workspace already has a persisted conversation, interactive startup
asks whether to resume it or start a new session. Resuming retains the model
context and does not repeat the existing-extension starter prompt. Starting
fresh archives the previous conversation under `.noah/sessions/` (or `.irl/sessions/`) before resetting
the active `.noah/session.json`. Non-interactive JSON, RPC and Ralph modes retain
their existing deterministic session-loading behavior.

Each workflow has a stable ID and creation date. Starting a materially separate
change after completion archives the prior workflow under
`Docs/workflows/<date>-<title>-<workflow-id>/`, including its specification,
implementation plan, verification report when present, and serialized workflow
state. The root `Docs/` workflow files always describe the current change.
Noah refuses to replace unfinished work; it must be completed or explicitly
abandoned with a recorded reason before a replacement workflow can begin.

After the specification and implementation plan have been approved, Ralph mode
can continue the plan in bounded, fresh-context turns:

```powershell
noah --mode ralph --ralph-iterations 10 --ralph-max-no-progress 2
```

Each iteration works on at most one task, retains interactive `vscode_review`
approval for source changes, and starts a fresh conversation session before the
next task. It stops when all tasks are complete, a configured limit is reached,
repeated iterations make no workspace progress, an agent call fails, or the
specification or plan still needs human approval. Ralph never publishes,
installs, synchronizes or upgrades an environment. Use `-p` to add temporary
operator guidance without replacing the approved specification.

Clarification and confirmation choices are presented through `al_questions` as
arrow-key selection menus. Questions without a sensible fixed set of answers
fall back to a text-entry prompt. Before the final specification confirmation,
Noah opens `Docs/extension-spec.md` in an already-running VS Code window. It does
not start VS Code solely for this step; when VS Code is not running, the TUI asks
the user to review the document manually before choosing an answer.

No argument is required if `.noah/config.json` is present (see below). Running the
harness inside a project directory is all it takes to pick up `AGENTS.md`,
`.noah/config.json`, `.noah/skills/` and `.noah/session.json` automatically (with backwards-compatible fallback to `.irl/`).

## Interface modes

| Mode | How | Use case |
| --- | --- | --- |
| `tui` (default) | `noah` | Live streaming, slash commands, autocomplete |
| `json` | `noah -p "…" --mode json` | Scripting, piping (`\| jq .kind`), CI |
| `rpc` | `noah --mode rpc` | JSON-RPC 2.0 over stdin/stdout |
| `ralph` | `noah --mode ralph` | Bounded continuation of an approved BC implementation plan |
| SDK | `AgentBuilder` + `IAgent` | Embed the harness in a C# application |

`tui` slash commands: `/help /status /model [name] /tree /branch [id]
/new /tasks [file] /current /history /tools /skills /BusinessCentral /export [path] /save /config
/cancel /yolo /exit`. Typing `/` opens an inline command menu — filter by typing, move with
`↑`/`↓`, run with `Enter`, or complete into the buffer with `Tab`. The prompt is
a persistent text-entry area pinned to the bottom of a full-screen terminal surface.
The header stays fixed while Noah retains up to 50,000 transcript rows in its own
scrollable viewport. Use `Page Up`/`Page Down` to browse, `Ctrl+Home` for the
oldest available row, and `Ctrl+End` to return to live output; new output does not
move a viewport that is being inspected. The header shows the model, working
directory, permission mode, context/token usage, how long Noah has been running (the clock stops when a task list is finished) and persistent VS Code editor-review
connection state, while live request state remains in the bottom status row.
While fenced code is streaming—or a model-generated file write is running—the
TUI shows a compact Matrix-style rain panel made only from printable characters
in the model's actual response. It disappears when the code settles;
set `NOAH_NO_CODE_ANIMATION=1` (or `IRL_NO_CODE_ANIMATION=1`) to disable that effect. Press `Esc` while a request
is running to interrupt it.

`json` mode emits one JSON object per line: `sessionstart`, `initialprompt`,
`modelrequest`, `modelreasoning`, `modeldelta`, `toolcalldelta`, `modelmessage`,
`toolcall`, `toolresult`, `compaction`, `error`, `turnstats` and `providerchunk`
(the last two with `--debug-provider`), `sessionshutdown`, and finally `response`.

`rpc` mode implements JSON-RPC 2.0 (`system/ping`, `session/info`,
`message/send`, `message/cancel`, `tools/list`, `skills/list`, `session/branch`,
`session/tree`, `session/export`, `session/save`). Requests are dispatched
concurrently so `message/cancel` can interrupt a running `message/send`. Full
methods:

```
system/ping, system/version
session/info, session/branch, session/tree, session/navigate,
session/export, session/save
message/send,   message/cancel
tools/list,     skills/list
```

Live agent events stream out as `message/event` notifications while a
`message/send` runs.

## Providers

Providers translate a normalized `ChatMessage` model to each vendor wire format;
they never leak vendor shapes into the core.

| `--provider` | Endpoint | Notes |
| --- | --- | --- |
| `openai-compatible` | `{baseUrl}/v1/chat/completions` | OpenAI, Ollama, vLLM, LM Studio, Groq |
| `ollama` | `{baseUrl}/api/chat` | Ollama's native wire — reliable tool names for local models |
| `azure` | `{baseUrl}/openai/deployments/{deployment}/chat/completions?api-version=` | `api-key` header |
| `anthropic` | `{baseUrl}/v1/messages` | tool_result folding handled automatically |
| `gemini` | `{baseUrl}/v1beta/models/{model}:streamGenerateContent?alt=sse` | Google Gemini; functionResponse folding handled automatically |

### Multiple models (rubber-ducking)

Define named profiles in `.noah/config.json` (or `.irl/config.json`) and switch between them at runtime.
Each profile inherits the top-level settings and can override provider, model,
endpoint, key and sampling — so the two models may be different vendors.

```json
{
  "provider": "anthropic",
  "model": "claude-sonnet-4",
  "consultModel": "duck",
  "models": {
    "duck": { "provider": "gemini", "model": "gemini-3.5-flash", "apiKeyEnv": "GEMINI_API_KEY" },
    "fast": "claude-haiku"
  }
}
```

- `/model` lists the profiles and marks the active one; `/model <name>` switches
  (a bare model id switches within the current provider). `--model <name>` selects
  a profile at startup.
- `extraBody`, at the top level or in a profile, adds fields to every request sent to an
  OpenAI-compatible server, for options only that server has. For example,
  `"extraBody": { "reasoning_effort": "low" }`. Fields Noah sets itself are not replaced.
- `consult_model` lets the active model ask another profile for a critique or
  second opinion and get the reply back inline. It defaults to `consultModel`,
  then to the first profile that is not active. If that provider returns a transient
  HTTP error (408, 429, 500, 502, 503 or 504), Noah tries the active model once and
  labels the result as a fallback rather than a second opinion.
- `consult_model` takes an optional `role` selecting a review framing. Core ships
  a generic `review`; the Business Central extension adds `spec-review` and
  `code-review`. An explicit `system` argument overrides the role.
- `switch_model` lets the model move itself to another profile for later turns.

## Configuration

Precedence: built-in defaults `<` `.noah/config.json` (or `.irl/config.json`) `<` `--config <file>` `<`
environment `<` flags.

```powershell
-p, --prompt <text>       # one-shot prompt
--prompt-file <file.md>   # prompt relative to launch directory, or bundled prompt name
--mode <tui|json|rpc|ralph|debug> # interface mode (default tui)
--debug-runs <int>        # repeat the same prompt in debug mode (default 1)
--debug-business-central  # preload BC posture and launch a session-trusted VS Code
--debug-bc-profile <name> # saved profile selector (default Contoso)
--debug-bc-application <version> # fallback profile application (default 28.2.0.0)
--provider <openai-compatible|azure|anthropic|gemini|ollama>
--model <name>            # or NOAH_MODEL / IRL_MODEL
--base-url <url>          # or NOAH_BASE_URL / IRL_BASE_URL
--api-key <key>           # or NOAH_API_KEY / IRL_API_KEY
--azure-deployment <name>
--azure-api-version <ver>
--consult-model <name>    # default profile for consult_model
--temperature <float>
--max-tokens <int>        # max output tokens per model call
--max-auto-output-tokens <int> # empty-truncation retry ceiling (default 32768)
--max-output-retries <int> # automatic empty-truncation retries (default 2)
--max-iterations <int>    # max model/tool round-trips per user turn
--ralph-iterations <int>  # max fresh Ralph turns (default 10)
--ralph-max-no-progress <int> # stop after unchanged turns (default 2)
--context-window <tokens> # compaction threshold
--context-limit <tokens>  # model's hard limit; workflows cannot raise it
--timeout <seconds>
--header <name:value>     # repeatable: extra provider request header
--extensions <dir>        # repeatable: load IExtension assemblies
--scripts <dir>           # repeatable: load .csx script extensions
--skill-root <dir>        # default <cwd>/.noah/skills
--tree <path>             # default <cwd>/.noah/session.json
--cwd <dir>
--list-tools              # print the registered tool catalog and exit
--no-tools                # withhold tool schemas from the model (advice-only);
                          # for models whose tool calling is unreliable
--debug-provider          # surface raw stream chunks and per-turn token stats
--log [path]              # log harness activity, tool calls and results
                          # (default: <cwd>/.noah/activity.log; .jsonl supported)
--log-file <path>         # alias for --log <path>
--config <path.json>
```

### Repeatable Business Central end-to-end diagnostic

Debug mode loads a prompt from Markdown, enables raw provider diagnostics, writes
`.noah/debug.jsonl`, and emits JSONL run boundaries. Repeated runs deliberately share
the workspace but branch from the same conversation baseline, so the bundled
idempotent diagnostic checks both initial creation and safe reuse without a previous
answer influencing the next run.

From an empty test directory, run the bundled prompt by name:

```powershell
noah debug --prompt-file business-central-e2e --debug-runs 3
```

To exercise Business Central activation and the VS Code bridge as part of the
same automated harness test, add `--debug-business-central`. This explicit debug
option loads the Business Central system posture and skill, enables repository
confinement and the review policy, launches VS Code with workspace trust disabled
for that editor session, and selects the bundled E2E prompt when no prompt option
is supplied. It selects the saved profile whose name uniquely matches `Contoso`
(use `--debug-bc-profile` for another one) and
passes its defaults into the agent-driven workflow. The prompt then exercises the
real lifecycle: specification and plan approval, reviewed application and test
extension changes, compilation, confirmed sandbox publishing, remote AL tests and
verification evidence. Debug mode remains interactive for decisions and approvals.
When the saved profile has no application version, debug mode uses
`28.2.0.0`; override that with `--debug-bc-application`. It does not
auto-approve source diffs, publishing, deployment, or other environment changes.

```powershell
noah debug --debug-business-central --debug-runs 3
```

When running an uninstalled development build, the source prompt can also be passed
by absolute path with `--prompt-file`. The prompt is stored at
`prompts/business-central-e2e.md`. It permits publishing only the confirmed current
build artifacts to the selected non-production sandbox and never permits a
Git push.

Set `"tools": false` in a config file for the same effect. Use `--no-tools`
with small local models (e.g. some quantized Gemma builds) that emit malformed
tool names and would otherwise loop retrying them.

See `.noah/config.json.example` inside this repo for a self-documenting template.

## Context engineering

The agent composes a layered context per turn:

1. Minimal system prompt baseline
2. Project instructions from the nearest `AGENTS.md` (walk-up discovery)
3. `SYSTEM.md` overrides — content appended, or `#replace` at the top means
   replace the baseline entirely
4. Skills catalog — name + description only; full instructions load on demand
   through the `skill_load` tool
5. Message history, compacted when the estimate crosses `--context-window`

Compaction is hook-driven (`IContextCompactor`): a summarizing compactor is
preferred and a truncating compactor is the fallback. Dynamic context hooks
(`IContextTransformer`) can inject RAG snippets, long-term memory, or synthetic
context before any turn.

The bundled Business Central workflow starts new extension plans with a 256k
compaction threshold. When the selected model supports it, `al_workflow` can
raise `contextWindowTokens` during initialization or planning for larger scopes;
it never reduces a larger active setting. The general `contextWindow` value in
`.noah/config.json` and `--context-window` remain the baseline for other work.

For models with a small context, such as local ones, set `contextLimit` (or
`--context-limit`) to the size the server actually provides. Workflows cannot
raise the threshold past it, and history is compacted until the system prompt,
tool schemas, history and reserved output fit together. Compaction then aims for
half the limit, so that a local model does not have to read its whole prompt again
after every few tool calls, and it keeps your current request word for word. The summary lists the
files already read with the names and signatures later work needs. Noah asks for the summary
as the next message of the same conversation, so a model with a prompt cache does not read
it all again, and later turns carry on from the condensed version. The saved session keeps
every message. A single
tool result larger than a quarter of the limit, such as a long build log, is shortened
to its start and end for the model; `/details` still shows all of it. Set the limit per profile under `models`; profiles that use a different model do not inherit it.

A model request that fails because the connection dropped or the server is busy or
restarting is tried again after 2, 10, 30 and 60 seconds, including when the error arrives
partway through a reply; a request that timed out is tried once more. The session is saved after every step, so an error, a cancelled turn or a
closed window loses at most the step in progress.

## Skills

A skill is a directory with a `SKILL.md`:

```
.noah/skills/<name>/SKILL.md
```

The catalog line (name: description) is always visible to the model; the full
instructions are disclosed only when the model calls `skill_load`. The repo
ships a sample `code-review` skill. The CLI also bundles the shared
`business-central-al` guidance and the routed `business-central-change` and
`business-central-debug` workflows.

## Extensions

### Assembly extensions
Implement `IExtension` in a class library referencing `Noah.Sdk`, then load its
directory with `--extensions <dir>`:

```csharp
public sealed class MyExtension : IExtension
{
    public string Name => "my";
    public string Description => "…";
    public void Initialize(ExtensionContext context)
    {
        context.Tools.Register(new MyTool());
        context.Hooks.OnToolResult((args, ct) => Task.FromResult(args));
    }
}
```

`ExtensionContext` gives access to `Tools`, `Hooks`, `UserInterface`, `Services`
and the `WorkingDirectory`. `Noah.Extensions.Builtin` supplies shell and filesystem
tools; `Noah.Extensions.BusinessCentral` is the domain extension. Both are loaded
by the CLI.

### Script extensions
Drop `.csx` files in a directory and pass `--scripts <dir>`. Scripts have
`System.Text.Json`, `Noah.Sdk.*` and `Noah.Scripting` in scope and reach the
harness through `ScriptGlobals.Current`:

```csharp
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Noah.Sdk.Tools;

public sealed class HelloTool : ITool
{
    public ToolSchema Schema { get; } = new("script.hello", "Says hello.");
    public Task<ToolResult> ExecuteAsync(ToolContext context, JsonElement arguments, CancellationToken ct)
        => Task.FromResult(ToolResult.Ok("hello from a script extension!"));
}

ScriptGlobals.Current.AddTool(new HelloTool());
```

### Lifecycle hooks
```
session_start / session_shutdown      (Noah.Sdk.Hooks)
tool_call    — inspect/intercept params before execution
tool_result  — modify/augment the result delivered to the model
```

### ctx.ui.*
`IUserInterface` (`ConfirmAsync`, `InputAsync`, `SelectAsync`, `NotifyAsync`,
`EditAsync`) decouples extensions and tools from the active rendering surface —
the TUI, CLI, RPC or headless modes each provide their own implementation.

## Built-in tools

The CLI always loads the reference extension, which registers:

| Tool | Purpose |
| --- | --- |
| `shell_exec` | Run a command in the host shell; returns the exit code and output, with routine and repeated `dotnet` lines left out |
| `fs_read` | Read a UTF-8 text file, or only a range of its lines |
| `fs_write` | Write a whole UTF-8 text file, creating directories as needed |
| `fs_edit` | Replace exact text in an existing file, without writing the rest of it again |
| `fs_list` | List a directory: folders, and files with their size |
| `fs_glob` | Find files matching a glob (e.g. `**/*.cs`, `*.md`), skipping build output |
| `fs_search` | Find text in files with a regular expression; returns matching lines and their numbers |
| `vscode_review` | Open current/proposed content as a VS Code diff, then ask before applying it |
| `skill_load` | Load the full instructions for a skill by name |
| `consult_model` | Ask a second configured model profile for a critique, second opinion or answer (rubber-ducking) |
| `switch_model` | Switch the active model to a named profile from configuration for subsequent requests |
| `util_now` | Current UTC/local time |
| `guard_blocked` | Internal: reports a call blocked by the guardrails |

When a command is piped into `tail`, `grep` or a similar filter, the exit code reported is
that of the command that failed, not of the filter. When a C# build cannot find a .NET type,
Noah adds its exact spelling and namespace, taken from the installed .NET files.

These tools give the model plain text rather than JSON, which takes about 10% fewer tokens.

The Business Central tools are described to the model only when the folder holds an AL
project (`app.json`, an `.al` file up to three levels down, or a saved workflow) or once a
Business Central skill is loaded. Elsewhere this leaves about 4,000 more tokens of context
for the work. `--list-tools` always shows every tool.
| `al_init` | Create a starter AL extension project without overwriting existing files |
| `al_project` | Inspect the AL manifest, workspace and downloaded symbols |
| `al_objects` | Inventory AL object declarations and extension targets |
| `al_downloadsymbols` | Download compiler dependency symbols through the installed AL MCP server |
| `al_symbolsearch` | Search project and dependency objects, members and exact signatures through the AL language server |
| `al_build` | Compile the project and return AL compiler diagnostics |
| `al_test` | Run selected Business Central AL tests and record source-bound results |
| `al_bug` | Record the next numbered, evidence-supported finding under `Docs/bugs` |
| `microsoft_docs_search` | Search current official Microsoft Learn documentation |
| `microsoft_docs_fetch` | Fetch a Learn page and record citation evidence |
| `al_audit` | Generate an evidence-backed AL verification report |
| `al_workflow` | Persist and archive specifications and sequential implementation checklists |
| `al_questions` | Present clarification, document-review and feedback questions in the TUI |

`vscode_review` uses the companion extension in `integrations/vscode-review` to
show **Accept Noah Change** and **Reject Noah Change** actions in the diff editor.
If the extension is not installed, closing the diff falls back to confirmation
in the terminal. On TUI startup, Noah performs a one-time handshake with an
already-running VS Code instance and reports whether this connection succeeded;
the startup probe never starts VS Code itself. When no VS Code window has the project
open, Noah asks at startup whether to open it, and VS Code then asks whether you trust
a folder it has not seen before. When activating `/BusinessCentral`,
Noah prompts the developer whether to launch VS Code if it is not currently running.

While `fs_write` or `fs_edit` runs in the TUI, a connected VS Code window with the same
project folder open shows the file as the model writes it, in a read-only editor, then
switches to the saved file. Set `noahReview.followEdits` to `false` in VS Code to turn
this off. Files changed by shell commands are not shown.

When reviewed Markdown contains fenced `mermaid` blocks, the companion extension
automatically opens VS Code's built-in rendered Markdown preview beside the source
diff. The preview updates as the proposed document is saved, while Accept/Reject
continues to control whether the complete document is applied.

Tools never throw to the model — a failure returns a `ToolResult` the model can
read and recover from.

## Guardrails

Two safety rails ship in the core:

- **Sandbox** (off by default) — when enabled, a `tool_call` hook blocks
  filesystem access that escapes the session directory and destructive shell
  verbs, re-routing the call to `guard_blocked` so the model gets a recoverable
  error instead of crashing the loop. Toggle per session with `/yolo`; the
  header shows the current mode.
- **Repetition guard** (on by default) — aborts a turn when the same substantial
  text block is generated repeatedly, so a looping model cannot burn the whole
  output budget.

## Task lists

`/tasks` works through the tick boxes in any Markdown file and gives every task a
fresh context, which suits models with a small window:

```text
/tasks Docs/spec.md                              # asks how to check each task
/tasks Docs/spec.md --check dotnet test
/tasks Docs/spec.md --auto --check dotnet test   # does not ask between tasks
/tasks Docs/spec.md --auto --commit              # also commits each finished task
```

Tasks are lines such as `- [ ] **1.2** Add the login page` or `- [ ] 3. Add tests`.
When any tick box is numbered, unnumbered ones (acceptance lists, for example) are
ignored. When none are, every tick box is a task. The list appears in the right-hand
pane when the terminal is at least 85 columns wide.

For each task Noah archives the conversation, clears the context and sends the task
with short notes from the tasks before it. The model calls `task_complete` when it is
done. Noah then runs the check and ticks the box only if it passes, so boxes the
model ticks itself are put back. `--check` takes the rest of the line and defaults to
a suggestion based on the project.

If the file has a section about how to do the work, Noah puts it in every task's opening
message, so the model cannot miss it. It looks for headings such as `Rules for every task`,
`Instructions`, `Guidelines` or `How to work from this spec`. Headings such as `Business
rules` describe the product, so the model reads those from the file. Keep the rules short:
they are sent with every task, and are cut at about 4,000 characters.

If the model has just run exactly this check itself, it passed and no file has changed since,
Noah does not run it again. `/tasks done` always runs it.

Each finished task shows how long Noah worked on it, in the pane and in `/tasks`. A line
below it gives the tokens the model read and wrote and how fast, which tells a long task
from a slow model. The times of every reply are also in `.noah/session.json`. Time
between turns and time with Noah closed is not counted. Business Central tasks show the
time from start to completion instead, which includes waiting for you.

If a task goes 20 tool calls without changing a file, Noah tells the model to write the
next one, and repeats that every 10 calls. This matters most with a small context, where
reading the whole project before writing pushes out what was read first.

If a command or check fails the same way as an earlier attempt at the task, Noah tells the
model that its fix did not work and to look for the cause.

| Command | Effect |
| --- | --- |
| `/tasks` | Show the list, the check and progress |
| `/tasks next` | Start the first unfinished task with a fresh context |
| `/tasks done` | Run the check yourself, tick the task if it passes and move on |
| `/tasks auto [off]` | Start tasks without asking, or ask again |
| `/tasks commit [off]` | Commit each finished task to git, or stop doing so |
| `/tasks stop` | Close the list and keep the conversation |

With `--commit`, or after `/tasks commit`, Noah commits every change in the working
directory once a task's check passes, so each task can be undone separately. This
includes edits you made yourself and any new file that `.gitignore` does not cover, so
list files with secrets there first. Noah's own `.noah` folder is left out, git hooks
still run, and nothing is pushed. If a commit fails, Noah says why and carries on.

In automatic mode Noah asks the model to carry on when it stops early. It hands back
to you when a turn is cancelled or fails, the check fails five times, nothing in the
project changes, or a task takes more than five extra turns. Progress is kept in
`.noah/tasks.json`, so a list can be continued after restarting Noah: type `continue`. The Business
Central workflow keeps its own list and approvals.

## Session trees

Every turn is a node in a hierarchical session tree `.noah/session.json`
(user message + all assistant/tool messages it produced). `/branch <nodeId>`
navates to a historical node and forks a new path without touching siblings
(tree rendering via `/tree`, export via `/export [path.json|path.html]`).
`/new` archives a non-empty conversation under `.noah/sessions/` (or `.irl/sessions/`), clears the
active tree, rotates the runtime session ID and immediately persists the fresh
session. It also returns the TUI to general posture; run `/BusinessCentral`
again when the new conversation is for AL development.

## SDK mode

```csharp
using Noah.Core.Agent;
using Noah.LLM;
using Noah.Sdk.LLM;

var options = new LlmProviderOptions { Model = "gpt-4o", ApiKey = "…" };
var agent = new AgentBuilder
{
    WorkingDirectory = "/some/repo",
    LlmClient = LlmClientFactory.Create(options),
    Options = options,
}.Build();

agent.Subscribe(e => Console.WriteLine($"{e.Kind}: {e.Text}"));
var response = await agent.SendAsync("what changed today?");
await agent.DisposeAsync();
```

## Project layout

```
src/Noah.Sdk/                  contracts (SDK consumers reference only this)
src/Noah.Core/                 agent loop, context engine, session trees, RPC
src/Noah.LLM/                  streaming providers
src/Noah.Scripting/            .csx extension loader
src/Noah.Extensions.Builtin/   shell and filesystem extension assembly
src/Noah.Extensions.BusinessCentral/  Business Central AL primitives
src/Noah.Cli/                  noah (TUI / JSON / RPC)
tests/Noah.Core.Tests/         xunit suite
```

## Deliberate non-features

Per the spec, no MCP, sub-agent orchestrators, permission prompts, plan mode,
or background job system live in the core. They are user-space patterns:
extensions, `.csx` scripts, skills, standard process containment, and the
lifecycle hooks above.

## Conventions for contributors

See [`AGENTS.md`](AGENTS.md) — nullable on, `System.Text.Json` only, records for
data contracts, no external DI container, `NoahJson` for everything that crosses
the boundary, tools never throw to the model, and capabilities are tools or
skills, not core features.
