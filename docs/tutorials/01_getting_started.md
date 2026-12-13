# Tutorial: Getting Started with Glacier Studio

This guide covers building `Glacier Studio`, selecting a workspace, connecting a local GGUF or cloud provider, and running your first chat and inline diff session.

## Prerequisites

- **.NET 10 SDK** installed (`net10.0` with Photino WebView2 on Windows, WebKitGTK on Linux, or WKWebView on macOS).
- Optional: local `.gguf` models in `$GLACIER_MODELS_DIR`, `~/.glacier/models`, `~/.lmstudio/models`, or `./models`, or an API key entered in Settings.

## Step 1: Build and Launch from Source

From the `Glacier.Studio` root directory:

```powershell
dotnet test Glacier.Studio.slnx -c Release
dotnet run --project src/Glacier.Studio/Glacier.Studio.csproj -c Release
```

Alternatively, extract a standalone archive (`glacier-studio-<version>-win-x64.zip` or `win-arm64.zip`) from GitHub Releases and run `Glacier.Studio.exe`.

## Step 2: Select a Workspace and Provider

1. Click `+` beside the workspace pill in the chat header and pick a local repository folder.
2. Press `Ctrl+,` to open **Settings**.
3. Under **Providers & Connections**, select a local endpoint (`Glacier.Inference :5055`, `Glacier.Cluster :8080`, `Ollama`, `LM Studio`, `NPU Sidecar`) or configure a cloud provider key.
4. Optionally open **Inspector** (`Ctrl+B`) -> **System** to launch a discovered `.gguf` model directly from the cockpit.

## Step 3: Run Commands and Inspect Diffs

In the composer:

- Use **Ask / Auto** to require inline approval (`ToolApprovalBanner`) before `edit_file`, `write_file`, `delete_file`, or `run_command` executes.
- Use **Direct / Team N×** to choose single-model turns or multi-worker dispatch.
- Type `@` to reference workspace files or run built-in slash commands:

```text
/inspect Glacier.Studio.slnx
/graph GlacierAgentEngine
/terminal dotnet test Glacier.Studio.slnx -c Release
```

Press `Ctrl+K` for the Command Palette, or `Ctrl+Shift+H` to toggle Compact HUD Mode.

## Step 4: Next Stops

- Read [`docs/manual.md`](../manual.md) for `MemoryModal`, `SKILL.md` management, `/schedule` routines, and secret redaction rules.
- Read [`docs/architecture.md`](../architecture.md) for `GlacierAgentEngine` and `GlacierIntentRouter` internals.
