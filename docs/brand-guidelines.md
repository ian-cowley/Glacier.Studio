# Glacier Studio Brand & UI Implementation Guide

This specification applies the [Glacier Software Brand & Design Guidelines](../../docs/BRAND_GUIDELINES.md) to `Glacier.Studio` (`.NET 10+` platform + Photino WebView2 desktop shell).

---

## 1. Desktop Chrome & Asset Inventory

| Surface | File | Target Standard |
| :--- | :--- | :--- |
| **Assembly / Package Metadata** | `src/Glacier.Studio/Glacier.Studio.csproj` | `<ApplicationTitle>Glacier Studio</ApplicationTitle>`, `<Company>Glacier Software</Company>`, aligned `<Version>`. |
| **Native Window Title** | `src/Glacier.Studio/Program.cs` | `.SetTitle("Glacier Studio")`; fallback HTML title `Glacier Studio`. |
| **Startup Splash & Favicon** | `src/Glacier.Studio/wwwroot/index.html` | `<title>Glacier Studio</title>`, `<link rel="icon" type="image/svg+xml" href="favicon.svg" />`, `#0f1014` backdrop, `64px` inline SVG Glacier Crest, `INITIALIZING GLACIER STUDIO...` (retire `❄️` and `#080c14` / `#00e5ff`). |
| **Favicon Asset** | `src/Glacier.Studio/wwwroot/favicon.svg` | `64×64` 3-facet Glacier Crest with `@media (prefers-color-scheme: light)` cyan polarity. |
| **Desktop Window & Exe Icon** | `src/Glacier.Studio/wwwroot/app.ico`, `app-icon.png` | Multi-resolution (`16–256px`) ICO + `256px` PNG Glacier Crest on Matte Obsidian tile; embedded via `<ApplicationIcon>` and Photino `SetIconFile(...)`. |
| **Sidebar Brand Header** | `src/Glacier.Studio/Components/Sidebar/StudioSidebar.razor` | `<GlacierBrandMark SizePx="18" Decorative="true" />` inside `.gs-brand-mark` (`24×24px`), followed by `Glacier Studio` (retire plain `G` text glyph). |
| **About Card** | `src/Glacier.Studio/Components/Settings/SettingsGeneralTab.razor` | `32px` `<GlacierBrandMark SizePx="32" />`, version readout, and `Glacier Software (glaciersoftware.dev)` attribution. |
| **Repository Banner** | `assets/banner.jpg` | `1600×460` (`3.48:1`) Matte Obsidian + 3-facet Glacier Crest banner generated via `../scripts/generate_glacier_banner.py` (`GLACIER STUDIO` / `Glacier Software`). |
| **Welcome & Console Copy** | `GlacierDocTreePreviewService.cs`, `GlacierConsoleService.cs` | Retire `❄️` and `Antigravity 2` strings; use `Glacier Studio` technical welcome text. |

---

## 2. CSS Token Contract (`wwwroot/app.css`)

### Surface, Typography & Default Accent Tokens

Define root typography and Glacial Cyan defaults in `:root` and `[data-theme="light"]`, eliminating generic Tailwind blue (`#3b82f6` / `#2563eb` / `#60a5fa`):

```css
:root {
    --font-sans: "Inter", -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    --font-mono: "JetBrains Mono", "Cascadia Mono", Consolas, monospace;

    --bg-base: #0f1014;
    --bg-panel: #131419;
    --bg-elevated: #181a20;
    --bg-interactive: #1e2028;
    --bg-hover: #252832;
    --bg-code: #0b0c0f;

    --border-subtle: #232630;
    --border-default: #2b2f3a;
    --border-focus: #06b6d4;

    --text-primary: #e5e7eb;
    --text-secondary: #9ca3af;
    --text-muted: #8b93a3;

    --accent-primary: #06b6d4;
    --accent-hover: #0891b2;
    --accent-text: #22d3ee;
    --accent-subtle: #06b6d426;
    --accent-on-primary: #06131a;
    --accent-border: color-mix(in srgb, var(--accent-primary) 32%, transparent);
}

[data-theme="light"] {
    --bg-base: #f8fafc;
    --bg-panel: #f1f5f9;
    --bg-elevated: #ffffff;
    --bg-interactive: #e2e8f0;
    --bg-hover: #cbd5e1;
    --bg-code: #f1f5f9;

    --border-subtle: #cbd5e1;
    --border-default: #94a3b8;
    --border-focus: #0891b2;

    --text-primary: #0f172a;
    --text-secondary: #334155;
    --text-muted: #475569;

    --accent-primary: #0891b2;
    --accent-hover: #0e7490;
    --accent-text: #0e7490;
    --accent-subtle: #0891b21f;
    --accent-on-primary: #06131a;
}
```

