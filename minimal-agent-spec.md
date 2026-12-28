# Technical Specification: Minimalist Agent Harness (Core "Pi" Model)

This document establishes the architectural specification for a minimalist, developer-centric agent harness. Modeled after the lightweight philosophy of **Pi**, this harness rejects rigid, pre-packaged features in favor of **extensible primitives**. It prioritizes execution speed, minimal token overhead, session branchability, and on-demand context engineering.

---

## 1. System Philosophy: "Primitives, Not Features"

Traditional agent harnesses bake in complex, opinionated systems such as multi-agent orchestrators, built-in planner loops, and permission modals. This core specification mandates an **aggressive minimalist design**:

1. **No Pre-Packaged Workflows**: Complex mechanisms (e.g., plan modes, sub-agents) must not exist in the core codebase. They are instead treated as user-space additions built on top of standardized extensibility primitives.
2. **Workflow Adaptation**: The harness must adapt to the developer's existing environment and tools, rather than forcing the developer to adapt to the harness.
3. **Execution Efficiency**: The core engine must minimize runtime latency, tool-calling roundtrips, and prompt-token overhead. The harness serves as a low-overhead wrapper around LLM execution.
4. **Environment Coexistence**: The agent executes within the security and access context of the host process, relying on standard OS virtualization (e.g., containers, jail environments) for safety boundaries, rather than custom built-in permission layers.

---

## 2. Core Architecture & Interface Modes

A minimal agent harness must abstract its runtime interface to support diverse developer workflows. The system must support **four distinct operational modes**:

```
                  ┌───────────────────────────────┐
                  │      Minimal Agent Core       │
                  └───────────────┬───────────────┘
                                  │
         ┌────────────────┬───────┼────────┬────────────────┐
         │                │       │        │                │
┌────────▼───────┐ ┌──────▼───────┐│┌──────▼──────┐ ┌───────▼───────┐
│  Interactive   │ │  Print/JSON  │││     RPC     │ │      SDK      │
│     (TUI)      │ │    (CLI)     │││ (Stdio/IPC) │ │ (Programmatic)│
└────────────────┘ └───────────────┘│└────────────┘ └───────────────┘
                                    │
                        ┌───────────▼───────────┐
                        │   Local Process / OS  │
                        └───────────────────────┘
```

### 2.1 Interface Specifications
* **Interactive Mode (TUI)**: A terminal-based user interface that displays real-time agent thoughts, tool calls, and execution streams. It must support asynchronous steering (interrupting running tools or injecting user-messages mid-run).
* **Print/JSON Mode**: Optimized for non-interactive scripting. Standard output must follow structured format structures (e.g., JSONL event streams) to support CLI piping (`pi -p "query" --mode json`).
* **RPC Mode**: A raw JSON communication protocol operating over standard input/output (`stdin`/`stdout`). This enables integration into non-Node environments, IDE extensions, or external daemons.
* **SDK Mode**: A programmatic interface allowing the harness to be fully embedded inside larger applications as a standard software dependency.

---

## 3. Context Engineering Engine

To maximize model performance and keep API costs low, a minimal harness must utilize a highly optimized context engine. Instead of dumping massive static prompts into the LLM, the engine must implement **progressive disclosure** and **dynamic context management**.

```
┌────────────────────────────────────────────────────────┐
│                   Active Context Window                │
├────────────────────────────────────────────────────────┤
│ 1. Minimal System Prompt Baseline                      │
├────────────────────────────────────────────────────────┤
│ 2. Project Instructions (AGENTS.md + SYSTEM.md overrides)│
├────────────────────────────────────────────────────────┤
│ 3. On-Demand Capabilities (Loaded Skills)              │
├────────────────────────────────────────────────────────┤
│ 4. Message History (Compacted via Summary Hooks)       │
└────────────────────────────────────────────────────────┘
```

### 3.1 Context Components
* **Minimal System Prompt**: A bare-bones default prompt establishing the agent’s basic tool-calling protocol and response formatting.
* **Project Instructions (`AGENTS.md`)**: A project-level configuration file loaded automatically at startup from the working directory (or parent directories). It supplies project-specific domain rules and guidelines.
* **System Overrides (`SYSTEM.md`)**: A local file used to dynamically append to, or completely replace, the default system prompt, tailoring the agent's fundamental personality or operating rules on a per-project basis.
* **On-Demand Skills**: Instead of loading every tool description into the system prompt at startup (which degrades reasoning quality and inflates costs), the agent must support "Skills"—capability packages containing on-demand instructions and tools that are disclosed progressively to the model only when referenced.
* **Context Compaction**: An automated subsystem that triggers when the active session approaches the model’s context window limit. The core engine summarizes older messages, replacing detailed history with compacted summaries. This compaction process must be hook-driven, enabling developers to build code-aware or topic-based compaction modules.
* **Dynamic Context Hooks**: A set of interface hooks allowing external extensions to manipulate the context envelope. Extensions can inspect and modify the message list, insert synthetic context before a turn, run RAG (Retrieval-Augmented Generation) queries, or link long-term memory.

