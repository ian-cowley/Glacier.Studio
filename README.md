![Glacier Studio Banner](assets/banner.jpg)

# Glacier Studio

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Desktop App](https://img.shields.io/badge/Desktop-Photino%20WebView2-06b6d4.svg)](https://www.tryphotino.io/)
[![Build & Release](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier Studio` (`v1.5.2`, **Glacier Software**) is a pure C# `.NET 10` native desktop AI coding IDE and local runtime control panel built on Photino WebView2. It pairs a multi-turn ReAct coding assistant with an integrated shell console, live C# AST symbol graph (`Glacier.Graph`), zero-copy document/diff inspector (`Glacier.DocTree`), persistent `Glacier.MemEx` memory and `SKILL.md` workflows, scheduled routines, and local GPU/NPU launchers.

One desktop window lets engineers chat with local GGUF models, AMD XDNA 2 NPU sidecars, or cloud APIs while editing files inline, running builds, approving mutating tools, and managing single-node (`glacier-ai :5055`) or distributed (`glacier-cluster :8080`) runtimes.

![Glacier Studio Architecture](assets/architecture.jpg)

| 3-Pane Desktop Cockpit | Local Inference & Cluster Cockpit |
| :---: | :---: |
| ![Glacier Studio 3-Pane Desktop Cockpit](assets/screenshot.png) | ![Local Inference & Cluster Cockpit](assets/system-cockpit.png) |

## Quick Start

Download a standalone release archive (`glacier-studio-<version>-win-x64.zip` or `win-arm64.zip`) from [GitHub Releases](https://github.com/ian-cowley/Glacier.Studio/releases), or build and run from source with the `.NET 10 SDK`:

```powershell
git clone https://github.com/ian-cowley/Glacier.Studio.git
cd Glacier.Studio
dotnet run --project src/Glacier.Studio/Glacier.Studio.csproj -c Release
```

1. Click `+` next to the workspace pill to select a repository directory.
2. Press `Ctrl+K` for the **Command Palette**, `Ctrl+,` for the **6-tab Settings modal**, `Ctrl+B` for the **3+2 Inspector drawer**, or `Ctrl+Shift+H` for **Compact HUD Mode**.
3. Use `@file` mentions or slash commands in the composer:

```text
/inspect Glacier.Studio.slnx
/graph GlacierAgentEngine
/terminal dotnet test Glacier.Studio.slnx -c Release
```

## Key Capabilities

| Area | Modules & Services | Highlights |
| :--- | :--- | :--- |
| **Chat, Replay & Approvals** | `GlacierAgentEngine`, `MessageTurnCard`, `ToolApprovalBanner` | KV-pinned prompts, interleaved `reasoning_content`, `Think`/`Fast` mode, `Regenerate` / `Edit & Replay`, **Ask**/**Auto** gating, Strix `Direct` / `Team N×` SSE dispatch, loop/oscillation/honesty guards |
| **Headless CLI & Compaction** | `StudioHeadlessRunner`, `StudioContextCompactor`, `StudioFileToolExecutor` | `--headless --json-events --session-id --team`, BM25+MMR information-theoretic compaction (`48K`/`72K` `131K`-tuned thresholds, bounded tail thinking), line-indexed `.glacier/studio/archives/`, `start_line`/`end_line` reads, session forking |
| **Memory, Skills & Routines** | `StudioMemoryService`, `StudioSkillsService`, `StudioRoutinesService` | Curated `USER.md` & `MEMORY.md`, `Glacier.MemEx` consolidation with opt-in NPU embeddings, BM25 session search, `SKILL.md` manager, persistent `/schedule` routines |
| **Files, Diffs & Graph** | `DocumentPreviewTab`, `StudioDiffService`, `GlacierWorkspaceGraphService` | Workspace tree, unified `git diff HEAD` viewer, atomic inline **Raw** editing, background C# symbol graph, live **System** cockpit |
| **Security & Theme Contract** | `StudioSecretProtector`, `studioInterop.js`, `StudioThemeService` | DPAPI / AES-256-GCM V3 AAD (`"GST\x03"`) keys, `.env*`/vault secret guards, SSRF-hardened web invoker, zero-`eval` JS, 5 allowlisted accents (`Glacial Cyan` default) |
| **Media Video Presets (`v1.5.2`)** | `StudioMediaClient`, `StudioVideoGenRequest`, `StudioJsonContext` | `CreateFastPreset` (`steps=4, shift=5.0, motion=5`), `CreateHeroPreset` (`steps=5, shift=7.0, motion=5`), optional `Preset`/`Shift`/`MotionFrames`/`LightVaePath` DTO fields |

## Platform & Compatibility

`Glacier Studio` targets `.NET 10` (`net10.0`) on `Photino.Blazor 4.0.13` (WebView2 on Windows, WebKitGTK on Linux, WKWebView on macOS) and aligns 12 workspace packages (`Glacier.Agent 1.9.0`, `Glacier.Inference 1.13.1`, `Glacier.Serve 1.9.9`, `Glacier.MemEx 1.6.1`) via `Directory.Packages.props`.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — launch Glacier Studio, bind a workspace, and run your first local or cloud turn
- [User Manual](docs/manual.md) — workspace panes, composer pills, Memory/Skills/Routines modals, 6-tab Settings, built-in tools, and secret boundaries
- [Architecture](docs/architecture.md) — modular Blazor layout, zero-`eval` JS interop, `GlacierIntentRouter`, `Studio*` services, and `v1.5.0` dependency graph
- [Brand Guidelines](docs/brand-guidelines.md) and [Changelog](CHANGELOG.md) — Glacier Crest SVG mark, Obsidian/Glacial Cyan tokens, and release history (`v1.3.3`–`v1.5.2`)
- [v1.6 Harness Architecture RFC](docs/GLACIER_STUDIO_V16_RFC.md) — headless execution, KV-pinned compaction, interleaved thinking, and file/loop hardening design notes

## Part of the Glacier Ecosystem

`Glacier Studio` brings 12 libraries from the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem) together into an everyday engineering IDE:

- [Glacier.Agent](https://github.com/ian-cowley/Glacier.Agent) — autonomous ReAct execution, sandboxing, and MCP transport
- [Glacier.Serve](https://github.com/ian-cowley/Glacier.Serve) & [Glacier.Inference](https://github.com/ian-cowley/Glacier.Inference) — local `glacier-ai` and `glacier-cluster` GGUF inference servers
- [Glacier.Graph](https://github.com/ian-cowley/Glacier.Graph) & [Glacier.DocTree](https://github.com/ian-cowley/Glacier.DocTree) — workspace C# AST symbol graph and Markdown preview/diff outlines
- [Glacier.MemEx](https://github.com/ian-cowley/Glacier.MemEx) & [Glacier.Clavier](https://github.com/ian-cowley/Glacier.Clavier) — episodic trace consolidation and System-1 semantic intent routing

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
