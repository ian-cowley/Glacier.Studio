# Glacier.Studio User Manual (`v1.4.1`)

`Glacier.Studio` is a native desktop coding IDE and inference control panel arranged into three main panes: **Threads & Projects** (`StudioSidebar`), **Agent & Chat Canvas** (`ChatPanel`), and the **Inspector & Runtime Drawer** (`RightInspectorDrawer`), backed by a **Command Palette** (`Ctrl+K`) and a **6-tab Settings modal** (`Ctrl+,`).

## 1. Workspace Layout, Shortcuts & Session Controls

### Left Sidebar (`StudioSidebar`)
- **New Thread / Rename / Delete / Filter:** Click `+ New Thread` (`Ctrl+N`) to start an empty conversation. Double-click any thread title to rename it inline, or use `Filter threads...` to search thread titles and message bodies.
- **Persistence & Export:** Threads, preferences (`studio-prefs.json`), and exports live under `<workspace>/.glacier/studio/sessions/` and `<workspace>/.glacier/studio/exports/`. Export any conversation as Markdown (`.md`) or JSON (`.json`).
- **Projects:** Click `+` beside **Projects** (or click the bottom-left workspace pill) to select or switch active repository directories. `GlacierAgentEngine` resolves `ActiveWorkspaceRoot` dynamically per turn, and removing a non-active project only removes it from your recent list in `studio-prefs.json`.
- **UI Zoom & Viewport Containment:** Step UI zoom between `75%` and `175%` (or click the percentage button to reset to `100%`). `studioInterop.js` sets `--gs-zoom` with `calc(100vh / var(--gs-zoom, 1))` and `calc(100vw / var(--gs-zoom, 1))` so panes stay contained without horizontal or vertical clipping at high zoom or `1080×720` minimum window size.

### Keyboard Shortcuts & Command Palette (`CommandPaletteModal`)
| Shortcut | Action |
| :--- | :--- |
| `Ctrl+K` / `Cmd+K` | Open or close the Command Palette (jump to tabs, Settings sections, threads, or zoom controls) |
| `Ctrl+,` / `Cmd+,` | Open **Settings** (`General & Appearance`) |
| `Ctrl+B` / `Cmd+B` | Toggle the right **Inspector & Runtime Drawer** |
| `Ctrl+N` / `Cmd+N` | Create a new conversation thread |
| `Esc` | Close the open modal, Command Palette, or inline edit |

---

## 2. Chat Canvas, Turn Actions & Approval Gate

### Turn Replay & Editing (`MessageTurnCard`)
- **Regenerate:** Re-runs the last user prompt on the active model and replaces the trailing assistant response.
- **Edit & Replay:** Click **Edit** on any completed user message, revise the prompt inline, and click **Save & Replay** to truncate subsequent messages and execute from the edited turn.
- **Reuse & Copy:** Load any past prompt back into `ChatComposer` or copy message markdown to the clipboard via `glacierStudio.copyText`.

### Inline Tool Approval Gate (`ToolApprovalBanner`)
When **Require Approval for Mutating Tools** is enabled in **Settings → Providers & Connections**, invoking `write_file`, `delete_file`, or `run_command` pauses execution and opens `ToolApprovalBanner` above the composer showing the tool name, arguments summary, and diff preview (when present) with **Deny** and **Approve & Run** buttons.

### Slash Commands

Type any command directly in `ChatComposer`:

| Command | Action |
| :--- | :--- |
| `/help` | Prints the available studio slash commands in chat |
| `/team <objective>` | Runs a coordinated team workflow across configured Host and remote nodes |
| `/terminal <command>` | Switches to the Terminal tab and executes `<command>` directly in PowerShell/shell |
| `/inspect <filepath>` | Loads `<filepath>` into the Document tab (`Glacier.DocTree` outline preview) |
| `/graph [entity]` | Queries the in-process `Glacier.Graph` symbol neighborhood for `[entity]` (defaults to `Workspace`) |
| `/mcp` | Lists all configured MCP servers from `~/.gemini/config/mcp_config.json` and their discovered tools |
| `/clear`, `/reset` | Clears messages and resets `StudioWorkingMemory` in the current thread |
| `/status` | Prints active session ID, selected model, provider, message count, MCP count, and agent mode |
| `/plan <objective>` | Builds a multi-step engineering plan before modifying files |
| `/goal <objective>` | Executes a multi-turn goal-directed ReAct loop |

### Built-In Agent Tools

When **Autonomous Tool Execution** (`IsAgentMode = true`) is enabled, the active model can invoke workspace, knowledge-graph, MCP, shell, and web tools:

| Tool | Required / Main Arguments | Behavior |
| :--- | :--- | :--- |
| `run_command` | `{"command": "..."}` | Executes a PowerShell/shell command in `GlacierConsoleService` and streams output |
| `read_file` | `{"path": "..."}` | Reads a workspace file (truncated past 8,000 chars), updates the Document tab, and indexes symbols |
| `write_file` | `{"path": "...", "content": "..."}` | Writes or creates a workspace file, updates DocTree preview, and re-indexes AST symbols |
| `delete_file` | `{"path": "..."}` | Deletes a file inside the workspace root |
| `list_directory` | `{"path": "..."}` | Lists files and subdirectories (`""` for workspace root) |
| `search_workspace` | `{"query": "...", "scope": "..."}` | Searches workspace files via `GlacierWorkspaceGraphService` |
| `query_knowledge_graph` | `{"entity": "..."}` | Queries symbol and project dependencies in `Glacier.Graph` (`maxEdges: 30`) |
| `inspect_document` | `{"path": "..."}` | Opens a file in the right **Document** tab and reports word/outline counts |
| `call_mcp_tool` | `{"server": "...", "tool": "...", "arguments": {...}}` | Invokes a tool on a connected stdio MCP server |
| `fetch_web_url` | `{"url": "..."}` | Fetches a public HTTP(S) URL via `s_ssrfHardenedWebInvoker` (redirects off, private/loopback ranges blocked) and strips HTML |
| `search_web` | `{"query": "..."}` | Runs web/news search through `s_ssrfHardenedWebInvoker` and returns summarized matches |