---

## 4. History Navigation & Session Trees

Rather than maintaining conversation history as a flat, linear array of messages, the minimal harness must structure session logs as **hierarchical conversation trees**.

```
         ┌── [Initial Turn] ──┐
         │                    │
  ┌──────▼──────┐      ┌──────▼──────┐
  │  Branch A   │      │  Branch B   │
  │ (Attempt 1) │      │ (Attempt 2) │
  └─────────────┘      └──────┬──────┘
                              │
                       ┌──────▼──────┐
                       │  Branch B1  │
                       │ (Refinement)│
                       └─────────────┘
```

### 4.1 Tree Navigation Specifications
* **State Branching**: The harness must write all conversation history to a single, serialized tree file. Users must be able to navigate backward to any historical transaction, fork a new path, and continue execution without altering or losing the sibling branches.
* **Interactive Tree Exploration**: A command interface (e.g., `/tree`) must allow developers to view and jump between historical branches.
* **Export and Share Utilities**: The history engine must provide standard utilities to serialize tree states into portable formats (such as HTML or raw JSON) and upload branches to secure shared repositories (like GitHub Gists) for collaborative debugging.

---

## 5. Extensibility & Runtime Primitives

The core architecture must be highly customizable, relying on a modular, hook-based plugin engine.

```
┌─────────────────────────────────────────────────────────┐
│ Real Host Environment (Process Runtime / OS)             │
│                                                         │
│  Extensions (Loaded for real)                           │
│  Tool Registry (Real hooks, standard schemas)           │
│  Session State (In-memory persistence)                  │
│                                                         │
│  ┌───────────────────────────────────────────────────┐  │
│  │                    Agent Loop                     │  │
│  │                                                   │  │
│  │   LLM API Client (streamFn Boundary)              │  │
│  │   Tool Execution Wrapper Pipeline                 │  │
│  │   User Interface Context (ctx.ui.* Events)        │  │
│  └───────────────────────────────────────────────────┘  │
└─────────────────────────────────────────────────────────┘
```

### 5.1 Extension Specifications
* **TypeScript Runtime Modules**: Extensions must be authored as standard TypeScript/JavaScript modules with full, direct access to the system terminal, keyboard events, registered tools, and UI context.
* **Standard Tool Registry**: All capabilities must register with standard input and output schemas. The model interacts with the environment exclusively by emitting structured tool requests that match these schemas.
* **Lifecycle Hooks**: To allow extensions to safely manipulate, intercept, and block operations, the runtime must emit standard synchronous lifecycle hooks:
  * `session_start` / `session_shutdown`
  * `tool_call` (intercept and inspect parameters before execution)
  * `tool_result` (modify or augment returned data before delivering it to the model)
* **UI Context Abstraction (`ctx.ui.*`)**: Extensions must be able to interact with the active user interface via programmatic abstractions (e.g., `confirm`, `select`, `input`, `notify`, `editor`). This decouples extension logic from the specific rendering layer (TUI, Web UI, or CLI).

---

## 6. Deliberate Non-Features & User-Space Patterns

By purposefully omitting high-level features from the core codebase, the minimal harness preserves flexibility. These features are instead implemented in user-space using the harness's underlying primitives:

| Omited Feature | Standard Core Alternative | Extension / User-Space Implementation Pattern |
| :--- | :--- | :--- |
| **Model Context Protocol (MCP)** | CLI-based wrappers & standard documentation | Build light CLI tools with descriptive READMEs, or load an extension that handles MCP client handshakes. |
| **Sub-Agent Orchestration** | Standard OS process management | Spawn sibling harness instances via system processes (e.g., using `tmux`), or write a dispatch extension that manages sub-process pipelines. |
| **Permission Modals** | Host-level execution containment | Run the harness process inside a lightweight Docker container or sandbox, or use a `tool_call` interceptor hook to implement custom interactive confirm flows. |
| **Plan Mode & To-Dos** | Standard project documentation | Rely on local Markdown files (e.g., `TODO.md`, `Plan.md`) which the model reads and updates via normal file-editing tools, or implement an extension that injects task-tracking UI overlays. |
| **Background Processes** | Process multiplexing | Execute background tools using terminal-multiplexer utilities (such as `tmux`), preserving direct human inspectability and manual steering. |
