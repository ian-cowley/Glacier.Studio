# Glacier.Studio Architecture (`v1.4.1`)

`Glacier.Studio` hosts a modular Blazor component tree inside a Photino WebView2 desktop shell (`Program.cs`), calling Glacier compute, graph, document-AST, and intent-routing libraries in process without a local proxy daemon.

![Glacier.Studio Architecture](../assets/architecture.jpg)

## 1. Component Topology & UI Modularization

`GlacierStudioMain.razor` acts as a `309`-line top-level orchestrator binding `GlacierStudioState`, `GlacierAgentEngine`, `GlacierRuntimeLauncherService`, and `wwwroot/js/studioInterop.js` across five UI folders:

| Folder | Key Components | Responsibility |
| :--- | :--- | :--- |
| `Components/Sidebar/` | `StudioSidebar.razor` | Thread list, search filter, inline rename, workspace `Projects` switcher, zoom controls |
| `Components/Chat/` | `ChatPanel.razor`, `MessageTurnCard.razor`, `ToolApprovalBanner.razor`, `ChatComposer.razor` | Turn grouping, `Regenerate` / `Edit & Replay`, collapsible plans/thoughts/tools, inline approval gate, slash composer |
| `Components/Drawer/` | `RightInspectorDrawer.razor`, `DocumentPreviewTab.razor`, `TerminalTab.razor`, `KnowledgeGraphTab.razor`, `SystemCockpitTab.razor` | 4-tab right inspector (`doc`, `console`, `graph`, `telemetry`) and `< 1`-screen runtime cockpit |
| `Components/Settings/` | `SettingsModal.razor`, `SettingsGeneralTab.razor`, `SettingsProvidersTab.razor`, `SettingsRuntimesTab.razor`, `SettingsClusterTab.razor`, `SettingsMcpTab.razor`, `SettingsSecurityTab.razor` | 6-tab modal for themes/zoom, provider tuning, local/NPU runtimes, `glacier-cluster` + `RemoteNodeProfile` nodes, MCP, and keys |
| `Components/Shared/` | `CommandPaletteModal.razor`, `StudioUiHelpers.cs` | `Ctrl+K` quick-action palette and shared UI/turn-grouping helpers |

```mermaid
graph TD
    subgraph Studio ["Glacier.Studio (.NET 10 Photino Shell)"]
        UI["GlacierStudioMain.razor\nSidebar + ChatPanel + RightInspectorDrawer + SettingsModal + CommandPaletteModal"]
        Interop["wwwroot/js/studioInterop.js\nZero-eval DOM, Themes, --gs-zoom, Shortcuts"]
        State["GlacierStudioState\nThreads, Projects, RemoteNodeProfile, Vault Keys"]
        Engine["GlacierAgentEngine\nReAct Loop, Coalesced SSE, ToolApprovalBanner, SSRF Invoker"]
        Router["GlacierIntentRouter\nSystem-1 Semantic Routing"]
        Launcher["GlacierRuntimeLauncherService\nGGUF Discovery, Process-Tree Runner, Health Probes"]
        Console["GlacierConsoleService\nPersistent PowerShell / Shell"]
        Mcp["GlacierMcpManager\nstdio JSON-RPC 2.0 Client Pool"]
    end

    UI --> Interop
    UI --> State
    UI --> Engine
    UI --> Launcher
    Engine --> Router
    Engine --> Console
    Engine --> Mcp

    Router --> Clavier["Glacier.Clavier 1.2.2"]
    Engine --> Graph["Glacier.Graph 1.3.0\nGlacierWorkspaceGraphService"]
    UI --> DocTree["Glacier.DocTree 1.3.2\nGlacierDocTreePreviewService"]
    Launcher --> Inf["Glacier.Inference 1.12.0\nglacier-ai :5055"]
    Launcher --> Cluster["Glacier.Cluster 1.4.3 / Glacier.Serve 1.9.5\nglacier-cluster :8080 / :5056"]
    Launcher --> Npu["AMD XDNA 2 NPU Sidecar Probe"]
```

## 2. Core Services & Responsibilities

