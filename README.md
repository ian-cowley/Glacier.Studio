![Glacier.Studio Banner](assets/banner.jpg)

# Glacier Studio

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Desktop App](https://img.shields.io/badge/Desktop-Photino%20WebView2-06b6d4.svg)](https://www.tryphotino.io/)
[![Build & Release](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier Studio` (`v1.5.0`, **Glacier Software**) is a pure C# .NET 10 native desktop AI coding IDE and local runtime control panel built on Photino WebView2. It pairs a multi-turn ReAct coding assistant with an integrated PowerShell/shell console, live C# AST symbol graph (`Glacier.Graph`), zero-copy document/diff inspector (`Glacier.DocTree`), persistent MemEx memory and `SKILL.md` workflows, scheduled routines, and single-node or Strix Team distributed GPU inference launchers.

It gives engineers one desktop window to chat with local GGUF models, AMD XDNA 2 NPU sidecars, or cloud APIs while editing files, running builds, approving mutating tools, and managing single-node or distributed `glacier-ai` and `glacier-cluster` servers.

![Glacier.Studio 3-Pane Desktop Cockpit](assets/screenshot.png)

![Local Inference & Cluster Cockpit](assets/system-cockpit.png)

## Install

Download a standalone archive (`glacier-studio-<version>-win-x64.zip` or `win-arm64.zip`) from [GitHub Releases](https://github.com/ian-cowley/Glacier.Studio/releases) and launch `Glacier.Studio.exe`, or build and run from source with the .NET 10 SDK:

```powershell
git clone https://github.com/ian-cowley/Glacier.Studio.git
cd Glacier.Studio
dotnet run --project src/Glacier.Studio/Glacier.Studio.csproj -c Release
```

## Quick Start

1. Launch `Glacier.Studio`, then click `+` next to the workspace pill in the chat header to select a repository directory.
2. Press `Ctrl+K` for the **Command Palette**, `Ctrl+,` for the **6-tab Settings modal** (`General & Appearance`, `Providers & Connections`, `Local Runtimes`, `Cluster & Distributed`, `Tools & MCP`, `Security & Keys`), or `Ctrl+Shift+H` for **Compact HUD Mode**.
3. Click **Inspector** (`Ctrl+B`) to expand the 3+2 right drawer (`Agents`, `Files`, `Output`, plus overflow `Graph` and `System`), open **System** for the `< 1`-screen live runtime cockpit, and start a discovered GGUF model (from `$GLACIER_MODELS_DIR`, `~/.glacier/models`, `~/.lmstudio/models`, or `./models`).
4. Enter a prompt, `@file` mention, or slash command in the composer (using the compact **Target**, **Ask/Auto**, **Direct/Team N×**, **Think/Fast**, and **Context** pills):

```text
/inspect Glacier.Studio.slnx
/graph GlacierAgentEngine
/terminal dotnet test Glacier.Studio.slnx -c Release
```

## What You Can Do

- **Chat, replay, and gate mutating tools:** Stream OpenAI/Ollama SSE responses with explicit `Think` / `Fast` (`enable_thinking`) control, collapse `<think>` reasoning sections, cancel active turns, **Regenerate** or **Edit & Replay** prompts (`MessageTurnCard`), dispatch across **Strix Team** (`Direct` / `Team N×`), and approve or deny `edit_file`, `write_file`, `delete_file`, `write_memory`, or `run_command` via `ToolApprovalBanner`.
- **Navigate via Command Palette, themes, and Compact HUD:** Open `CommandPaletteModal` with `Ctrl+K` (`Ctrl+,` Settings, `Ctrl+B` Inspector drawer, `Ctrl+Shift+H` Compact HUD, `Ctrl+N` new thread, `Esc` dismiss), pick `dark`, `light`, or `system` themes with allowlisted accent presets (`Glacial Cyan`, `Emerald`, `Amber`, `Violet`, `Rose`), choose base font size (`12 px–16 px`), and scale the UI (`75%–175%`) with `--gs-zoom` viewport containment.
- **Persist memory, `SKILL.md` workflows, and routines:** Curate `~/.glacier/USER.md` and `.glacier/studio/MEMORY.md`, consolidate episodic `Glacier.MemEx` traces (with opt-in NPU semantic embeddings), search past sessions via BM25, manage workspace/global `SKILL.md` skills (`/learn`, `/memory skills`), and schedule persistent recurring routines (`/schedule weekdays 09:00 /status`, `/routines`).
- **Inspect workspace files, diffs, and runtimes:** Browse the collapsible workspace file tree, view unified diffs (session baseline or `git diff HEAD` fallback), edit and atomically save non-truncated workspace files inline in **Raw** mode, query the background C# symbol graph (`Glacier.Graph`), run commands in **Output**, and launch `glacier-ai` (`:5055`), `glacier-cluster` (`:8080` / `:5056`), or NPU sidecars.
- **Keep API keys and workspace files contained:** Isolate per-provider API keys (`StudioSecretProtector` with Windows DPAPI or AES-256-GCM V3 AAD `"GST\x03"` backed by a `0600` keyfile), block `.env*`/vault secrets across file tools, `@mentions`, and skills (`ContainsSensitiveSecretTarget`), enforce `ActiveWorkspaceRoot` bounds per turn, route web calls through `s_ssrfHardenedWebInvoker`, and run zero-`eval` browser interop via `wwwroot/js/studioInterop.js`.

## Platform & Compatibility

`Glacier.Studio` targets `.NET 10` (`net10.0`) using Photino (`Photino.Blazor 4.0.13` desktop WebView2 shell on Windows). Workspace packages (`Glacier.Agent 1.9.0`, `Glacier.Clavier 1.2.2`, `Glacier.Cluster 1.4.4`, `Glacier.DocTree 1.3.2`, `Glacier.Gpu 1.3.0`, `Glacier.Graph 1.3.0`, `Glacier.Inference 1.13.1`, `Glacier.MemEx 1.6.1`, `Glacier.Polaris 1.2.7`, `Glacier.Rag 1.5.1`, `Glacier.Serve 1.9.9`, `Glacier.Vector 1.5.0`) resolve via central package versions in `Directory.Packages.props`.

## Documentation

- [User Manual](docs/manual.md) — Workspace panes, composer pills, Memory/Skills/Routines modals, 6-tab Settings, built-in tools, and secret boundaries
- [Architecture](docs/architecture.md) — Modular Blazor UI layout, zero-`eval` JS interop, `GlacierIntentRouter`, `Glacier.MemEx` / `Studio*` services, and `v1.5.0` dependency graph
- [Brand Guidelines](docs/brand-guidelines.md) — Glacier Crest SVG mark, Obsidian/Glacial Cyan tokens, WCAG AA contrast, and typography rules
- [Changelog](CHANGELOG.md) — Release history (`v1.3.3` through `v1.5.0`)

## License & Credits

Licensed under the [MIT License](LICENSE).

Published by **Glacier Software** (`glaciersoftware.dev`) — developed by Ian Cowley.
