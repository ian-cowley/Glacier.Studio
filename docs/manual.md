# Glacier Studio User Manual (`v1.5.2`)

`Glacier Studio` (**Glacier Software**) is a native desktop coding IDE and inference control panel arranged into three main panes: **History Sidebar** (`StudioSidebar`), **Agent & Chat Canvas** (`ChatPanel`), and the collapsible **3+2 Inspector Drawer** (`RightInspectorDrawer`), backed by **Command Palette** (`Ctrl+K`), **Memory & Skills** (`MemoryModal`), **Routines & Schedules** (`RoutinesModal`), and a **6-tab Settings modal** (`Ctrl+,`).

## 1. Workspace Layout, Shortcuts & Session Controls

### Left Sidebar (`StudioSidebar`) & Workspace Switcher (`ChatPanel`)
- **New Chat / Rename / Delete / Search:** Click `+ New Chat` (`Ctrl+N`) to start an empty conversation. Double-click any thread title to rename it inline, or filter threads in `Search chats...`.
- **Persistence & Export:** Threads, preferences (`studio-prefs.json`), curated memory (`MEMORY.md`), episodic traces (`memex.jsonl`), and exports live under `<workspace>/.glacier/studio/`. Global user memory (`~/.glacier/USER.md`), global skills (`~/.glacier/skills/`), and routines (`~/.glacier/studio/routines.json`) live under the user profile.
- **Workspace Switcher:** Click the folder pill or `+` in the top-left of the chat header to switch or add repository directories. `GlacierAgentEngine` resolves `ActiveWorkspaceRoot` dynamically per turn.
- **UI Zoom & Compact HUD:** Scale UI zoom between `75%` and `175%` in Settings or Command Palette (`--gs-zoom` keeps panes contained without overflow). Toggle **Compact HUD Mode** (`Ctrl+Shift+H`) for side-by-side coding.

### Keyboard Shortcuts & Command Palette (`CommandPaletteModal`)
| Shortcut | Action |
| :--- | :--- |
| `Ctrl+K` / `Cmd+K` | Open or close the Command Palette (tabs, Settings, Memory, Routines, threads, zoom) |
| `Ctrl+,` / `Cmd+,` | Open **Settings** (`General & Appearance`) |
| `Ctrl+B` / `Cmd+B` | Toggle the right **Inspector Drawer** |
| `Ctrl+Shift+H` / `Cmd+Shift+H` | Toggle **Compact HUD Mode** (auto-collapses sidebar) |
| `Ctrl+N` / `Cmd+N` | Create a new conversation thread |
| `Esc` | Close the active modal, Command Palette, or inline edit |

---

## 2. Chat Canvas, Composer Pills & Approval Gate

### Composer Quick Controls (`ChatComposer`)
- **Target Pill:** Switch local/remote providers (`Glacier.Inference :5055`, `Glacier.Cluster :8080`, `Ollama`, `LM Studio`, `NPU Sidecar`, `Cloud Gemini`, `Cloud OpenAI`) or configured `RemoteNodeProfile` targets.
- **Ask / Auto Pill:** Toggle `RequireDestructiveApproval` inline when `IsAgentMode = true`.
- **Direct / Team N× Pill:** Route turns across the 4-node **Strix Team** coordinator or single-node chat.
- **Think / Fast Pill:** Toggle `chat_template_kwargs.enable_thinking` on local models (`Glacier.Inference`, `Glacier.Cluster`, `Ollama`, `LM Studio`, `NPU Sidecar`, `LocalCustom`, and `Remote Nodes`).
- **Context Meter & `@file` Mentions:** Click the token pill (`14.5k tok · Compact`) to run `/compact`. Type `@` to autocomplete workspace files (session-modified files appear first).

### Turn Replay & Inline Tool Approval (`MessageTurnCard`, `ToolApprovalBanner`)
- **Regenerate / Edit & Replay / Reuse / Copy:** Re-run the last turn, edit any completed user message and replay from that point, reuse a prompt, or copy markdown via `glacierStudio.copyText`.
- **Approval Gate:** When **Ask** mode is active, invoking `edit_file`, `write_file`, `delete_file`, `write_memory`, or `run_command` opens `ToolApprovalBanner` with arguments, diff preview, **Deny**, and **Approve & Run**.

### Slash Commands