- **`GlacierAgentEngine`:** Resolves `ActiveWorkspaceRoot` dynamically per turn, drives streaming `text/event-stream` chat completions with coalesced UI updates and turn-boundary context slicing, supports `Regenerate` and `EditUserMessageAndReplayAsync`, enforces `ToolApprovalBanner` confirmation via `RequestToolApprovalAsync`, bounds file tools with `TryResolveWorkspacePath` (including reparse-point containment), and routes `fetch_web_url` / `search_web` through `s_ssrfHardenedWebInvoker`.
- **`GlacierIntentRouter` (`Glacier.Clavier`):** Scores prompts against semantic intent prototypes (`GeneralInquiry`, `ArchitectureReview`, `CodeSearch`, `ImplementationAndEdit`, `BuildAndTest`, `Debugging`, `DocumentationAndSpecs`) and produces step guidance plus path-resolution recovery hints (`[CLAVIER SUPERVISOR RECOVERY]`).
- **`GlacierWorkspaceGraphService` (`Glacier.Graph` & `CSharpLexer`):** Scans `.csproj` graphs and tokenizes C# declarations (handling raw and interpolated strings and array-return methods) in cancellable background tasks guarded by `_workspaceCts` and `_graphLock`. Optional NPU/RAG (`Glacier.Rag 1.4.6` / `Glacier.Vector 1.4.0`) lookups fall back to deterministic hashing when offline.
- **`GlacierDocTreePreviewService` (`Glacier.DocTree`):** Parses open Markdown or code files into heading outlines with 1-based line offsets, word/token counts, and workspace-bounded `data:image/` resolution in `DocumentPreviewTab.razor`.
- **`GlacierRuntimeLauncherService`:** Detects discrete GPU VRAM via `DeviceManager.GetDevices()` (`StandaloneVramBudgetGb = 75%` of discrete VRAM or `4.8 GB` fallback), discovers GGUF models on background threads, validates subprocess invocations with `ArgumentList` and child process-tree cleanup, manages circuit-breaker probes across `glacier-ai`, `glacier-cluster`, `/api/sleep/status`, and NPU sidecars, and supports generic `RemoteNodeProfile` targets.
- **`GlacierMcpManager` & `GlacierMcpClient`:** Reads `~/.gemini/config/mcp_config.json`, lazily spawns stdio JSON-RPC 2.0 child processes with hardened EOF stream drains and memory caps, discovers tools via `tools/list`, filters `disabledTools`, and routes `call_mcp_tool`.
- **`wwwroot/js/studioInterop.js` & Lifecycle (`Program.cs`):** Provides zero-`eval` JS interop for `--gs-zoom` viewport containment (`calc(100vh / var(--gs-zoom, 1))`), `data-theme` (`dark`/`light`/`system`), `--studio-font-size`, clipboard copy, heading scroll, and global keyboard shortcuts (`Ctrl+K`, `Ctrl+,`, `Ctrl+B`, `Ctrl+N`, `Esc`). `Program.cs` enforces single-shot service disposal (`DisposeServicesOnce`) and writes crash logs safely under `%LocalAppData%/GlacierStudio/logs`.
- **Security & AOT Serialization:** `StudioSecretProtector` isolates per-provider API keys in `GlacierStudioState.SetProvider` and encrypts persisted secrets with Windows DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`) on Windows or AES-256-GCM V3 (`"GST\x03"` header bound as AAD, with `"GST\x02"` read fallback) backed by a `0600` local keyfile on Unix. `StudioJsonContext` provides source-generated `System.Text.Json` serialization for preferences, OpenAI payloads, and MCP frames.

## 3. Package Alignment (`v1.4.1`)

`Directory.Packages.props` pins `Glacier.Cluster 1.4.3`, `Glacier.Inference 1.12.0`, `Glacier.Rag 1.4.6`, and `Glacier.Serve 1.9.5` alongside `Glacier.Clavier 1.2.2`, `Glacier.DocTree 1.3.2`, `Glacier.Gpu 1.3.0`, `Glacier.Graph 1.3.0`, `Glacier.Polaris 1.2.7`, and `Glacier.Vector 1.4.0`.
