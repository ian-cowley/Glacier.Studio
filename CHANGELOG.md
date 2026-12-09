# Changelog

All notable changes to `Glacier.Studio` are documented here.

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
