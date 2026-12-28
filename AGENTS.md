# AGENTS.md — Noah harness

Noah is a minimalist agent harness built in C#/.NET 10. It follows the philosophy
in `minimal-agent-spec.md`: **primitives, not features**. When working in this
repository, respect the conventions below.

## Build & test

```powershell
dotnet build Noah.slnx
dotnet test Noah.slnx          # xunit suite in tests/Noah.Core.Tests
```

## Solution layout

- `src/Noah.Sdk/` — public contracts. Extensions and SDK consumers reference only this.
- `src/Noah.Core/` — engine: agent loop, context engine, session trees, tool registry,
  extension host, JSON-RPC server.
- `src/Noah.LLM/` — streaming providers (OpenAI-compatible, Azure, Anthropic, Gemini).
- `src/Noah.Scripting/` — `.csx` script extension loader.
- `src/Noah.Extensions.Builtin/` — example extension assembly (shell + fs tools).
- `src/Noah.Extensions.BusinessCentral/` — AL project inspection and compilation tools.
- `src/Noah.Cli/` — `noah.exe`: TUI / JSON / RPC modes.

## Conventions

- .NET 10, nullable enabled, file-scoped namespaces, `System.Text.Json` only
  (no Newtonsoft), records for data contracts.
- No external DI container — use `Noah.Core.Di.Container` (manual composition).
  Keep dependencies out of `Noah.Sdk`; it must stay light.
- Serialize through `NoahJson` (`Noah.Sdk.Json`) so casing/nulling is uniform.
- Providers translate the normalized `ChatMessage` model; they never leak vendor
  shapes into the core.
- New capabilities are **tools or extensions**, not core features. Register via
  `ITool`/`IExtension`; prefer `.noah/skills/<name>/SKILL.md` (or `.irl/skills/<name>/SKILL.md`) for instruction-only
  capabilities (loaded on demand via `skill_load`).
- Tools return `ToolResult`; never throw to the model. Cancellation must propagate
  via the `CancellationToken` passed to `ExecuteAsync`.
- Do not add plan modes, permission layers, sub-agent orchestrators, or background
  job systems to the core — those are user-space patterns per the spec.
