# Glacier Studio Architecture (`v1.5.0`)

`Glacier.Studio` (**Glacier Software**) hosts a modular Blazor component tree inside a Photino WebView2 desktop shell (`Program.cs`), calling Glacier compute, graph, memory, document-AST, and intent-routing libraries in process without a local proxy daemon.

![Glacier.Studio Architecture](../assets/architecture.jpg)

## 1. Component Topology & UI Modularization

`GlacierStudioMain.razor` orchestrates `GlacierStudioState`, `GlacierAgentEngine`, `GlacierRuntimeLauncherService`, and `wwwroot/js/studioInterop.js` across five UI folders:

| Folder | Key Components | Responsibility |
| :--- | :--- | :--- |
| `Components/Sidebar/` | `StudioSidebar.razor` | `GlacierBrandMark` crest header, thread list, search filter, inline rename, Setup button |
| `Components/Chat/` | `ChatPanel.razor`, `MessageTurnCard.razor`, `ToolApprovalBanner.razor`, `ChatComposer.razor` | Workspace switcher, Strix Team pill, turn grouping, `Regenerate` / `Edit & Replay`, approval gate, composer chips (`Target`, `Ask/Auto`, `Direct/Team N×`, `Think/Fast`, `Context`, `@file`, `/skill`) |
| `Components/Drawer/` | `RightInspectorDrawer.razor`, `AgentsTeamTab.razor`, `DocumentPreviewTab.razor`, `TerminalTab.razor`, `KnowledgeGraphTab.razor`, `SystemCockpitTab.razor` | 3+2 inspector (`agents`, `doc` w/ Tree + Raw Edit/Save + `git diff HEAD`, `console`, overflow `graph` & `telemetry`) |
| `Components/Settings/` | `SettingsModal.razor`, `SettingsGeneralTab.razor`, `SettingsProvidersTab.razor`, `SettingsRuntimesTab.razor`, `SettingsClusterTab.razor`, `SettingsMcpTab.razor`, `SettingsSecurityTab.razor` | 6-tab modal for themes/accent presets/zoom/Compact HUD, providers, local/NPU runtimes & NPU MemEx embeddings, Strix Team/`glacier-cluster`, MCP, and encrypted keys |
| `Components/Shared/` | `GlacierBrandMark.razor`, `MemoryModal.razor`, `RoutinesModal.razor`, `CommandPaletteModal.razor`, `StudioUiHelpers.cs` | SVG Glacier Crest, curated/MemEx/session/SKILL.md modal, persistent routines modal, `Ctrl+K` palette, and turn grouping |

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028'
}}}%%
graph TD
    subgraph Studio ["Glacier Studio (.NET 10 Photino Shell)"]
        UI["GlacierStudioMain.razor\nSidebar + ChatPanel + RightInspectorDrawer + Modals + Toasts"]
        Interop["wwwroot/js/studioInterop.js\nZero-eval DOM, Themes, --accent-*, --gs-zoom, Shortcuts"]
        State["GlacierStudioState\nThreads, Projects, RemoteNodeProfile, Vault Keys, Notifications"]
        Engine["GlacierAgentEngine\nReAct Loop, Prefix-Cache Prompt, edit_file, SSE Team Dispatch"]
        Router["GlacierIntentRouter\nSystem-1 Semantic Routing"]
        StudioSvcs["Services/GlacierStudio/Studio*Service\nMemory (MemEx), Skills, Diff, Routines, Theme"]
        Launcher["GlacierRuntimeLauncherService\nGGUF Discovery, Process-Tree Runner, Health Probes"]
        Console["GlacierConsoleService\nPersistent PowerShell / Shell"]
        Mcp["GlacierMcpManager\nstdio JSON-RPC 2.0 Client Pool"]
    end

    UI --> Interop
    UI --> State
    UI --> Engine
    UI --> Launcher
    State --> StudioSvcs
    Engine --> Router
    Engine --> Console
    Engine --> Mcp

    Router --> Clavier["Glacier.Clavier 1.2.2"]
    StudioSvcs --> MemEx["Glacier.MemEx 1.6.1"]
    Engine --> Agent["Glacier.Agent 1.9.0"]
    Engine --> Graph["Glacier.Graph 1.3.0\nGlacierWorkspaceGraphService"]
    UI --> DocTree["Glacier.DocTree 1.3.2\nGlacierDocTreePreviewService"]
    Launcher --> Inf["Glacier.Inference 1.13.1\nglacier-ai :5055"]
    Launcher --> Cluster["Glacier.Cluster 1.4.4 / Glacier.Serve 1.9.9\nglacier-cluster :8080 / :5056"]
    Launcher --> Npu["AMD XDNA 2 NPU Sidecar Probe"]
