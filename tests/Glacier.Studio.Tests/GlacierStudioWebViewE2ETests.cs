namespace Glacier.Studio.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Playwright;
using Xunit;

[Trait("Category", "E2E")]
public class GlacierStudioWebViewE2ETests
{
    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string? FindBuiltStudioExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string? repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", ".."));
        string releaseExe = Path.Combine(repoRoot, "src", "Glacier.Studio", "bin", "Release", "net10.0", "Glacier.Studio.exe");
        if (File.Exists(releaseExe)) return releaseExe;
        string debugExe = Path.Combine(repoRoot, "src", "Glacier.Studio", "bin", "Debug", "net10.0", "Glacier.Studio.exe");
        return File.Exists(debugExe) ? debugExe : null;
    }

    private static string ResolveScreenshotDir()
    {
        string? overrideDir = Environment.GetEnvironmentVariable("GLACIER_E2E_SCREENSHOT_DIR");
        string dir = !string.IsNullOrWhiteSpace(overrideDir)
            ? overrideDir
            : Path.Combine(Path.GetTempPath(), "glacier_studio_e2e_screenshots");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task WaitForCdpReadyAsync(int cdpPort, int maxAttempts = 60, int delayMs = 250)
    {
        using var handler = new HttpClientHandler { UseProxy = false };
        using var probe = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };

        for (int i = 0; i < maxAttempts; i++)
        {
            try
            {
                using var resp = await probe.GetAsync($"http://localhost:{cdpPort}/json/version");
                if (resp.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch
            {
                // WebView2 DevTools endpoint still initializing
            }

            await Task.Delay(delayMs);
        }

        throw new TimeoutException($"WebView2 CDP endpoint http://localhost:{cdpPort}/json/version did not become ready within {maxAttempts * delayMs} ms.");
    }

    private static async Task<string?> CheckHorizontalOverflowOrClippedHeaderAsync(
        IPage page,
        ICDPSession? cdp = null,
        int? targetWidth = null,
        int? targetHeight = null)
    {
        if (targetWidth.HasValue && targetHeight.HasValue)
        {
            await page.SetViewportSizeAsync(targetWidth.Value, targetHeight.Value);
            await page.WaitForTimeoutAsync(200);
        }

        string? result = await page.EvaluateAsync<string?>(@"() => {
            const docEl = document.documentElement;
            if (docEl.scrollWidth > window.innerWidth) {
                return `Horizontal overflow at ${window.innerWidth}x${window.innerHeight}: scrollWidth=${docEl.scrollWidth} > innerWidth=${window.innerWidth}`;
            }

            const header = document.querySelector('.gs-chat-header');
            if (header) {
                const hRect = header.getBoundingClientRect();
                if (hRect.right > window.innerWidth + 1) {
                    return `Header overflows viewport at ${window.innerWidth}x${window.innerHeight}: right=${hRect.right} > innerWidth=${window.innerWidth}`;
                }
                const controls = header.querySelectorAll('button, select, input, .gs-chat-header-title, .gs-status-badge');
                for (const el of controls) {
                    const style = window.getComputedStyle(el);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const r = el.getBoundingClientRect();
                    if (r.width === 0 && r.height === 0) continue;
                    if (r.right > hRect.right + 1 || r.left < hRect.left - 1) {
                        return `Header control clipped at ${window.innerWidth}x${window.innerHeight}: '${el.className || el.tagName}' rect=[${r.left.toFixed(1)}, ${r.right.toFixed(1)}] outside header=[${hRect.left.toFixed(1)}, ${hRect.right.toFixed(1)}]`;
                    }
                    if (el.classList.contains('gs-chat-header-title') && r.width < 85) {
                        return `Chat header title crushed at ${window.innerWidth}x${window.innerHeight}: width=${r.width.toFixed(1)}px < 85px (text='${el.textContent?.trim()}')`;
                    }
                    if (window.innerWidth >= 1280 && el.classList.contains('gs-chat-header-title') && el.scrollWidth > el.clientWidth + 1) {
                        return `Chat header title truncated at ${window.innerWidth}x${window.innerHeight}: width=${r.width.toFixed(1)}px, scrollWidth=${el.scrollWidth}px, text='${el.textContent?.trim()}'`;
                    }
                }
            }

            const composerFooter = document.querySelector('.gs-composer-footer');
            if (composerFooter) {
                const fRect = composerFooter.getBoundingClientRect();
                if (fRect.right > window.innerWidth + 1) {
                    return `Composer footer overflows viewport at ${window.innerWidth}x${window.innerHeight}: right=${fRect.right} > innerWidth=${window.innerWidth}`;
                }
                const fControls = composerFooter.querySelectorAll('button');
                for (const el of fControls) {
                    const style = window.getComputedStyle(el);
                    if (style.display === 'none' || style.visibility === 'hidden') continue;
                    const r = el.getBoundingClientRect();
                    if (r.width === 0 && r.height === 0) continue;
                    if (r.right > fRect.right + 1 || r.left < fRect.left - 1) {
                        return `Composer control clipped at ${window.innerWidth}x${window.innerHeight}: '${el.className || el.tagName}' rect=[${r.left.toFixed(1)}, ${r.right.toFixed(1)}] outside footer=[${fRect.left.toFixed(1)}, ${fRect.right.toFixed(1)}]`;
                    }
                }
            }

            return null;
        }");

        if (targetWidth.HasValue && targetHeight.HasValue && cdp != null)
        {
            await cdp.SendAsync("Emulation.clearDeviceMetricsOverride");
            await page.WaitForTimeoutAsync(150);
        }

        return result;
    }

    [Fact]
    public async Task DesktopApp_Playwright_WebView2_WalksTabsModalsAndControls()
    {
        if (Environment.GetEnvironmentVariable("GLACIER_RUN_E2E") != "1")
        {
            return;
        }

        string? exePath = FindBuiltStudioExe();
        Assert.False(string.IsNullOrEmpty(exePath), "Glacier.Studio.exe not found. Build Release or Debug first.");

        int cdpPort = GetFreeTcpPort();
        string userDataDir = Path.Combine(Path.GetTempPath(), "glacier_wv2_e2e_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(userDataDir);

        string? prevNoProxy = Environment.GetEnvironmentVariable("NO_PROXY");
        string? prevLowerNoProxy = Environment.GetEnvironmentVariable("no_proxy");
        Environment.SetEnvironmentVariable("NO_PROXY", "localhost,127.0.0.1");
        Environment.SetEnvironmentVariable("no_proxy", "localhost,127.0.0.1");

        var psi = new ProcessStartInfo
        {
            FileName = exePath!,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false
        };
        psi.Environment["WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS"] = $"--remote-debugging-port={cdpPort}";
        psi.Environment["WEBVIEW2_USER_DATA_FOLDER"] = userDataDir;
        psi.Environment["NO_PROXY"] = "localhost,127.0.0.1";
        psi.Environment["no_proxy"] = "localhost,127.0.0.1";

        using var proc = Process.Start(psi);
        Assert.NotNull(proc);

        try
        {
            await WaitForCdpReadyAsync(cdpPort);

            using var playwright = await Playwright.CreateAsync();
            await using var browser = await playwright.Chromium.ConnectOverCDPAsync($"http://localhost:{cdpPort}");
            var page = browser.Contexts[0].Pages[0];
            await using var cdp = await page.Context.NewCDPSessionAsync(page);
            await page.WaitForSelectorAsync("button.gs-new-chat-btn");

            // Ensure baseline zoom is 100% via Settings -> General & Appearance
            await page.ClickAsync("button.gs-settings-trigger-btn");
            await page.WaitForSelectorAsync("div.gs-modal-card[role='dialog']");
            var zoomValue = page.Locator("div.gs-modal-card button.gs-zoom-value");
            if ((await zoomValue.InnerTextAsync()).Trim() != "100%")
            {
                await zoomValue.ClickAsync();
                await Assertions.Expect(zoomValue).ToHaveTextAsync("100%");
            }

            // Zoom controls (+10%, -10%, Reset 100%) and verify container stays inside viewport at 110%
            var zoomIn = page.Locator("div.gs-modal-card button.gs-zoom-btn[title='Zoom In']");
            var zoomOut = page.Locator("div.gs-modal-card button.gs-zoom-btn[title='Zoom Out']");
            await zoomIn.ClickAsync();
            await Assertions.Expect(zoomValue).ToHaveTextAsync("110%");
            bool zoomedContained = await page.EvaluateAsync<bool>(@"() => {
                const c = document.querySelector('.gs-container');
                const f = document.querySelector('.gs-sidebar-footer');
                if (!c || !f) return false;
                const cr = c.getBoundingClientRect();
                const fr = f.getBoundingClientRect();
                return cr.right <= window.innerWidth + 1 && cr.bottom <= window.innerHeight + 1 && fr.bottom <= window.innerHeight + 1;
            }");
            Assert.True(zoomedContained, "Zooming to 110% overflowed .gs-container or .gs-sidebar-footer outside the viewport.");
            await zoomOut.ClickAsync();
            await Assertions.Expect(zoomValue).ToHaveTextAsync("100%");
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator("div.gs-modal-card")).ToHaveCountAsync(0);

            // Minimalist default: right drawer is collapsed by default
            await Assertions.Expect(page.Locator("[data-testid='right-drawer']")).ToHaveCountAsync(0);
            Assert.True(await page.Locator("[data-testid='inspector-toggle-btn']").IsVisibleAsync());

            var layoutIssues = new System.Collections.Generic.List<string>();
            string screenshotDir = ResolveScreenshotDir();
            if (await CheckHorizontalOverflowOrClippedHeaderAsync(page) is { } issueNative)
            {
                layoutIssues.Add(issueNative);
            }
            if (await CheckHorizontalOverflowOrClippedHeaderAsync(page, cdp, 1480, 940) is { } issue1480)
            {
                layoutIssues.Add(issue1480);
            }

            // 1. Sidebar: New Thread, Search Filter/Clear, Compact Workspace Controls
            var sessionItems = page.Locator(".gs-session-item");
            int initialSessionCount = await sessionItems.CountAsync();
            await page.ClickAsync("button.gs-new-chat-btn");
            await Assertions.Expect(sessionItems).ToHaveCountAsync(initialSessionCount + 1);

            await page.FillAsync("input.gs-session-search-input", "__no_matching_thread_e2e__");
            await page.WaitForSelectorAsync(".gs-no-sessions");
            await page.FillAsync("input.gs-session-search-input", "New");
            await sessionItems.First.WaitForAsync();
            Assert.True(await sessionItems.CountAsync() >= 1);
            await page.ClickAsync("button.gs-search-clear-btn");
            await Assertions.Expect(sessionItems).ToHaveCountAsync(initialSessionCount + 1);

            // Clean up the extra thread so sidebar stays clean
            await page.Locator(".gs-session-item.active button.gs-session-delete").ClickAsync();
            await Assertions.Expect(sessionItems).ToHaveCountAsync(initialSessionCount);

            // Compact workspace folder pill + add button
            Assert.True(await page.Locator("button.gs-project-add-btn").IsVisibleAsync());
            Assert.True(await page.Locator("button.gs-workspace-btn").IsVisibleAsync());

            // 2. Expand Right Drawer: 3 Primary Tabs (Agents, Files, Output) + Overflow (Graph, System)
            await page.ClickAsync("[data-testid='inspector-toggle-btn']");
            await page.WaitForSelectorAsync("[data-testid='right-drawer']");
            var auxTabs = page.Locator("button.gs-aux-tab");
            await Assertions.Expect(auxTabs).ToHaveCountAsync(3);

            // 2a. Agents Tab
            await page.WaitForSelectorAsync("[data-testid='agents-team-tab']");

            // 2b. Files Tab: workspace images resolved to data URIs + Preview/Raw/Outline toggles
            await page.ClickAsync("button.gs-aux-tab[data-tab='doc']");
            await page.WaitForSelectorAsync(".gs-doc-viewer.formatted");
            int loadedWorkspaceImages = await page.EvaluateAsync<int>(@"() => {
                const imgs = Array.from(document.querySelectorAll('.gs-doc-viewer.formatted img'));
                return imgs.filter(img =>
                    typeof img.src === 'string' &&
                    img.src.startsWith('data:image/') &&
                    img.complete &&
                    img.naturalWidth > 0 &&
                    img.getBoundingClientRect().height > 40).length;
            }");
            Assert.True(loadedWorkspaceImages >= 1, "Expected at least one workspace image in README.md to render as a loaded block data:image URI (>40px tall).");

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(screenshotDir, "after_main_workspace.png")
            });

            await page.Locator("button.gs-toggle-btn:has-text('Raw')").ClickAsync();
            await page.WaitForSelectorAsync("pre.gs-doc-viewer.raw");
            await page.Locator("button.gs-toggle-btn:has-text('Preview')").ClickAsync();
            await page.WaitForSelectorAsync(".gs-doc-viewer.formatted");
            await page.Locator("button.gs-toggle-btn:has-text('Outline')").ClickAsync();
            await Assertions.Expect(page.Locator(".gs-doc-outline")).ToHaveCountAsync(0);
            await page.Locator("button.gs-toggle-btn:has-text('Outline')").ClickAsync();
            await page.WaitForSelectorAsync(".gs-doc-outline");

            // 2c. Output (Terminal) Tab
            await page.ClickAsync("button.gs-aux-tab[data-tab='console']");
            await page.WaitForSelectorAsync(".gs-terminal-window");
            await page.FillAsync("input.gs-console-input", "dotnet --version");
            await page.ClickAsync("button.gs-console-btn");
            await Assertions.Expect(page.Locator(".gs-terminal-window")).ToContainTextAsync("dotnet --version");

            // Reveal overflow tabs (Graph & System) via '...'
            await page.ClickAsync("[data-testid='drawer-overflow-btn']");
            await Assertions.Expect(auxTabs).ToHaveCountAsync(5);

            // 2d. Graph Tab
            await page.ClickAsync("button.gs-aux-tab[data-tab='graph']");
            var graphFilter = page.Locator("input[aria-label='Filter knowledge graph']");
            await graphFilter.WaitForAsync();
            await graphFilter.FillAsync("Glacier");
            await page.Locator(".gs-mcp-tab span.gs-quick-cmd:has-text('Workspace')").ClickAsync();
            await page.WaitForSelectorAsync(".gs-mcp-tab .gs-doc-viewer.formatted");

            // 2e. System Cockpit Tab: < 1-screen height, zero config inputs/selects, working Configure... deep-link
            await page.ClickAsync("button.gs-aux-tab[data-tab='telemetry']");
            await page.WaitForSelectorAsync("div.gs-cockpit-tab");
            Assert.Equal(0, await page.Locator("div.gs-cockpit-tab input, div.gs-cockpit-tab select").CountAsync());

            double cockpitHeight = await page.EvaluateAsync<double>(@"() => {
                const el = document.querySelector('div.gs-cockpit-tab');
                return el ? el.scrollHeight : 9999;
            }");
            Assert.True(cockpitHeight <= 940, $"Expected clean < 1-screen System cockpit (<= 940px), got {cockpitHeight}px.");

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(screenshotDir, "after_system_cockpit.png")
            });

            // Deep-link from System Cockpit -> Settings -> Local Runtimes
            await page.Locator("div.gs-cockpit-tab button.gs-configure-link:has-text('Configure...')").First.ClickAsync();
            await page.WaitForSelectorAsync("div.gs-modal-card[role='dialog']");
            await Assertions.Expect(page.Locator("button.gs-modal-nav-item.active")).ToContainTextAsync("Local Runtimes");
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator("div.gs-modal-card")).ToHaveCountAsync(0);

            // 3. Settings Modal: All 6 Tabs, Strix Team Settings, Collapsible Legacy RemoteNodeProfile Add/Remove, Esc Close
            await page.ClickAsync("button.gs-settings-trigger-btn");
            await page.WaitForSelectorAsync("div.gs-modal-card[role='dialog']");
            var modalTabs = page.Locator("button.gs-modal-nav-item");
            Assert.Equal(6, await modalTabs.CountAsync());

            // Tab 0: General & Appearance
            await modalTabs.Nth(0).ClickAsync();
            await page.WaitForSelectorAsync("#gsThemeSelect");
            await page.WaitForSelectorAsync("#gsFontSizeSelect");

            // Tab 1: Providers & Connections + Endpoint validation feedback
            await modalTabs.Nth(1).ClickAsync();
            await page.WaitForSelectorAsync("#gsProviderSelect");
            string originalProvider = await page.Locator("#gsProviderSelect").InputValueAsync();
            string originalEndpoint = await page.Locator("#gsEndpointInput").InputValueAsync();
            await page.FillAsync("#gsEndpointInput", "invalid-url");
            await page.ClickAsync("button.gs-btn-test-conn");
            await Assertions.Expect(page.Locator(".gs-test-result.failed")).ToContainTextAsync("Invalid URL");
            await page.FillAsync("#gsEndpointInput", originalEndpoint);

            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(screenshotDir, "after_settings_modal.png")
            });

            // Tab 2: Local Runtimes
            await modalTabs.Nth(2).ClickAsync();
            await page.WaitForSelectorAsync("text=Local Inference & NPU Runtimes");
            await page.WaitForSelectorAsync("text=Offload LocalFastTool turns to NPU");

            // Tab 3: Cluster & Strix Team + Collapsible RemoteNodeProfile Add / Probe / Remove
            await modalTabs.Nth(3).ClickAsync();
            await page.WaitForSelectorAsync("[data-testid='strix-settings-section']");
            await page.ClickAsync("[data-testid='legacy-cluster-toggle']");
            await page.WaitForSelectorAsync(".gs-runtime-cli-preview");
            var addedNodeRow = page.Locator(".gs-remote-node-row", new() { HasTextString = "E2E Remote Node" });
            while (await addedNodeRow.CountAsync() > 0)
            {
                int before = await addedNodeRow.CountAsync();
                await addedNodeRow.First.Locator("button:has-text('Remove')").DispatchEventAsync("click");
                await Assertions.Expect(addedNodeRow).ToHaveCountAsync(before - 1);
            }
            await page.FillAsync("input[placeholder*='Node name']", "E2E Remote Node");
            await page.FillAsync("input[placeholder*='Endpoint URL']", "http://127.0.0.1:18080/v1");
            await page.FillAsync("input[placeholder*='Model ID']", "qwen-e2e-test");
            await page.Locator("button:has-text('Add Node')").ClickAsync();
            await addedNodeRow.WaitForAsync();

            // Close modal via Esc and verify RemoteNodeProfile in System Cockpit
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator("div.gs-modal-card")).ToHaveCountAsync(0);

            var cockpitNodeCard = page.Locator("div.gs-cockpit-tab .gs-cockpit-card", new() { HasTextString = "E2E Remote Node" });
            await cockpitNodeCard.WaitForAsync();
            await cockpitNodeCard.Locator("button:has-text('Probe')").ClickAsync();
            await cockpitNodeCard.Locator("button:has-text('Use Active')").ClickAsync();

            // Jump back to Cluster tab via Cockpit deep-link & remove test node
            await page.Locator("div.gs-cockpit-tab button.gs-configure-link:has-text('Manage Nodes...')").ClickAsync();
            await page.WaitForSelectorAsync("div.gs-modal-card[role='dialog']");
            await Assertions.Expect(page.Locator("button.gs-modal-nav-item.active")).ToContainTextAsync("Cluster");
            await page.ClickAsync("[data-testid='legacy-cluster-toggle']");
            await addedNodeRow.Locator("button:has-text('Remove')").ClickAsync();
            await Assertions.Expect(addedNodeRow).ToHaveCountAsync(0);

            // Restore original provider selection
            await modalTabs.Nth(1).ClickAsync();
            await page.SelectOptionAsync("#gsProviderSelect", originalProvider);

            // Tab 4: Tools & MCP
            await modalTabs.Nth(4).ClickAsync();
            await page.WaitForSelectorAsync("text=Tools & Model Context Protocol (MCP)");
            await page.Locator(".gs-modal-content button:has-text('Rescan')").ClickAsync();

            // Tab 5: Security & Keys
            await modalTabs.Nth(5).ClickAsync();
            await page.WaitForSelectorAsync("text=Security & Encrypted API Keys");
            Assert.True(await page.Locator(".gs-key-status-pill").CountAsync() >= 4);

            // Esc key closes Settings modal
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(page.Locator("div.gs-modal-card")).ToHaveCountAsync(0);

            // 4. Command Palette (Ctrl+K) + Non-Blocking UI Responsiveness During Runtime Probe
            await page.ClickAsync("textarea.gs-textarea");
            await page.Keyboard.PressAsync("Control+k");
            await page.WaitForSelectorAsync("div.gs-palette-card[role='dialog']");
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(screenshotDir, "after_command_palette.png")
            });

            await page.FillAsync("#commandPaletteInput", "Probe All");
            var probePaletteItem = page.Locator("button.gs-palette-item", new() { HasTextString = "Probe All Inference Runtimes" });
            await probePaletteItem.WaitForAsync();
            await page.Keyboard.PressAsync("Enter");
            await Assertions.Expect(page.Locator("div.gs-palette-card")).ToHaveCountAsync(0);

            // Immediately verify non-blocking UI responsiveness while async probes run
            var responsivenessWatch = Stopwatch.StartNew();
            await page.ClickAsync("button.gs-aux-tab[data-tab='agents']");
            await page.WaitForSelectorAsync("[data-testid='agents-team-tab']");
            await page.ClickAsync("button.gs-aux-tab[data-tab='doc']");
            await page.WaitForSelectorAsync(".gs-doc-viewer");
            await page.ClickAsync("button.gs-aux-tab[data-tab='console']");
            await page.WaitForSelectorAsync(".gs-terminal-window");
            await page.ClickAsync("button.gs-aux-tab[data-tab='telemetry']");
            await page.WaitForSelectorAsync("div.gs-cockpit-tab");
            responsivenessWatch.Stop();
            Assert.True(responsivenessWatch.ElapsedMilliseconds < 4000,
                $"UI blocked during background runtime probe: tab switches took {responsivenessWatch.ElapsedMilliseconds} ms.");

            // 5. Responsive Layout Overflow Verification at Minimum Supported Size (1080x720)
            await page.SetViewportSizeAsync(1080, 720);
            await page.WaitForTimeoutAsync(200);
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(screenshotDir, "after_compact_1080x720.png")
            });
            if (await CheckHorizontalOverflowOrClippedHeaderAsync(page) is { } issue1080System)
            {
                layoutIssues.Add(issue1080System);
            }
            await page.ClickAsync("[data-testid='drawer-close-btn']");
            await Assertions.Expect(page.Locator("[data-testid='right-drawer']")).ToHaveCountAsync(0);
            if (await CheckHorizontalOverflowOrClippedHeaderAsync(page, cdp, 1080, 720) is { } issue1080Minimal)
            {
                layoutIssues.Add(issue1080Minimal);
            }

            Assert.True(layoutIssues.Count == 0, string.Join(Environment.NewLine, layoutIssues));
        }
        finally
        {
            Environment.SetEnvironmentVariable("NO_PROXY", prevNoProxy);
            Environment.SetEnvironmentVariable("no_proxy", prevLowerNoProxy);
            try
            {
                if (!proc!.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            try
            {
                if (Directory.Exists(userDataDir)) Directory.Delete(userDataDir, recursive: true);
            }
            catch { }
        }
    }
}