All file operations resolve paths dynamically against the active workspace boundary (`TryResolveWorkspacePath`).

---

## 3. Inspector & Runtime Drawer (Right Pane)

1. **Document (`DocumentPreviewTab`):** Displays the active Markdown or source file parsed by `Glacier.DocTree`, showing live word count, estimated token count, interactive outline headings with 1-based line click-to-scroll, a **Preview / Raw** toggle, and workspace-contained `data:image/` rendering for local relative images inside Markdown.
2. **Terminal (`TerminalTab`):** Persistent shared PowerShell/shell console (`GlacierConsoleService`) tied to the active project working directory.
3. **Graph (`KnowledgeGraphTab`):** Inspects the in-memory `Glacier.Graph` AST index of projects, files, types, and methods built asynchronously in the background.
4. **System (`SystemCockpitTab`):** Compact `< 1`-screen **Local Inference & Cluster Cockpit** showing live status pills, Start/Stop/Use Active controls, throughput (`tok/sec`), turn latency, detected accelerators, and `Configure...` / `Configure Cluster...` / `Configure NPU...` / `Manage Nodes...` deep-links into `SettingsModal`:
   - `Glacier.Inference` (`:5055`, engine, context size)
   - `Sleep Memory (MoE Consolidation)` (`Refresh` and `Trigger Sleep`)
   - `Glacier.Cluster / Serve` (role, port, active stage layer pills)
   - `NPU Sidecar` (FastFlowLM / Lemonade probe and shared UMA cap)
   - Configured `RemoteNodeProfile` cards with per-node **Probe** and **Use Active** actions

---

## 4. 6-Tab Settings Modal (`SettingsModal`)

Open via `Ctrl+,`, the bottom-left settings button, the top-bar model pill, or any `Configure...` link in `SystemCockpitTab`:

1. **General & Appearance (`SettingsGeneralTab`):** Select `dark`, `light`, or `system` theme (`data-theme`), choose base font size (`12 px–16 px`, stored via `--studio-font-size`), adjust UI zoom (`75%–175%`), and set default expansion for `<think>` blocks and tool cards.
2. **Providers & Connections (`SettingsProvidersTab`):** Choose the active `ModelServerProvider`, select model presets, edit endpoint URL and active model ID, test connectivity, tune `Temperature`, `RepetitionPenalty`, `MaxTokens`, and `MaxAgentTurns`, and toggle `IsAgentMode` or `RequireDestructiveApproval`. Switching providers isolates per-provider session API keys in `GlacierStudioState.SetProvider`.
3. **Local Runtimes (`SettingsRuntimesTab`):** Rescan GGUF directories (`$GLACIER_MODELS_DIR`, `~/.glacier/models`, `$LMSTUDIO_MODELS_DIR`, `~/.lmstudio/models`, `<workspace>/Glacier.Inference/models`, `<workspace>/models`, `<workspace>/*.gguf`), pick `--device`, `--engine` (`baremetal`, `cuda`, `vulkan`, `directcompute`, `cpu`), `--port`, `--ctx`, `--sleep-memory` / `--sleep-checkpoint`, and NPU sidecar offload preferences (`AllowNpuOffloadOnBusyGpu`, `PreferNpuForLocalFastTool`, custom endpoint override).
4. **Cluster & Distributed (`SettingsClusterTab`):** Configure `glacier-cluster` `coordinator` (`--stages`, `--layers`, `--host-gpu`, `--host`, `--http-port`, `--cache`, `--tokens`) or `worker` (`--port`, `--cache`) with presets (`Local :5056`, `2x Local`, `3-Stage`, `Host Only`) and live CLI preview, plus add/activate/remove user-defined `RemoteNodeProfile` entries (`Name`, `EndpointUrl`, `DefaultModel`, `Role`) for model switching and `/team` workflows.
5. **Tools & MCP (`SettingsMcpTab`):** Inspect and rescan stdio MCP servers loaded from `~/.gemini/config/mcp_config.json` (`GlacierVectorEngine`, `GlacierGraphEngine`, `SharpTools` presets appear when no config file exists).
6. **Security & Keys (`SettingsSecurityTab`):** Save or clear encrypted local keys per cloud/custom provider in `<workspace>/.glacier/studio/secrets.enc.json` via `StudioSecretProtector`:
   - **Windows:** DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`).
   - **Linux / macOS (and DPAPI fallback):** AES-256-GCM V3 (`"GST\x03"` header bound as Additional Authenticated Data) backed by a `0600` CSPRNG keyfile, preserving read compatibility with legacy `"GST\x02"` blobs.
   - **Environment variables:** Reads `GEMINI_API_KEY` and `OPENAI_API_KEY` from process environment on provider load when no encrypted vault key is saved.