```

## 2. Core Services & Responsibilities

- **`GlacierAgentEngine`:** Resolves `ActiveWorkspaceRoot` dynamically per turn; places invariant instructions and schemas first for prefix-cache hit retention; maintains `32K / 24 msgs` local history compaction; executes `edit_file`, `write_file`, `delete_file`, `write_memory`, and `read_file` (with dedup cache, binary guard, and bounded PDF extraction); enforces `ContainsSensitiveSecretTarget` across file tools, `@mentions`, and context snapshots; supports Strix Team SSE dispatch (`Direct` / `Team N×`) and `Think` / `Fast` (`enable_thinking`); and routes web tools through `s_ssrfHardenedWebInvoker`.
- **`Services/GlacierStudio/` Modular Services:**
  - `StudioMemoryService`: Manages `~/.glacier/USER.md`, `.glacier/studio/MEMORY.md`, `Glacier.MemEx 1.6.1` episodic traces (`memex.jsonl`) with opt-in NPU `/v1/embeddings` support, BM25 past-session search, trace consolidation (`BuildConsolidationSuggestion`), and secret redaction.
  - `StudioSkillsService`: Loads Tier-1/Tier-2 `SKILL.md` skills from `~/.glacier/skills` and `.glacier/skills`, enforces `read-only` tool narrowing (stripping `edit_file`/`write_file`/`delete_file`/`run_command`), persists per-workspace enable/disable state (`skills-state.json`), and supports create/edit/import/delete.
  - `StudioDiffService`: Tracks session baselines (`RecordBaselineIfMissing`), builds unified diffs, caches workspace file indexes, and computes bounded `git diff HEAD` fallbacks (`TryBuildGitHeadDiffAsync`).
  - `StudioRoutinesService`: Persists one-shot, interval, `daily`, and `Weekly` (`weekdays`, `Mon,Wed,Fri`) routines in `~/.glacier/studio/routines.json` with shell-construct validation and crash recovery.
  - `StudioThemeService`: Allowlists 5 accent presets (`cyan` / Glacial Cyan, `emerald`, `amber`, `violet`, `rose`) with corporate aliases and strict 4-variable hex output.
- **`GlacierIntentRouter` (`Glacier.Clavier`):** Scores prompts against semantic intent prototypes (`GeneralInquiry`, `ArchitectureReview`, `CodeSearch`, `ImplementationAndEdit`, `BuildAndTest`, `Debugging`, `DocumentationAndSpecs`) and produces step guidance plus path-resolution recovery hints (`[CLAVIER SUPERVISOR RECOVERY]`).
- **`GlacierWorkspaceGraphService` (`Glacier.Graph` & `CSharpLexer`):** Scans `.csproj` graphs and tokenizes C# declarations in cancellable background tasks guarded by `_workspaceCts` and `_graphLock`. Optional NPU/RAG (`Glacier.Rag 1.5.1` / `Glacier.Vector 1.5.0`) lookups fall back to deterministic hashing when offline.
- **`GlacierDocTreePreviewService` (`Glacier.DocTree`):** Parses open Markdown or code files into heading outlines with 1-based line offsets, word/token counts, workspace-bounded `data:image/` resolution, and `CanEditActiveDocument` gating for inline Raw editing.
- **`GlacierRuntimeLauncherService`:** Detects discrete GPU VRAM via `DeviceManager.GetDevices()`, discovers GGUF models on background threads, validates subprocess invocations with `ArgumentList` and child process-tree cleanup, manages circuit-breaker probes across `glacier-ai`, `glacier-cluster`, `/api/sleep/status`, and NPU sidecars, and supports generic `RemoteNodeProfile` targets.
- **`GlacierMcpManager` & `GlacierMcpClient`:** Reads `~/.gemini/config/mcp_config.json`, lazily spawns stdio JSON-RPC 2.0 child processes with hardened EOF stream drains and memory caps, discovers tools via `tools/list`, and routes `call_mcp_tool`.
- **`wwwroot/js/studioInterop.js` & Lifecycle (`Program.cs`):** Provides zero-`eval` JS interop for `--gs-zoom` viewport containment, `data-theme` (`dark`/`light`/`system`), allowlisted `--accent-*` variables, `--studio-font-size`, clipboard copy, heading scroll, and global shortcuts (`Ctrl+K`, `Ctrl+,`, `Ctrl+B`, `Ctrl+Shift+H`, `Ctrl+N`, `Esc`). `Program.cs` enforces single-shot service disposal (`DisposeServicesOnce`) and writes crash logs safely under `%LocalAppData%/GlacierStudio/logs`.
- **Security & AOT Serialization:** `StudioSecretProtector` isolates per-provider API keys in `GlacierStudioState.SetProvider` and encrypts persisted secrets with Windows DPAPI or AES-256-GCM V3 (`"GST\x03"` AAD, with `"GST\x02"` read fallback) backed by a `0600` local keyfile on Unix. `StudioJsonContext` provides source-generated `System.Text.Json` serialization across preferences, OpenAI payloads, and MCP frames.

## 3. Package Alignment (`v1.5.0`)

`Directory.Packages.props` pins `Glacier.Agent 1.9.0`, `Glacier.Clavier 1.2.2`, `Glacier.Cluster 1.4.4`, `Glacier.DocTree 1.3.2`, `Glacier.Gpu 1.3.0`, `Glacier.Graph 1.3.0`, `Glacier.Inference 1.13.1`, `Glacier.MemEx 1.6.1`, `Glacier.Polaris 1.2.7`, `Glacier.Rag 1.5.1`, `Glacier.Serve 1.9.9`, and `Glacier.Vector 1.5.0` (plus `Photino.Blazor 4.0.13`, `bunit 1.40.0`, `AngleSharp 1.4.0`, and `Microsoft.Playwright 1.52.0`).
