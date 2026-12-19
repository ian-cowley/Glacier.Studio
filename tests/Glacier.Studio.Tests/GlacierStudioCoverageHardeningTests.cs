namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Agent.Llm;
using Glacier.Inference.Hardware;
using Glacier.Studio.Components;
using Glacier.Studio.Components.Chat;
using Glacier.Studio.Components.Drawer;
using Glacier.Studio.Components.Settings;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Components.Sidebar;
using Glacier.Studio.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public sealed class GlacierStudioCoverageHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _tempHome;

    public GlacierStudioCoverageHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_studio_cov_" + Guid.NewGuid().ToString("N"));
        _tempHome = Path.Combine(Path.GetTempPath(), "glacier_studio_home_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_tempHome);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
            if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
        }
        catch { }
    }

    private sealed class ConfigurableHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public ConfigurableHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? handler = null)
        {
            _handler = handler ?? DefaultHandler;
        }

        private static Task<HttpResponseMessage> DefaultHandler(HttpRequestMessage req, CancellationToken _)
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"enabled":true,"team_name":"strix","members":[{"id":"lead","role":"lead","backend":"local","transport":"local","base_url":"http://127.0.0.1:8085","model":"qwen4-35b-a3b","enabled":true,"healthy":true}]}""",
                        Encoding.UTF8,
                        "application/json")
                });
            }
            if (path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"qwen3-8b"}]}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/v1/sleep/status", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"enabled":true,"state":"Idle","completed_cycles":1,"total_dreams_consolidated":4,"pending_dreams":0}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/v1/sleep/trigger", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"triggered":true,"state":"Idle","accepted_dreams":2,"total_dreams":2}""", Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/v1/cluster/status", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"model":"arch-14b","stages":[{"stage_index":0,"role":"coordinator","endpoint":"127.0.0.1:8080","start_layer":0,"end_layer":16,"layer_count":16,"device_name":"RTX 4090"}]}""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _handler(request, cancellationToken);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private (TestContext Ctx, GlacierStudioState State, GlacierConsoleService Console, GlacierMcpManager Mcp, GlacierRuntimeLauncherService Launcher, GlacierAgentEngine Engine)
        CreateContext(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? httpHandler = null)
    {
        var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var handler = new ConfigurableHttpHandler(httpHandler);
        var httpClient = new HttpClient(handler, disposeHandler: false);
        var console = new GlacierConsoleService(_tempDir);
        var mcp = new GlacierMcpManager(_tempDir);
        var memory = new StudioMemoryService(_tempDir, _tempHome, enableNpuEmbeddings: false);
        var skills = new StudioSkillsService(_tempDir, _tempHome);
        var routines = new StudioRoutinesService(Path.Combine(_tempHome, ".glacier", "studio", "routines.json"));
        var diff = new StudioDiffService();
        var state = new GlacierStudioState(_tempDir, strixHttpClient: httpClient, memoryService: memory, skillsService: skills, routinesService: routines, diffService: diff);
        var docPreview = new GlacierDocTreePreviewService(_tempDir);
        var graph = new GlacierWorkspaceGraphService(_tempDir);
        var launcher = new GlacierRuntimeLauncherService(state, console, workspaceRoot: _tempDir, probeClient: httpClient, startBackgroundProber: false, autoDiscover: false, autoProbe: false);
        var engine = new GlacierAgentEngine(httpClient, state, console, docPreview, mcp, graph, launcher);

        ctx.Services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(handler));
        ctx.Services.AddSingleton<IGlacierFolderPicker>(new GlacierFolderPickerService());
        ctx.Services.AddSingleton(console);
        ctx.Services.AddSingleton(mcp);
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(docPreview);
        ctx.Services.AddSingleton(graph);
        ctx.Services.AddSingleton(launcher);
        ctx.Services.AddSingleton(engine);

        return (ctx, state, console, mcp, launcher, engine);
    }

    [Fact]
    public async Task TerminalTab_HistoryNavigation_Enter_QuickKeys_And_Clear_Work()
    {
        var (ctx, _, console, _, _, _) = CreateContext();
        using var bunit = ctx;
        var cut = bunit.RenderComponent<TerminalTab>();

        var input = cut.Find("input.gs-console-input");
        input.Change("git status");
        await cut.InvokeAsync(() => input.KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        input.Change("dir");
        await cut.InvokeAsync(() => input.KeyDown(new KeyboardEventArgs { Key = "Enter" }));

        // Navigate history up twice and down twice
        input = cut.Find("input.gs-console-input");
        await cut.InvokeAsync(() => input.KeyDown(new KeyboardEventArgs { Key = "ArrowUp" }));
        Assert.Equal("dir", cut.Find("input.gs-console-input").GetAttribute("value"));
        await cut.InvokeAsync(() => cut.Find("input.gs-console-input").KeyDown(new KeyboardEventArgs { Key = "ArrowUp" }));
        Assert.Equal("git status", cut.Find("input.gs-console-input").GetAttribute("value"));
        await cut.InvokeAsync(() => cut.Find("input.gs-console-input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        Assert.Equal("dir", cut.Find("input.gs-console-input").GetAttribute("value"));
        await cut.InvokeAsync(() => cut.Find("input.gs-console-input").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        Assert.Equal("", cut.Find("input.gs-console-input").GetAttribute("value"));

        // Quick chips via keyboard Enter and clear via Space
        var quickChips = cut.FindAll("span.gs-quick-cmd");
        await cut.InvokeAsync(() => quickChips[0].KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Contains("git status", cut.Markup);
        await cut.InvokeAsync(() => cut.FindAll("span.gs-quick-cmd").Last().KeyDown(new KeyboardEventArgs { Key = " " }));
        Assert.DoesNotContain("Seeded", cut.Markup);
        Assert.Contains(console.Logs, l => l.Message.Contains("Console cleared", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CommandPaletteModal_KeyboardNavigation_AllActionCategories_And_BackdropClose_Work()
    {
        var (ctx, state, _, _, _, _) = CreateContext();
        using var bunit = ctx;
        state.Sessions[0].Title = "Palette Target Thread";

        var openedSettings = new List<string>();
        var openedTabs = new List<string>();
        int toggleRight = 0, toggleSidebar = 0, toggleCompact = 0, newThreads = 0, closes = 0;

        var cut = bunit.RenderComponent<CommandPaletteModal>(ps => ps
            .Add(p => p.IsOpen, true)
            .Add(p => p.OnClose, EventCallback.Factory.Create(this, () => closes++))
            .Add(p => p.OnOpenSettings, EventCallback.Factory.Create<string>(this, s => openedSettings.Add(s)))
            .Add(p => p.OnOpenRightTab, EventCallback.Factory.Create<string>(this, t => openedTabs.Add(t)))
            .Add(p => p.OnToggleRightPanel, EventCallback.Factory.Create(this, () => toggleRight++))
            .Add(p => p.OnToggleSidebar, EventCallback.Factory.Create(this, () => toggleSidebar++))
            .Add(p => p.OnToggleCompactHud, EventCallback.Factory.Create(this, () => toggleCompact++))
            .Add(p => p.OnNewThread, EventCallback.Factory.Create(this, () => newThreads++)));

        var card = cut.Find("div.gs-palette-card");
        await cut.InvokeAsync(() => card.KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        await cut.InvokeAsync(() => card.KeyDown(new KeyboardEventArgs { Key = "ArrowUp" }));

        // Filter to empty -> "No matching commands"
        cut.Find("#commandPaletteInput").Input("__no_match_palette__");
        Assert.Contains("No matching commands", cut.Markup);

        // Execute zoom-in, zoom-out, zoom-reset, memory, routines, switch thread
        cut.Find("#commandPaletteInput").Input("Zoom In");
        await cut.InvokeAsync(() => cut.Find("div.gs-palette-card").KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Equal(110, state.UiZoomPercent);

        cut.Find("#commandPaletteInput").Input("Zoom Out");
        cut.Find("button.gs-palette-item").Click();
        Assert.Equal(100, state.UiZoomPercent);

        cut.Find("#commandPaletteInput").Input("Open Memory");
        cut.Find("button.gs-palette-item").Click();
        Assert.True(state.IsMemoryModalOpen);

        cut.Find("#commandPaletteInput").Input("Open Routines");
        cut.Find("button.gs-palette-item").Click();
        Assert.True(state.IsRoutinesModalOpen);

        cut.Find("#commandPaletteInput").Input("Switch Thread:");
        cut.Find("button.gs-palette-item").Click();

        cut.Find("#commandPaletteInput").Input("New Conversation");
        cut.Find("button.gs-palette-item").Click();
        Assert.Equal(1, newThreads);

        cut.Find("#commandPaletteInput").Input("Compact HUD");
        cut.Find("button.gs-palette-item").Click();
        Assert.Equal(1, toggleCompact);

        cut.Find("#commandPaletteInput").Input("Toggle Left");
        cut.Find("button.gs-palette-item").Click();
        Assert.Equal(1, toggleSidebar);

        cut.Find("#commandPaletteInput").Input("Toggle Right");
        cut.Find("button.gs-palette-item").Click();
        Assert.Equal(1, toggleRight);

        cut.Find("#commandPaletteInput").Input("Document Preview");
        cut.Find("button.gs-palette-item").Click();
        Assert.Contains("doc", openedTabs);

        cut.Find("#commandPaletteInput").Input("Settings: General");
        cut.Find("button.gs-palette-item").Click();
        Assert.Contains("general", openedSettings);

        await cut.InvokeAsync(() => cut.Find("div.gs-palette-card").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        cut.Find("div.gs-palette-backdrop").Click();
        Assert.True(closes >= 2);
    }

    [Fact]
    public async Task SettingsSecurityTab_And_SettingsProvidersTab_ValidationAndVaultCrud_Work()
    {
        var (ctx, state, _, _, _, _) = CreateContext((req, _) =>
        {
            string url = req.RequestUri?.ToString() ?? "";
            if (url.Contains("fail500"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            if (url.Contains("throw"))
                throw new HttpRequestException("Simulated network error");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        });
        using var bunit = ctx;

        // Security tab: Save Vault & Clear
        state.SetProvider(ModelServerProvider.RemoteGemini);
        var sec = bunit.RenderComponent<SettingsSecurityTab>();
        var firstInput = sec.Find("input[type='password']");
        firstInput.Input("test-vault-secret-123");
        sec.FindAll("button.gs-btn-export")[0].Click();
        Assert.True(state.HasSavedApiKey(ModelServerProvider.RemoteGemini));
        Assert.Equal("test-vault-secret-123", state.ApiKey);

        sec.Find("button.gs-btn-danger-outline").Click();
        Assert.False(state.HasSavedApiKey(ModelServerProvider.RemoteGemini));
        Assert.Equal("", state.ApiKey);

        // Providers tab: Empty URL, HTTP 500 warning, HttpRequestException
        var prov = bunit.RenderComponent<SettingsProvidersTab>();
        prov.Find("#gsEndpointInput").Change("");
        await prov.InvokeAsync(() => prov.Find("button.gs-btn-test-conn").Click());
        Assert.Contains("empty", prov.Find(".gs-test-result.failed").TextContent);

        prov.Find("#gsEndpointInput").Change("http://127.0.0.1:5055/fail500/v1");
        await prov.InvokeAsync(() => prov.Find("button.gs-btn-test-conn").Click());
        Assert.Contains("InternalServerError", prov.Find(".gs-test-result").TextContent);

        state.SetProvider(ModelServerProvider.RemoteOpenAI);
        state.ApiKey = "sk-test";
        prov.Find("#gsEndpointInput").Change("http://127.0.0.1:5055/throw/v1");
        await prov.InvokeAsync(() => prov.Find("button.gs-btn-test-conn").Click());
        Assert.Contains("Simulated network error", prov.Find(".gs-test-result.failed").TextContent);
    }

    [Fact]
    public async Task RoutinesModal_And_MemoryModal_FullCrudAndKeyboardFlows_Work()
    {
        var (ctx, state, _, _, _, _) = CreateContext();
        using var bunit = ctx;

        // Seed trace and second session
        await state.MemoryService.RememberAsync("Zero-copy span parsing avoids allocations.", ["Span"], ["Performance"]);
        var s2 = state.CreateNewSession("Memory Search Match");
        s2.Messages.Add(new ChatMessage { Role = "user", Content = "Searchable keyword glacier_alpha" });

        // Routines modal: validation errors, presets, add, run, pause/resume, delete, Esc
        state.OpenRoutinesModal();
        var rCut = bunit.RenderComponent<RoutinesModal>();
        rCut.Find("[data-testid='routine-schedule-input']").Input("invalid cron");
        rCut.Find("[data-testid='routine-prompt-input']").Input("/status");
        rCut.Find("[data-testid='routine-add-btn']").Click();
        Assert.NotEmpty(rCut.FindAll("div[role='alert']"));

        rCut.Find("[data-testid='routine-preset-weekdays']").Click();
        rCut.Find("[data-testid='routine-preset-mwf']").Click();
        rCut.Find("[data-testid='routine-preset-daily']").Click();
        rCut.Find("[data-testid='routine-preset-every30m']").Click();
        rCut.Find("[data-testid='routine-prompt-input']").Input("/status");
        rCut.Find("[data-testid='routine-add-btn']").Click();
        Assert.Single(rCut.FindAll("[data-testid='routine-row']"));

        await rCut.Find("[data-testid='routine-run-btn']").ClickAsync(new MouseEventArgs());
        rCut.Find("[data-testid='routine-toggle-btn']").Click();
        Assert.Contains("Resume", rCut.Find("[data-testid='routine-toggle-btn']").TextContent);
        rCut.Find("[data-testid='routine-toggle-btn']").Click();
        rCut.Find("[data-testid='routine-delete-btn']").Click();
        rCut.WaitForAssertion(() => Assert.Empty(rCut.FindAll("[data-testid='routine-row']")));

        await rCut.InvokeAsync(() => rCut.Find("[data-testid='routines-modal']").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.False(state.IsRoutinesModalOpen);

        // Memory modal: workspace save, consolidate traces, clear traces, session search switch, skill CRUD, Esc
        string insertedText = "";
        state.OpenMemoryModal("curated");
        var mCut = bunit.RenderComponent<MemoryModal>(ps => ps
            .Add(p => p.OnInsertComposerText, EventCallback.Factory.Create<string>(this, t => insertedText = t)));

        mCut.Find("[data-testid='workspace-memory-textarea']").Input("Workspace rule: zero warnings.");
        mCut.Find("[data-testid='save-workspace-memory-btn']").Click();
        Assert.True(state.MemoryService.TryReadWorkspaceMemory(out string savedWs, out _));
        Assert.Contains("zero warnings", savedWs);

        mCut.Find("[data-testid='memory-tab-traces']").Click();
        mCut.Find("[data-testid='traces-filter-input']").Input("Zero-copy");
        Assert.Single(mCut.FindAll("[data-testid='memory-trace-row']"));
        mCut.Find("[data-testid='consolidate-traces-btn']").Click();
        Assert.Equal("curated", state.ActiveMemoryModalTab);

        mCut.Find("[data-testid='memory-tab-traces']").Click();
        mCut.Find("[data-testid='clear-traces-btn']").Click();
        Assert.Equal(0, state.MemoryService.TraceCount);

        mCut.Find("[data-testid='memory-tab-sessions']").Click();
        mCut.Find("[data-testid='past-sessions-search-input']").Input("glacier_alpha");
        mCut.Find("[data-testid='past-session-hit']").Click();
        Assert.False(state.IsMemoryModalOpen);

        state.OpenMemoryModal("skills");
        mCut.Render();
        mCut.Find("[data-testid='new-skill-btn']").Click();
        mCut.Find("[data-testid='skill-editor-textarea']").Input("""
            ---
            name: test-skill
            description: Skill created in test
            triggers: [test]
            ---
            Do thing.
            """);
        mCut.Find("[data-testid='save-skill-btn']").Click();
        Assert.Single(mCut.FindAll("[data-testid='memory-skill-card']"));

        mCut.Find("[data-testid='skill-toggle-btn']").Click();
        mCut.Find("[data-testid='skill-toggle-btn']").Click();
        mCut.Find("[data-testid='skill-edit-btn']").Click();
        mCut.Find("[data-testid='save-skill-btn']").Click();
        mCut.FindAll("button.gs-btn-export").First(b => b.TextContent.Trim() == "Use").Click();
        Assert.Contains("/skill:test-skill", insertedText);
        state.OpenMemoryModal("skills");
        mCut.Render();
        mCut.Find("[data-testid='skill-delete-btn']").Click();
        Assert.Empty(mCut.FindAll("[data-testid='memory-skill-card']"));

        await mCut.InvokeAsync(() => mCut.Find("[data-testid='memory-modal']").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.False(state.IsMemoryModalOpen);
    }

    [Fact]
    public async Task StudioSidebar_BatchSelection_Rename_CollapseGroups_And_KeyboardSelect_Work()
    {
        var (ctx, state, _, _, _, _) = CreateContext();
        using var bunit = ctx;
        state.CreateNewSession("Second Thread");
        state.CreateNewSession("Third Thread");

        var cut = bunit.RenderComponent<StudioSidebar>();

        // Double-click title -> rename with Enter
        var titleEl = cut.Find("div.gs-session-title");
        await cut.InvokeAsync(() => titleEl.DoubleClick());
        var renameInput = cut.Find("input.gs-project-path-input");
        renameInput.Input("Renamed Thread");
        await cut.InvokeAsync(() => renameInput.KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Contains("Renamed Thread", cut.Markup);

        // Toggle day and project groups
        cut.Find("[data-testid='history-day-toggle']").Click();
        cut.Find("[data-testid='history-day-toggle']").Click();
        cut.Find("[data-testid='history-project-toggle']").Click();
        cut.Find("[data-testid='history-project-toggle']").Click();

        // Batch selection mode -> select all -> cancel -> confirm delete
        cut.Find("[data-testid='history-select-mode-btn']").Click();
        cut.Find("[data-testid='history-select-all-btn']").Click();
        cut.Find("[data-testid='history-batch-delete-btn']").Click();
        cut.Find("[data-testid='history-batch-cancel-btn']").Click();
        cut.Find("[data-testid='history-batch-delete-btn']").Click();
        cut.Find("[data-testid='history-batch-confirm-btn']").Click();
        Assert.Single(state.Sessions);
    }

    [Fact]
    public async Task ChatPanel_WorkspaceSwitcher_And_ChatComposer_KeyboardAndPopoverFlows_Work()
    {
        string subProj = Path.Combine(_tempDir, "SubProject");
        Directory.CreateDirectory(subProj);
        File.WriteAllText(Path.Combine(subProj, "Sample.cs"), "class Sample {}");

        var (ctx, state, _, _, _, _) = CreateContext();
        using var bunit = ctx;
        state.SwitchProject(subProj);
        state.SwitchProject(_tempDir);
        state.UpsertRemoteNode(new RemoteNodeProfile
        {
            Id = "node-1",
            Name = "Node One",
            EndpointUrl = "http://127.0.0.1:9090/v1",
            DefaultModel = "qwen3-14b",
            IsEnabled = true
        });
        await state.RefreshStrixTeamAsync();

        var sentPrompts = new List<string>();
        var cut = bunit.RenderComponent<ChatPanel>(ps => ps
            .Add(p => p.IsSidebarCollapsed, true)
            .Add(p => p.OnSendPrompt, EventCallback.Factory.Create<string>(this, s => sentPrompts.Add(s))));

        // Workspace switcher popover
        cut.Find("[data-testid='workspace-folder-btn']").Click();
        Assert.NotEmpty(cut.FindAll("div.gs-project-item"));
        cut.Find("button.gs-workspace-open-btn").Click();
        cut.Find("input.gs-project-path-input").Input(Path.Combine(_tempDir, "missing_dir"));
        cut.Find("button.gs-project-confirm-btn").Click();
        Assert.NotEmpty(cut.FindAll("div.gs-project-error"));

        cut.Find("input.gs-project-path-input").Input(subProj);
        await cut.InvokeAsync(() => cut.Find("input.gs-project-path-input").KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Equal(Path.GetFullPath(subProj), state.ActiveWorkspaceRoot);

        // Composer pills: Think/Fast, Team/Direct, Target popover remote node + strix toggle
        cut.Find("[data-testid='composer-think-pill']").Click();
        Assert.False(state.EnableThinkingMode);
        cut.Find("[data-testid='composer-mode-pill']").Click();
        Assert.True(state.PreferTeamDispatchMode);

        cut.Find("[data-testid='composer-target-chip']").Click();
        cut.Find("[data-testid='target-node-node-1']").Click();
        Assert.Equal(ModelServerProvider.ClusterBeastCoder, state.Provider);

        cut.Find("[data-testid='composer-target-chip']").Click();
        cut.Find("[data-testid='target-strix-toggle']").Click();
        Assert.False(state.StrixTeamEnabled);

        // Slash menu ArrowDown/ArrowUp/Enter + Mention menu ArrowDown/Escape
        var ta = cut.Find("textarea.gs-textarea");
        ta.Input("/");
        await cut.InvokeAsync(() => ta.KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        await cut.InvokeAsync(() => ta.KeyDown(new KeyboardEventArgs { Key = "ArrowUp" }));
        await cut.InvokeAsync(() => ta.KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Empty(cut.FindAll("#slashMenuPopup"));

        cut.Find("textarea.gs-textarea").Input("Check @Sam");
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").KeyDown(new KeyboardEventArgs { Key = "Escape" }));
        Assert.Empty(cut.FindAll("#mentionMenuPopup"));

        cut.Find("textarea.gs-textarea").Input("Run analysis");
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").KeyDown(new KeyboardEventArgs { Key = "Enter" }));
        Assert.Contains("Run analysis", sentPrompts);
    }

    [Fact]
    public async Task SystemCockpitTab_OnlineControls_And_RuntimeLauncherService_Work()
    {
        var (ctx, state, _, _, launcher, _) = CreateContext();
        using var bunit = ctx;

        launcher.SetInferenceStateForTesting(RuntimeHealthState.Online, "Glacier-Grandmaster-7B");
        launcher.SetNpuSidecarStateForTesting(RuntimeHealthState.Online, "http://127.0.0.1:52625", "qwen3.5-9b");
        state.UpsertRemoteNode(new RemoteNodeProfile { Id = "r1", Name = "Remote 1", EndpointUrl = "http://127.0.0.1:8080/v1", DefaultModel = "m1" });
        state.SetProvider(ModelServerProvider.RemoteOpenAI);

        var cut = bunit.RenderComponent<SystemCockpitTab>();
        var useButtons = cut.FindAll("button.gs-runtime-btn.use");
        Assert.True(useButtons.Count >= 2);
        useButtons[0].Click();
        Assert.Equal(ModelServerProvider.LocalGlacierInference, state.Provider);

        await cut.InvokeAsync(() => cut.FindAll("button.gs-btn-export").First(b => b.TextContent.Trim() == "Probe").Click());
        Assert.Contains("Online", cut.Markup);

        // Launcher service methods
        double budget = GlacierRuntimeLauncherService.DetectStandaloneVramBudgetGb(
        [
            new DeviceInfo
            {
                Id = "gpu0",
                Index = 0,
                Name = "Synthetic GPU",
                Vendor = GpuVendor.Nvidia,
                DedicatedVramBytes = 24UL * 1024 * 1024 * 1024,
                SharedVramBytes = 0,
                IsDisplayDevice = true,
                SupportedEngines = Array.Empty<InferenceEngineType>(),
                RecommendedEngine = InferenceEngineType.NpuSidecar,
                SafetyNotes = ""
            }
        ]);
        Assert.Equal(18.0, budget);

        launcher.AddDiscoveredModel("Glacier-Grandmaster-7B (4.1 GB)", Path.Combine(_tempDir, "Glacier-Grandmaster-7B.gguf"), 4.1);
        Assert.NotEmpty(launcher.GetBestFittingLocalModel());
        launcher.ActivateInferenceInStudio();
        launcher.ActivateDistributedInStudio();
        launcher.ActivateBeastInStudio();
        launcher.ActivateNpuSidecarInStudio();
        await launcher.ProbeAllRuntimesAsync();

        // Circuit breaker transitions
        launcher.CircuitBreakerCooldown = TimeSpan.FromMinutes(5);
        launcher.RecordRemoteFailure("timeout");
        launcher.RecordRemoteFailure("timeout");
        launcher.RecordRemoteFailure("timeout");
        Assert.Equal(CircuitBreakerState.Open, launcher.RemoteNodeState);
        launcher.CircuitBreakerCooldown = TimeSpan.Zero;
        Assert.Equal(CircuitBreakerState.HalfOpen, launcher.RemoteNodeState);
        launcher.RecordRemoteSuccess(12);
        Assert.Equal(CircuitBreakerState.Closed, launcher.RemoteNodeState);
        Assert.NotEmpty(launcher.TelemetryHistory);
    }

    [Fact]
    public async Task Models_SecretProtector_McpManager_ConsoleService_And_AgentSlashCommands_Work()
    {
        // 1. ANSI parser & Markdown renderer & WorkingMemory & FolderPicker
        string ansiHtml = GlacierAnsiParser.ToHtml("\x1b[1;3;4;30;31;32;33;34;35;36;37;90;91;92;93;94;95;96;97;40;41;42;43;44;45;46;47mHi\x1b[22;23;24;39;49m\x1b[0m");
        Assert.Contains("Hi", ansiHtml);
        string mdHtml = GlacierMarkdownRenderer.Render("# H1\n## H2\n\n> quote\n\n- item1\n- item2\n\n1. first\n2. second\n\n| A | B |\n|---|---|\n| 1 | 2 |\n\n```csharp\nvar x = 1;\n```\n\nSee [link](https://example.com) and `code` and **bold**.");
        Assert.Contains("<table", mdHtml);
        Assert.Contains("<blockquote", mdHtml);

        var wm = new StudioWorkingMemory();
        wm.RecordDirectoryListing("src", ["A.cs", "B.cs"]);
        wm.RecordFileInspection("src/A.cs", 42, ["ClassA"]);
        for (int i = 0; i < 30; i++) { wm.RecordFact($"Fact {i}"); wm.AddTrace($"Trace {i}"); }
        Assert.Equal(20, wm.EstablishedFacts.Count);
        Assert.Equal(25, wm.EpisodicTrace.Count);
        Assert.Contains("ClassA", wm.FormatPromptSummary());

        var picker = new GlacierFolderPickerService();
        Assert.False(picker.HasNativePicker);
        picker.SetNativePicker(_ => _tempDir);
        Assert.True(picker.HasNativePicker);
        Assert.Equal(_tempDir, await picker.PickFolderAsync());

        // 2. StudioSecretProtector AES-GCM & TryDecrypt edge cases
        string keyFile = Path.Combine(_tempHome, "test.key");
        string aesEnc = StudioSecretProtector.EncryptAesGcm("secret-token-xyz", keyFile);
        Assert.Equal("secret-token-xyz", StudioSecretProtector.DecryptAesGcm(aesEnc, keyFile));
        Assert.Equal("secret-token-xyz", StudioSecretProtector.Decrypt(aesEnc, keyFile));
        Assert.Equal("", StudioSecretProtector.EncryptAesGcm("", keyFile));
        Assert.Equal("", StudioSecretProtector.DecryptAesGcm("not-base64!!!", keyFile));
        Assert.False(StudioSecretProtector.TryDecrypt("not-base64!!!", out _));
        Assert.True(StudioSecretProtector.TryDecrypt("", out string emptyOut) && emptyOut == "");

        // 3. GlacierMcpManager invalid config & execution error guards
        string mcpPath = Path.Combine(_tempDir, "mcp_bad.json");
        File.WriteAllText(mcpPath, """
            {
              "mcpServers": {
                "badType": 123,
                "badCmd": { "command": 42 },
                "badArgs": { "command": "x", "args": "not-array" },
                "badArgItem": { "command": "x", "args": [1] },
                "badEnv": { "command": "x", "env": "not-obj" },
                "badDisabled": { "command": "x", "disabled": "yes" },
                "badDisTools": { "command": "x", "disabledTools": "nope" },
                "emptyCmd": { "command": "" },
                "disabledSrv": { "command": "dotnet", "disabled": true, "disabledTools": ["ping"] },
                "okSrv": { "command": "dotnet", "args": ["foo.dll"], "env": {"K":"V"}, "disabledTools": ["ping"] }
              }
            }
            """);
        using var mcp = new GlacierMcpManager(_tempDir);
        mcp.DiscoverConfiguredServersFromPath(mcpPath);
        Assert.True(mcp.Servers.Count >= 10);
        Assert.Contains("not defined", await mcp.ExecuteMcpToolAsync("missing", "ping", "{}"));
        Assert.Contains("disabled in configuration", await mcp.ExecuteMcpToolAsync("disabledSrv", "ping", "{}"));
        Assert.Contains("disabled on server", await mcp.ExecuteMcpToolAsync("okSrv", "ping", "{}"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => mcp.GetOrStartClientAsync("missing"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => mcp.GetOrStartClientAsync("disabledSrv"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => mcp.GetOrStartClientAsync("emptyCmd"));
        await mcp.DisposeAsync();
        Assert.Contains("disposed", await mcp.ExecuteMcpToolAsync("okSrv", "ping", "{}"));

        // 4. GlacierConsoleService shell rejection & CWD guards
        using var console = new GlacierConsoleService(_tempDir);
        Assert.True(GlacierConsoleService.ContainsDisallowedAgentShellConstruct("", out _));
        Assert.True(GlacierConsoleService.ContainsDisallowedAgentShellConstruct("echo $(whoami)", out _));
        Assert.True(GlacierConsoleService.ContainsDisallowedAgentShellConstruct("iex 'dir'", out _));
        Assert.True(GlacierConsoleService.ContainsDisallowedAgentShellConstruct("powershell -enc AAAA", out _));
        Assert.True(GlacierConsoleService.ContainsDisallowedAgentShellConstruct("cmd.exe /c dir", out _));
        Assert.False(console.SetWorkingDirectory(""));
        Assert.False(console.SetWorkingDirectory(Path.Combine(_tempDir, "nonexistent_dir")));
        Assert.Equal(2, GlacierConsoleService.BuildShellInvocation("/bin/bash", "ls").Args.Length);

        // 5. GlacierAgentEngine slash commands
        var (ctx, state, _, _, _, engine) = CreateContext();
        using var bunit = ctx;
        File.WriteAllText(Path.Combine(_tempDir, "Notes.md"), "# Notes\nHello");
        await engine.ProcessUserMessageAsync("/help");
        await engine.ProcessUserMessageAsync("/status");
        await engine.ProcessUserMessageAsync("/graph Workspace");
        await engine.ProcessUserMessageAsync("/inspect Notes.md");
        await engine.ProcessUserMessageAsync("/inspect ../outside.txt");
        await engine.ProcessUserMessageAsync("/mcp");
        await engine.ProcessUserMessageAsync("/settings");
        await engine.ProcessUserMessageAsync("/memory traces");
        await engine.ProcessUserMessageAsync("/routines");
        await engine.ProcessUserMessageAsync("/runtimes");
        await engine.ProcessUserMessageAsync("/skill:missing_skill");
        await engine.ProcessUserMessageAsync("/mcp:GlacierVectorEngine:missing_tool {}");
        state.RequireDestructiveApproval = false;
        await engine.ProcessUserMessageAsync("/learn coverage-tip");
        Assert.NotNull(state.SkillsService.FindSkill("coverage-tip"));
    }

    [Fact]
    public async Task StudioState_Exports_LiveStreamEvents_And_GraphSearchWorkspace_Work()
    {
        var (ctx, state, _, _, _, _) = CreateContext();
        using var bunit = ctx;

        File.WriteAllText(Path.Combine(_tempDir, "EngineCore.cs"), "public class EngineCore { public int ComputeSum(int a, int b) => a + b; }");
        var graph = ctx.Services.GetRequiredService<GlacierWorkspaceGraphService>();
        graph.SetWorkspaceRoot(_tempDir);
        string found = graph.SearchWorkspace("ComputeSum");
        Assert.Contains("EngineCore.cs", found);
        string notFound = graph.SearchWorkspace("NoSuchIdentifierXYZ_999");
        Assert.NotEmpty(notFound);
        Assert.Contains("Error", graph.SearchWorkspace(""));

        var session = state.ActiveSession;
        session.Title = "Export Test Session";
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Explain ComputeSum" });
        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            ThinkingContent = "Analyzing EngineCore.cs...",
            Content = "ComputeSum adds two integers.",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    ToolName = "read_file",
                    ArgumentsJson = """{"path":"EngineCore.cs"}""",
                    ResultOutput = "ok",
                    Duration = TimeSpan.FromMilliseconds(12)
                }
            ]
        });
        session.Messages.Add(new ChatMessage { Role = "system", Content = "Notice" });
        session.Messages.Add(new ChatMessage { Role = "tool", ToolName = "read_file", Content = "raw" });

        string md = state.ExportActiveSessionAsMarkdown();
        Assert.Contains("Thought Process", md);
        Assert.Contains("read_file", md);

        string mdPath = state.ExportActiveSessionToDisk("md");
        string jsonPath = state.ExportActiveSessionToDisk("json");
        Assert.True(File.Exists(mdPath));
        Assert.True(File.Exists(jsonPath));

        state.BeginLiveTeamRun([new LiveTeamTaskStatus { Id = "t1", Member = "lead", Status = "queued" }]);
        state.ApplyLiveTeamStreamEvent(new StrixTeamStreamEvent(
            StrixTeamStreamEventKind.DispatchStart,
            "dispatch_start",
            Tasks: [new StrixTeamStreamStartTask { Id = "t1", Member = "lead" }, new StrixTeamStreamStartTask { Id = "t2", Member = "w1" }]));
        state.ApplyLiveTeamStreamEvent(new StrixTeamStreamEvent(
            StrixTeamStreamEventKind.WorkerDone,
            "worker_done",
            TaskId: "t1",
            Member: "lead",
            Ok: true,
            LatencyMs: 42,
            Content: "done"));
        state.ApplyLiveTeamStreamEvent(new StrixTeamStreamEvent(
            StrixTeamStreamEventKind.SynthesisStart,
            "synthesis_start",
            Member: "lead"));
        Assert.True(state.IsSynthesisRunning);
        state.ApplyLiveTeamStreamEvent(new StrixTeamStreamEvent(
            StrixTeamStreamEventKind.Complete,
            "complete"));
        Assert.False(state.IsSynthesisRunning);

        await state.ReloadStrixTeamAsync();
        Assert.Null(await state.RunManualTeamDispatchAsync(Array.Empty<StrixTeamTaskInput>()));
    }

    [Fact]
    public async Task AgentEngine_Teamwork_CompactHistory_And_ExtractToolCalls_Work()
    {
        var (ctx, state, _, _, _, engine) = CreateContext((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                string payload = """
                    {
                      "choices": [
                        {
                          "message": {
                            "role": "assistant",
                            "content": "Summary complete.\n<write_file path=\"src/Art1.cs\">public class Art1 {}</write_file>\n// File: src/Art2.cs\n```csharp\npublic class Art2 {}\n```"
                          }
                        }
                      ],
                      "usage": { "prompt_tokens": 10, "completion_tokens": 20 }
                    }
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        });
        using var bunit = ctx;

        // Exercise ExtractToolCallsFromContent variants
        string mixed = """
            <tool_call>{"tool":"read_file","path":"A.cs","line":10,"flag":true}</tool_call>
            <function=list_directory><parameter=path>src</parameter></function>
            ```tool_call
            {"function":{"name":"search_workspace"},"parameters":{"query":"Foo"}}
            ```
            Action: read_file
            Action Input: {"path":"B.cs"}
            read_file("C.cs")
            """;
        var (calls, _) = GlacierAgentEngine.ExtractToolCallsFromContent(mixed);
        Assert.True(calls.Count >= 4);

        // /compact with >2 messages
        state.ActiveSession.Messages.Add(new ChatMessage { Role = "user", Content = "M1" });
        state.ActiveSession.Messages.Add(new ChatMessage { Role = "assistant", Content = "<think>t</think>R1" });
        state.ActiveSession.Messages.Add(new ChatMessage { Role = "user", Content = "M2" });
        await engine.ProcessUserMessageAsync("/compact");
        Assert.Contains("Compacted", state.ActiveSession.Messages[0].Content);

        // /teamwork heterogeneous workflow + artifact persistence (explicitly opt out of interactive approval for headless test)
        state.RequireDestructiveApproval = false;
        await engine.ProcessUserMessageAsync("/teamwork Build Art1 and Art2");
        Assert.True(File.Exists(Path.Combine(_tempDir, "src", "Art1.cs")));
    }

    [Fact]
    public async Task AgentEngine_ScheduleSlash_SseStreaming_And_Replay_Work()
    {
        int chatCalls = 0;
        var (ctx, state, _, _, launcher, engine) = CreateContext((req, _) =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                chatCalls++;
                string sse =
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Thinking...\"}}]}\n\n" +
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Streamed reply #\"}}]}\n\n" +
                    $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{chatCalls}\"}}}}],\"usage\":{{\"prompt_tokens\":12,\"completion_tokens\":8}}}}\n\n" +
                    "data: [DONE]\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        });
        using var bunit = ctx;

        // /schedule subcommands
        await engine.ProcessUserMessageAsync("/schedule");
        await engine.ProcessUserMessageAsync("/schedule list");
        await engine.ProcessUserMessageAsync("/schedule every 10m /status");
        string rid = state.RoutinesService.List(_tempDir)[0].Id;
        await engine.ProcessUserMessageAsync("/schedule list");
        await engine.ProcessUserMessageAsync($"/schedule pause {rid}");
        await engine.ProcessUserMessageAsync($"/schedule resume {rid}");
        await engine.ProcessUserMessageAsync($"/schedule run {rid}");
        await engine.ProcessUserMessageAsync($"/schedule delete {rid}");

        // SSE streaming turn + Regenerate + EditAndReplay
        state.IsAgentMode = false;
        await engine.ProcessUserMessageAsync("Hello stream");
        Assert.Contains("Streamed reply #1", state.ActiveSession.Messages.Last().Content);
        await engine.RegenerateLastResponseAsync();
        Assert.Contains("Streamed reply #2", state.ActiveSession.Messages.Last().Content);
        string userMsgId = state.ActiveSession.Messages.First(m => m.Role == "user").Id;
        await engine.EditUserMessageAndReplayAsync(userMsgId, "Edited prompt");
        Assert.Contains("Streamed reply #3", state.ActiveSession.Messages.Last().Content);

        // Launcher online probe fast-path & offline missing-model / missing-script guards
        Assert.False(await launcher.StartInferenceServerAsync());
        Assert.False(await launcher.StartBeastRemoteServerAsync());
        Assert.True(await launcher.StartDistributedServerAsync());

        using var offlineClient = new HttpClient(new ConfigurableHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        using var offlineLauncher = new GlacierRuntimeLauncherService(
            state,
            ctx.Services.GetRequiredService<GlacierConsoleService>(),
            workspaceRoot: _tempDir,
            probeClient: offlineClient,
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);
        Assert.False(await offlineLauncher.StartInferenceServerAsync());
        Assert.False(await offlineLauncher.StartDistributedServerAsync());
    }
}
