![Glacier.Studio Banner](assets/banner.jpg)

# Glacier.Studio

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-purple.svg)](https://dotnet.microsoft.com/)
[![Desktop App](https://img.shields.io/badge/Desktop-Native%20Photino%20WebView2-00e5ff.svg)](https://www.tryphotino.io/)
[![Build & Release](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Studio/actions/workflows/release.yml)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-66fcf1.svg)](https://glaciersoftware.dev/)

`Glacier.Studio` (`v1.4.1`) is a native desktop AI coding environment and local runtime control panel built with .NET 10 and Photino WebView2. It pairs a multi-turn ReAct coding assistant with an integrated PowerShell/shell console, a live C# workspace symbol graph, a document outline inspector, and local or multi-node GPU inference launchers.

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

1. Launch `Glacier.Studio`, then click `+` under **Projects** in the left sidebar (or click the bottom-left workspace pill) to select a repository directory.
2. Press `Ctrl+K` for the **Command Palette** or `Ctrl+,` to open the **6-tab Settings modal** (`General & Appearance`, `Providers & Connections`, `Local Runtimes`, `Cluster & Distributed`, `Tools & MCP`, `Security & Keys`).
3. Open **Right Drawer → System** (`SystemCockpitTab`) for the `< 1`-screen live runtime cockpit, click **Start Server** on a discovered GGUF model (from `$GLACIER_MODELS_DIR`, `~/.glacier/models`, `~/.lmstudio/models`, or `./models`), or follow `Configure...` deep-links straight to the matching Settings tab.
4. Enter a prompt or slash command in the center composer:

```text
/inspect Glacier.Studio.slnx
/graph GlacierAgentEngine
/terminal dotnet test Glacier.Studio.slnx -c Release
```

## What You Can Do

- **Chat, replay, and gate mutating tools:** Stream OpenAI/Ollama SSE responses, collapse `<think>` reasoning sections, cancel active turns, **Regenerate** assistant turns or **Edit** and replay user prompts (`MessageTurnCard`), and approve or deny `write_file`, `delete_file`, or `run_command` via the inline `ToolApprovalBanner`.
- **Navigate via Command Palette and themes:** Open `CommandPaletteModal` with `Ctrl+K` (plus `Ctrl+,` for Settings, `Ctrl+B` for the right drawer, `Ctrl+N` for a new thread, and `Esc` to dismiss), switch `dark`, `light`, or `system` themes, pick a base font size (`12 px–16 px` in Settings), and scale the UI (`75%–175%`) with `--gs-zoom` viewport containment.
- **Launch runtimes and manage remote nodes:** Start, probe, and stop `glacier-ai` (`Glacier.Inference.Cli`) on port `5055`, configure `glacier-cluster` coordinator or worker stages (`:8080` / `:5056`), trigger `SleepMemory` consolidation, probe FastFlowLM / Lemonade NPU sidecars, and add or switch `RemoteNodeProfile` targets in **Cluster & Distributed**.
- **Inspect workspace code, docs, and terminal:** Browse Markdown and source headings with click-to-scroll line numbers and workspace `data:image/` previews (`Glacier.DocTree`), query the background-indexed C# symbol graph (`Glacier.Graph`), run commands in the **Terminal** tab, and load stdio MCP servers from `~/.gemini/config/mcp_config.json`.
- **Keep API keys and web tools contained:** Isolate per-provider API keys (`StudioSecretProtector` with Windows DPAPI or AES-256-GCM V3 AAD `"GST\x03"` backed by a `0600` keyfile), enforce dynamic `ActiveWorkspaceRoot` bounds per turn, route web calls through `s_ssrfHardenedWebInvoker`, and run zero-`eval` browser interop via `wwwroot/js/studioInterop.js`.

## Platform & Compatibility

`Glacier.Studio` targets `.NET 10` (`net10.0`) using Photino (`Photino.Blazor` desktop WebView2 shell on Windows). Workspace packages (`Glacier.Clavier 1.2.2`, `Glacier.Cluster 1.4.3`, `Glacier.DocTree 1.3.2`, `Glacier.Gpu 1.3.0`, `Glacier.Graph 1.3.0`, `Glacier.Inference 1.12.0`, `Glacier.Polaris 1.2.7`, `Glacier.Rag 1.4.6`, `Glacier.Serve 1.9.5`, `Glacier.Vector 1.4.0`) resolve via central package versions in `Directory.Packages.props`.

## Documentation

- [User Manual](docs/manual.md) — Panes, 6-tab Settings modal, Command Palette, tool approval gate, runtime cockpit, MCP config, and secret storage
- [Architecture](docs/architecture.md) — Modular Blazor UI layout, zero-`eval` JS interop, `GlacierIntentRouter`, runtime launcher, AST indexer, and `v1.4.1` dependency layout
- [Changelog](CHANGELOG.md) — Release history (`v1.3.3` through `v1.4.1`)

## License & Credits

Licensed under the [MIT License](LICENSE).

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