| Command | Action |
| :--- | :--- |
| `/help` | Lists built-in slash commands in chat |
| `/team <objective\|status\|probe\|reload>` | Dispatches parallel Strix Team swarm tasks with Neuralese or manages team status |
| `/plan <objective>` | Builds a multi-step engineering plan before modifying files |
| `/goal <objective>` | Executes a multi-turn goal-directed ReAct loop |
| `/btw <question>` | Answers a quick side question without cluttering the main plan |
| `/compact` | Summarizes older turns to free context window budget |
| `/memory [curated\|traces\|sessions\|skills]` | Opens the **Memory & Knowledge** modal |
| `/learn [topic]` | Drafts a reusable `SKILL.md` workflow from the active session |
| `/skill:<name> [task]` | Invokes a workspace or global `SKILL.md` skill |
| `/routines` | Opens the **Routines & Schedules** modal |
| `/schedule <spec> <cmd>` | Schedules one-shot (`30s`), interval (`every 15m`), `daily 09:00`, `weekdays 09:00`, or `Mon,Wed,Fri 09:00` routines |
| `/terminal <command>` | Switches to **Output** and executes `<command>` in PowerShell/shell |
| `/inspect <filepath>` | Loads `<filepath>` into **Files** (`Glacier.DocTree` preview) |
| `/graph [entity]` | Queries `Glacier.Graph` symbol relationships |
| `/browser <query>` | Runs a web research turn via `s_ssrfHardenedWebInvoker` |
| `/grill-me` | Interactive design alignment interview |
| `/mcp`, `/settings`, `/runtimes` | Opens MCP, General Settings, or System Cockpit |
| `/clear`, `/reset`, `/status` | Clears thread history/working memory or prints session status |

### Built-In Agent Tools

| Tool | Main Arguments | Behavior |
| :--- | :--- | :--- |
| `run_command` | `{"command": "..."}` | Executes PowerShell/shell commands in `GlacierConsoleService` |
| `read_file` | `{"path": "..."}` | Reads workspace text or bounded `.pdf` text; deduplicates repeated reads; blocks binaries and secret files |
| `edit_file` | `{"path": "...", "old_text": "...", "new_text": "..."}` | Applies unique surgical edits with CRLF preservation, baseline recording, binary/2 MB guards, and graph re-indexing |
| `write_file` | `{"path": "...", "content": "..."}` | Creates or overwrites a workspace file, records diff baseline, and updates DocTree/Graph |
| `delete_file` | `{"path": "..."}` | Deletes a workspace file (blocked on secret targets) |
| `list_directory` | `{"path": "..."}` | Lists files and subdirectories (`""` for root) |
| `search_workspace` | `{"query": "...", "scope": "..."}` | Searches workspace files via `GlacierWorkspaceGraphService` |
| `query_knowledge_graph` | `{"entity": "..."}` | Queries symbol and project dependencies in `Glacier.Graph` |
| `inspect_document` | `{"path": "..."}` | Opens a non-secret workspace file in **Files** and reports word/outline counts |
| `search_past_sessions` | `{"query": "..."}` | Runs BM25 + recency search across saved `.glacier/studio/sessions/*.json` threads |
| `load_skill` | `{"name": "..."}` | Loads Tier-2 `SKILL.md` instructions for an enabled skill |
| `read_skill_resource` | `{"skill": "...", "path": "..."}` | Reads a non-secret supporting file inside a skill directory with secret redaction |
| `write_memory` | `{"target": "workspace\|user\|trace", "content": "...", "append": true}` | Approval-gated tool writing redacted facts to `MEMORY.md`, `USER.md`, or `memex.jsonl` (auto-denied in scheduled runs) |
| `team_dispatch` | `{"tasks": [...]}` | Fans out sub-tasks across Strix Team nodes when autonomous dispatch is enabled |
| `call_mcp_tool` | `{"server": "...", "tool": "...", "arguments": {...}}` | Invokes a tool on a connected stdio MCP server |
| `fetch_web_url`, `search_web` | `{"url": "..."}` / `{"query": "..."}` | Fetches/searches public web pages through `s_ssrfHardenedWebInvoker` |

All workspace operations enforce `TryResolveWorkspacePath` (including symlink/reparse-point containment) and `ContainsSensitiveSecretTarget` (`.env*`, `.vault_pass`, `.strix_cluster_psk`, `secrets.enc.json`, `http-client.private.env.json`, while permitting `.env.example`/`.env.template`/`.env.sample`).

---

## 3. Inspector Drawer (`RightInspectorDrawer`, 3+2 Tabs)

Collapsed by default for minimal-focus chat; expand via **Inspector** (`Ctrl+B`) or the header **Strix Team** pill:

