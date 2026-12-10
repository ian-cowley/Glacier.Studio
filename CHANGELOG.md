# Changelog

All notable changes to `Glacier.Studio` are documented here.

## v1.5.0 (2026-12-10)

- **Local Agent Harness Upgrades (`GlacierAgentEngine`, `GlacierIntentRouter`):**
  - Added surgical `edit_file` tool (`ApplySurgicalTextEdit` with CRLF preservation, unique-match enforcement, closest-line mismatch hints, approval diff preview, and read-cache invalidation).
  - Reordered the system prompt for prefix caching (invariant static instructions first; dynamic `WorkingMemory`, `MemEx`, and `@`file context last) and expanded local history retention from `6K / 6 msgs` to `32K / 24 msgs` (`2,400`-char recent tool outputs, `1,200`-char head+tail compaction).
  - Added cross-turn `read_file` deduplication (`_readFileDedupCache`), binary file guard (`LooksLikeBinaryFile`), bounded `.pdf` text extraction (`ExtractPdfTextBoundedAsync` via `pdftotext` / `pypdf` / `fitz`), same-turn exact-duplicate tool call short-circuiting, and SafeAgents-style `ContainsSensitiveSecretTarget` checks blocking `.env*` (while permitting `.env.example`/`.env.template`/`.env.sample`), `.vault_pass`, `.strix_cluster_psk`, and private HTTP client secrets even after Knowledge Graph resolution.
  - Added `Think` / `Fast` composer pill (`EnableThinkingMode`) sending explicit `chat_template_kwargs.enable_thinking` plus an unmatched-`</think>` stream split fallback and thinking-loop breaker nudge.
- **Grounded Multi-Node Team Dispatch & Live Telemetry (`ChatComposer.razor`, `AgentsTeamTab.razor`, `GlacierStudioState`):**
  - Added `Direct` / `Team N×` composer toggle (`PreferTeamDispatchMode`), real-time SSE worker progress chips (`dispatch_start`, `worker_done`, `synthesis_start`, `complete`) + expandable worker `<details>` cards, identical workspace-snapshot prefix sharing (`BuildWorkspaceContextSnapshot`), and dynamic diverse-model `ResolveDiverseRisksMember` routing on `risks`.
- **Dependency Alignment & Verification:** Aligned `Glacier.Agent` (`1.9.0`) and `Glacier.Serve` (`1.9.9`). Verified with `212/212` passing offline tests, `3/3` passing live 4-node fleet session tests (`Fast 42.4 t/s`, `Think 42.6 t/s` with `2,463`-char reasoning, `1.67x` SSE team dispatch speedup, autonomous `read_file` -> `edit_file` -> `run_command` coding loop + `.env` block), `1/1` passing Playwright desktop WebView2 E2E walkthrough, and zero secrets detected.

## v1.4.3 (2026-12-09)

- **Dependency Alignment:** Aligned `Glacier.Inference` (`1.13.1`), `Glacier.Cluster` (`1.4.4`), `Glacier.Rag` (`1.5.1`), and `Glacier.Serve` (`1.9.8`) dependencies.

## v1.4.1

- **Dependency Alignment:** Aligned `Glacier.Cluster` (`1.4.3`), `Glacier.Inference` (`1.12.0`), `Glacier.Rag` (`1.4.6`), and `Glacier.Serve` (`1.9.5`) dependencies.

## v1.4.0

- **Pro UI Modularization & Decluttering:** Split `GlacierStudioMain.razor` into a `259`-line orchestrator plus focused components across `Components/Sidebar/`, `Components/Chat/`, `Components/Drawer/`, `Components/Settings/`, and `Components/Shared/`; moved runtime/cluster/NPU/sampling/agent-policy forms into a **6-tab Settings modal** (`General & Appearance`, `Providers & Connections`, `Local Runtimes`, `Cluster & Distributed`, `Tools & MCP`, `Security & Keys`) and streamlined **Right Drawer → System** into a `< 1`-screen live cockpit with `Configure...` deep-links.
- **UX, Themes, Shortcuts & Safety Controls:** Added configurable `RemoteNodeProfile` management (replacing hardcoded personal host cards and cache paths), Command Palette (`Ctrl+K`) + `Esc`/ARIA keyboard navigation, `dark`/`light`/`system` themes + font sizing, `--gs-zoom` viewport containment, DocTree workspace image `data:image/` rendering, turn `Regenerate` / `Edit & Replay`, inline `ToolApprovalBanner` gate, and zero-`eval` `wwwroot/js/studioInterop.js`.
- **Non-Blocking Engine, Security & Runtime Hardening:** Resolved dynamic `ActiveWorkspaceRoot` per turn, routed `SearchWebAsync` through `s_ssrfHardenedWebInvoker`, isolated per-provider API keys in `SetProvider`, coalesced streaming UI updates, fixed turn-boundary context slicing and AOT `StudioJsonContext` serialization, added `Program.cs` singleton disposal + safe `%LocalAppData%/GlacierStudio/logs` crash logging, enforced child process-tree cleanup and `ArgumentList` validation in `GlacierRuntimeLauncherService`, moved graph/model discovery to cancellable background tasks (`_workspaceCts` + `_graphLock`), fixed `CSharpLexer` raw/interpolated string and array-return method parsing, and hardened MCP/Console EOF drains and memory caps.
- **Verification:** Verified with `0` build warnings/errors, `146/146` passing Unit/Functional/Headless `bUnit` tests across 3 consecutive runs, live Playwright WebView2 E2E across `1480×940`, `110%` zoom, and `1080×720`, and zero secrets detected.

## v1.3.4

- **Dependency Alignment:** Updated `Glacier.Serve` (`1.9.4`).

## v1.3.3

- **Dependency Alignment:** Updated `Glacier.Clavier` (`1.2.2`), `Glacier.Cluster` (`1.4.2`), `Glacier.DocTree` (`1.3.2`), `Glacier.Gpu` (`1.3.0`), `Glacier.Graph` (`1.3.0`), `Glacier.Inference` (`1.11.0`), `Glacier.Polaris` (`1.2.7`), `Glacier.Rag` (`1.4.5`), `Glacier.Serve` (`1.9.3`), and `Glacier.Vector` (`1.4.0`).