### Hardcoded Accent Cleanup

Replace all hardcoded `#3b82f6`, `rgba(59, 130, 246, ...)`, `#60a5fa`, and `#93c5fd` declarations in `wwwroot/app.css` and `SettingsClusterTab.razor` with `var(--accent-subtle)`, `var(--accent-border)`, and `var(--accent-text)` across:

- `.gs-status-badge.executingtool` / `.executingtools`
- `.gs-turn-live-bar` and `.gs-typing-dots`
- `.gs-console-src.agent`
- `.gs-runtime-quick-btn` (normal & hover)
- `.gs-agents-run-bar`, `.gs-worker-card.busy`, `.gs-dispatch-chip.running`, `.gs-speedup-pill`
- `.gs-diff-line.hunk`
- `SettingsClusterTab.razor` stage index tag (`S1`, `S2`)

### Telemetry `tabular-nums` Selectors

Apply `font-variant-numeric: tabular-nums;` to `.gs-turn-timer-pill`, `.gs-composer-chip`, `.gs-worker-metrics`, `.gs-dispatch-chip`, `.gs-speedup-pill`, `.gs-cockpit-card`, `.gs-diff-ln`, `.gs-session-time`, `.gs-session-count-badge`, and `.gs-zoom-value`.

---

## 3. Security & Theme Architecture

Studio enforces zero arbitrary CSS injection and zero `eval` in WebView2:

1. **`StudioThemeService.cs`:**
   - `Presets` exposes only the 5 allowlisted IDs: `["cyan", "emerald", "amber", "violet", "rose"]`.
   - `NormalizePresetId` / `TryGetPreset` map brand aliases (`"glacial"`, `"ice"`, `"glacial-cyan"`) to `"cyan"` without altering `Presets` order or count.
   - `GetCssVariables(id, isLightTheme)` returns **strictly 4 variables**: `--accent-primary`, `--accent-hover`, `--accent-text`, `--accent-subtle`, each validated against `^#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?$`.
   - Derived border/tint tokens (`--accent-border`) are computed purely in CSS via `color-mix()` so the 4-variable JS interop contract stays sealed.
2. **`wwwroot/js/studioInterop.js`:**
   - `applyAppearance(theme, fontSizePx, accentVars)` checks `ALLOWED_ACCENT_VARS` and `SAFE_HEX_COLOR_RE` before calling `root.style.setProperty(...)`.

---

## 4. Blazor Iconography & Component Mapping

Use `GlacierBrandMark.razor` (`Components/Shared/GlacierBrandMark.razor`) for all crest placements:

```razor
<GlacierBrandMark SizePx="18" Decorative="true" />
<GlacierBrandMark SizePx="32" Monochrome="false" AriaLabel="Glacier Software" />
```

Replace raw Unicode chrome glyphs in `StudioSidebar.razor`, `ChatPanel.razor`, `ChatComposer.razor`, `AgentsTeamTab.razor`, `SystemCockpitTab.razor`, and `SettingsModal.razor` with `1.5px`-stroke inline SVG icons (`14px`–`16px`, `stroke="currentColor"`, `aria-hidden="true"`).

---

## 5. Pre-Ship Verification & Test Constraints

Before committing brand updates across `Glacier.Studio`, verify these test invariants remain green:

- **`StudioRoutinesAndThemesTests`:**
  - `StudioThemeService.Presets.Select(p => p.Id)` must remain `["cyan", "emerald", "amber", "violet", "rose"]`.
  - `StudioThemeService.GetCssVariables(...)` must return exactly 4 safe-hex entries.
- **`GlacierStudioStateTests` & `StudioUpgradesUiTests`:**
  - Default `AccentPreset` must normalize to `"cyan"`; `data-testid="accent-swatch-@preset.Id"` attributes must remain intact.
- **`GlacierAgentEngineTests`:**
  - `SystemPrompt_InAgentMode_RegistersToolsAndGuidelines` asserts `"Glacier Studio Autonomous Agent"`, `SlashCommand_Help_ReturnsCommandCatalog` asserts `"Glacier Studio Slash Commands"`, and `SlashCommand_Status_*` asserts `"Glacier Studio Status"`. Update tests in lockstep if modifying system prompt brand phrasing.
- **`GlacierStudioWebViewE2ETests` & `GlacierStudioWorkspaceAndZoomTests`:**
  - Keep `#gsThemeSelect`, `#gsFontSizeSelect`, `.gs-brand-mark`, `.gs-sidebar`, `.gs-chat-header`, `.gs-chat-header-title` (`>= 85px` width at `1080×720` / `1480×940`), and `--gs-zoom` viewport containment intact.