1. **Agents (`AgentsTeamTab`):** Live Strix Team worker telemetry (`tok/s`, PQ transport status, in-flight state), Neuralese/Synthesizer controls, Probe/Hot-Reload, and collapsible per-worker dispatch details.
2. **Files (`DocumentPreviewTab`):** Interactive **Tree** / **Outline** rails (mutually exclusive), **Preview / Raw / Diff** modes, inline **Edit / Save / Cancel** in **Raw** mode (fail-closed on truncated/binary/secret/external files), and unified diffs from session baselines or `git diff HEAD` fallback.
3. **Output (`TerminalTab`):** Persistent shared PowerShell/shell console (`GlacierConsoleService`).
4. **Overflow `···` → Graph (`KnowledgeGraphTab`):** Live `Glacier.Graph` AST index of projects, files, types, and methods.
5. **Overflow `···` → System (`SystemCockpitTab`):** `< 1`-screen **Local Inference & Cluster Cockpit** for `Glacier.Inference` (`:5055`), `Sleep Memory`, `Glacier.Cluster` (`:8080` / `:5056`), **NPU Sidecar**, and `RemoteNodeProfile` cards with `Configure...` deep-links.

---

## 4. Memory, Skills, Routines & 6-Tab Settings

### Memory & Knowledge Modal (`MemoryModal`) & Routines (`RoutinesModal`)
- **Curated Memory:** Edit `~/.glacier/USER.md` and `.glacier/studio/MEMORY.md` with automatic secret redaction.
- **Episodic Traces & Consolidation:** Browse/filter/forget `memex.jsonl` traces or click **Consolidate Traces -> MEMORY.md** to stage ranked insights into `MEMORY.md` for review.
- **Past Sessions:** Search across saved `.glacier/studio/sessions/*.json` threads and jump straight to any match.
- **Interactive Skills (`SKILL.md`):** Create, edit, import (`.md`/`.markdown`), enable/disable per workspace (`.glacier/studio/skills-state.json`), or delete workspace skills.
- **Routines & Schedules:** Add one-shot, interval, `daily`, `weekdays`, or `Mon,Wed,Fri` schedules (`~/.glacier/studio/routines.json`), pause/resume, **Run Now**, and receive bottom-right completion/failure toast notifications.

### 6-Tab Settings Modal (`SettingsModal`, `Ctrl+,`)
1. **General & Appearance (`SettingsGeneralTab`):** Select `dark`, `light`, or `system` theme (`data-theme`), pick an allowlisted accent preset (`Glacial Cyan`, `Emerald`, `Amber`, `Violet`, `Rose`), set base font size (`12 px–16 px`), adjust UI zoom (`75%–175%`), toggle **Compact HUD Mode**, and view the **Glacier Software** About card.
2. **Providers & Connections (`SettingsProvidersTab`):** Select `ModelServerProvider`, model presets, endpoint URL, test connectivity, tune sampling/turn limits, and toggle `IsAgentMode` or `RequireDestructiveApproval`.
3. **Local Runtimes (`SettingsRuntimesTab`):** Rescan GGUFs, configure `glacier-ai` (`--device`, `--engine`, `--port`, `--ctx`, `--sleep-memory`), configure NPU sidecar offload, and toggle opt-in **NPU semantic embeddings** for `MemEx` recall.
4. **Cluster & Distributed (`SettingsClusterTab`):** Configure **Strix Team** (`coordinator` URL, Neuralese mode, synthesizer, straggler hedge) and expand legacy `glacier-cluster` / `RemoteNodeProfile` controls.
5. **Tools & MCP (`SettingsMcpTab`):** Inspect and rescan stdio MCP servers from `~/.gemini/config/mcp_config.json`.
6. **Security & Keys (`SettingsSecurityTab`):** Save or clear encrypted API keys in `<workspace>/.glacier/studio/secrets.enc.json` via `StudioSecretProtector` (Windows DPAPI or AES-256-GCM V3 `"GST\x03"` backed by a `0600` keyfile; reads `GEMINI_API_KEY` and `OPENAI_API_KEY` from process environment when no vault key is stored).

---

## 5. Video Generation Presets & `LightVAE` DTO Fields (`v1.5.2`)

`StudioMediaClient` forwards optional InfiniteTalk/Wan parameters in `StudioVideoGenRequest` (`StudioJsonContext.cs`, omitted when null for backward compatibility with older `Glacier.Serve` hosts):

- `StudioVideoGenRequest.CreateFastPreset(prompt)` — `preset = "fast"`, `steps = 4`, `shift = 5.0f`, `motion_frames = 5`.
- `StudioVideoGenRequest.CreateHeroPreset(prompt)` — `preset = "hero"`, `steps = 5`, `shift = 7.0f`, `motion_frames = 5`.
- `LightVaePath` (`light_vae_path`) — optional path to a `lightx2v/LightVAE` Pro or Lite `.safetensors` decoder forwarded to `/v1/videos/generations`.
