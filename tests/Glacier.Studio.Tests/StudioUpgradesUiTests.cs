namespace Glacier.Studio.Tests;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioUpgradesUiTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _tempHome;

    public StudioUpgradesUiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_ui_upg_" + Guid.NewGuid().ToString("N"));
        _tempHome = Path.Combine(Path.GetTempPath(), "glacier_ui_home_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        Directory.CreateDirectory(_tempHome);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
            if (Directory.Exists(_tempHome)) Directory.Delete(_tempHome, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"enabled":true,"team_name":"strix","members":[]}""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler = new StubHttpHandler();
        public HttpClient CreateClient(string name) => new HttpClient(_handler, disposeHandler: false);
    }

    private (TestContext Ctx, GlacierStudioState State, GlacierDocTreePreviewService DocPreview, GlacierAgentEngine Engine) CreateContext()
    {
        var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var factory = new StubHttpClientFactory();
        var httpClient = factory.CreateClient("stub");
        var console = new GlacierConsoleService(_tempRoot);
        var mcp = new GlacierMcpManager(_tempRoot);
        var memory = new StudioMemoryService(_tempRoot, _tempHome, enableNpuEmbeddings: false);
        var skills = new StudioSkillsService(_tempRoot, _tempHome);
        var routines = new StudioRoutinesService(Path.Combine(_tempHome, ".glacier", "studio", "routines.json"));
        var diff = new StudioDiffService();
        var state = new GlacierStudioState(
            _tempRoot,
            strixHttpClient: httpClient,
            memoryService: memory,
            skillsService: skills,
            routinesService: routines,
            diffService: diff);
        var docPreview = new GlacierDocTreePreviewService(_tempRoot);
        var graph = new GlacierWorkspaceGraphService(_tempRoot);
        var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: _tempRoot,
            probeClient: httpClient,
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);
        var engine = new GlacierAgentEngine(httpClient, state, console, docPreview, mcp, graph, launcher);

        ctx.Services.AddSingleton<IHttpClientFactory>(factory);
        ctx.Services.AddSingleton<IGlacierFolderPicker>(new GlacierFolderPickerService());
        ctx.Services.AddSingleton(console);
        ctx.Services.AddSingleton(mcp);
        ctx.Services.AddSingleton(state);
        ctx.Services.AddSingleton(docPreview);
        ctx.Services.AddSingleton(graph);
        ctx.Services.AddSingleton(launcher);
        ctx.Services.AddSingleton(engine);

        return (ctx, state, docPreview, engine);
    }

    private static async Task<IRenderedComponent<GlacierStudioMain>> RenderSettledStudioAsync(TestContext bunit)
    {
        var cut = bunit.RenderComponent<GlacierStudioMain>();
        await cut.Instance.WaitForStartupTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(() => { });
        return cut;
    }

    [Fact]
    public async Task Composer_QuickControls_TargetPopover_ApprovalPill_ContextPill_Mentions_And_SkillSlashWork()
    {
        File.WriteAllText(Path.Combine(_tempRoot, "README.md"), "# Studio");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        File.WriteAllText(Path.Combine(_tempRoot, "src", "Widget.cs"), "class Widget {}");

        string skillDir = Path.Combine(_tempRoot, ".glacier", "skills", "audit-ui");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: audit-ui
            description: Audit Blazor components
            triggers: [ui, blazor]
            read-only: true
            ---
            Check component testids.
            """);

        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;
        var cut = await RenderSettledStudioAsync(bunit);

        // Minimal-focus negative contracts preserved
        Assert.Empty(cut.FindAll("select.gs-composer-model-select"));
        Assert.Empty(cut.FindAll("button.gs-header-model-pill"));

        // Target switcher chip opens upward popover and switches provider
        await cut.InvokeAsync(() => cut.Find("[data-testid='composer-target-chip']").Click());
        Assert.NotEmpty(cut.FindAll("[data-testid='composer-target-popover']"));
        await cut.InvokeAsync(() => cut.Find("[data-testid='target-provider-LocalOllama']").Click());
        Assert.Equal(ModelServerProvider.LocalOllama, state.Provider);
        Assert.Empty(cut.FindAll("[data-testid='composer-target-popover']"));

        // Ask / Auto approval pill toggles RequireDestructiveApproval and hides when IsAgentMode=false
        var approvalPill = cut.Find("[data-testid='composer-approval-pill']");
        Assert.Equal("Ask", approvalPill.TextContent.Trim());
        await cut.InvokeAsync(() => cut.Find("[data-testid='composer-approval-pill']").Click());
        Assert.False(state.RequireDestructiveApproval);
        Assert.Equal("Auto", cut.Find("[data-testid='composer-approval-pill']").TextContent.Trim());

        state.IsAgentMode = false;
        state.NotifyStateChanged();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-testid='composer-approval-pill']")));

        // Context token pill hidden at 0 tokens, visible > 0 with threshold warning class
        Assert.Empty(cut.FindAll("[data-testid='composer-context-pill']"));
        state.ActiveContextTokens = 14500;
        state.NotifyStateChanged();
        cut.WaitForAssertion(() =>
        {
            var ctxPill = cut.Find("[data-testid='composer-context-pill']");
            Assert.Contains("14.5k tok", ctxPill.TextContent);
            Assert.Contains("warn", ctxPill.ClassName);
        });

        // @file mention autocomplete triggers and inserts relative path
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").Input("Inspect @Wid"));
        var mentionPopup = cut.Find("#mentionMenuPopup");
        Assert.Contains("@src/Widget.cs", mentionPopup.TextContent);
        await cut.InvokeAsync(() => cut.Find("[data-testid='mention-item']").Click());
        Assert.Empty(cut.FindAll("#mentionMenuPopup"));

        // Slash menu includes /memory, /learn, /routines, and /skill:audit-ui
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").Input("/sk"));
        Assert.Contains("skill:audit-ui", cut.Find("#slashMenuPopup").TextContent);
        await cut.InvokeAsync(() => cut.Find("textarea.gs-textarea").Input("/mem"));
        Assert.Contains("memory", cut.Find("#slashMenuPopup").TextContent);
    }

    [Fact]
    public async Task GlacierStudioMain_ConcurrentBackgroundStateBursts_DoNotDropTargetPopoverClickOrThrowOnDispose()
    {
        var (ctx, state, _, _) = CreateContext();
        var cut = await RenderSettledStudioAsync(ctx);

        using var burstCts = new CancellationTokenSource();
        Task burstTask = Task.Run(async () =>
        {
            while (!burstCts.IsCancellationRequested)
            {
                state.NotifyStateChanged();
                await Task.Yield();
            }
        });

        try
        {
            await cut.InvokeAsync(() =>
            {
                cut.Find("[data-testid='composer-target-chip']").Click();
                cut.Find("[data-testid='target-provider-LocalOllama']").Click();
            });

            Assert.Equal(ModelServerProvider.LocalOllama, state.Provider);
            Assert.Empty(cut.FindAll("[data-testid='composer-target-popover']"));

            ctx.Dispose();
            await Task.Delay(50);
        }
        finally
        {
            burstCts.Cancel();
        }

        await burstTask;
    }

    [Fact]
    public async Task FilesDrawer_TreeMutualExclusion_RawNonMarkdownDefault_And_UnifiedDiffWork()
    {
        File.WriteAllText(Path.Combine(_tempRoot, "README.md"), "# Title\n\n## Intro\nHello");
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        string csPath = Path.Combine(_tempRoot, "src", "Demo.cs");
        File.WriteAllText(csPath, "public class Demo\n{\n    public int Value => 2;\n}\n");

        var (ctx, state, docPreview, _) = CreateContext();
        using var bunit = ctx;

        state.DiffService.RecordBaselineIfMissing(csPath, "public class Demo\n{\n    public int Value => 1;\n}\n");
        state.RecordTouchedFile("src/Demo.cs");
        state.OpenRightPanel("doc");

        var cut = await RenderSettledStudioAsync(bunit);

        // Default: Outline visible, Tree collapsed
        Assert.NotEmpty(cut.FindAll(".gs-doc-outline"));
        Assert.Empty(cut.FindAll("[data-testid='doc-file-tree']"));

        // Opening Tree auto-collapses Outline (no 3-up squeeze)
        cut.Find("[data-testid='doc-tree-toggle']").Click();
        Assert.NotEmpty(cut.FindAll("[data-testid='doc-file-tree']"));
        Assert.Empty(cut.FindAll(".gs-doc-outline"));

        // Filter tree to Demo.cs and open it -> non-markdown defaults to Raw view
        cut.Find("[data-testid='doc-tree-filter']").Input("Demo");
        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-tree-file'][data-file-path='src/Demo.cs']").Click());
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("pre.gs-doc-viewer.raw")));

        // Diff toggle renders unified diff hunks for session-modified file
        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-diff-toggle']").Click());
        cut.WaitForAssertion(() =>
        {
            var diffViewer = cut.Find("[data-testid='doc-diff-viewer']");
            Assert.Contains("-    public int Value => 1;", diffViewer.TextContent);
            Assert.Contains("+    public int Value => 2;", diffViewer.TextContent);
        });

        // Unmodified file shows empty diff state
        await cut.InvokeAsync(() => docPreview.LoadFileAsync("README.md"));
        cut.WaitForAssertion(() => Assert.Contains("README.md", cut.Find(".gs-doc-title").TextContent));
        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-diff-toggle']").Click());
        cut.WaitForAssertion(() => Assert.Contains("No session edits recorded", cut.Find("[data-testid='doc-diff-viewer']").TextContent));
    }

    [Fact]
    public async Task MemoryModal_And_RoutinesModal_CrudAndSearchWork()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;

        await state.MemoryService.RememberAsync("Prefer zero-copy spans in DocTree.", ["DocTree"], ["Perf"]);
        state.Sessions[0].Title = "Span Optimization Thread";
        state.Sessions[0].Messages.Add(new ChatMessage { Role = "user", Content = "Optimize Span parser" });

        state.OpenMemoryModal("curated");
        var cut = await RenderSettledStudioAsync(bunit);

        Assert.NotEmpty(cut.FindAll("[data-testid='memory-modal']"));
        cut.Find("[data-testid='user-memory-textarea']").Input("Always use TreatWarningsAsErrors.");
        cut.Find("[data-testid='save-user-memory-btn']").Click();
        Assert.True(state.MemoryService.TryReadUserMemory(out string savedUser, out _));
        Assert.Contains("TreatWarningsAsErrors", savedUser);

        cut.Find("[data-testid='memory-tab-traces']").Click();
        Assert.Single(cut.FindAll("[data-testid='memory-trace-row']"));
        cut.Find("[data-testid='forget-trace-btn']").Click();
        Assert.Empty(cut.FindAll("[data-testid='memory-trace-row']"));

        cut.Find("[data-testid='memory-tab-sessions']").Click();
        cut.Find("[data-testid='past-sessions-search-input']").Input("Span");
        Assert.Contains("Span Optimization Thread", cut.Find("[data-testid='past-session-hit']").TextContent);

        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("escape"));
        Assert.Empty(cut.FindAll("[data-testid='memory-modal']"));

        // Routines Modal: add, pause/resume, delete
        state.OpenRoutinesModal();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='routines-modal']")));
        cut.Find("[data-testid='routine-schedule-input']").Input("every 10m");
        cut.Find("[data-testid='routine-prompt-input']").Input("/status");
        cut.Find("[data-testid='routine-add-btn']").Click();

        var rows = cut.FindAll("[data-testid='routine-row']");
        Assert.Single(rows);
        Assert.Contains("/status", rows[0].TextContent);

        cut.Find("[data-testid='routine-toggle-btn']").Click();
        Assert.Contains("Resume", cut.Find("[data-testid='routine-toggle-btn']").TextContent);

        cut.Find("[data-testid='routine-delete-btn']").Click();
        Assert.Empty(cut.FindAll("[data-testid='routine-row']"));
    }

    [Fact]
    public async Task CompactHud_And_AccentPicker_UpdateContainerClassSidebarAndPreferences()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;
        var cut = await RenderSettledStudioAsync(bunit);

        // Compact HUD mode adds .compact-hud class and auto-collapses sidebar
        Assert.DoesNotContain("compact-hud", cut.Find(".gs-container").ClassName);
        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("toggle-compact-hud"));
        Assert.True(state.IsCompactHudMode);
        Assert.Contains("compact-hud", cut.Find(".gs-container").ClassName);
        Assert.Contains("collapsed", cut.Find("aside.gs-sidebar").ClassName);

        // Accent swatch selection in Settings -> General updates AccentPreset and persists
        cut.Find("button.gs-settings-trigger-btn").Click();
        cut.Find("[data-testid='accent-swatch-emerald']").Click();
        Assert.Equal("emerald", state.AccentPreset);

        // Command palette lists Memory, Routines, Compact HUD, and Switch Model
        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("escape"));
        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("command-palette"));
        string paletteText = cut.Find("div.gs-palette-list").TextContent;
        Assert.Contains("Memory & Knowledge", paletteText);
        Assert.Contains("Routines & Schedules", paletteText);
        Assert.Contains("Toggle Compact HUD Mode", paletteText);
        Assert.Contains("Switch Model / Provider", paletteText);
    }

    [Fact]
    public async Task GlacierBrandMark_RendersInSidebarAndSettingsAboutCard()
    {
        var (ctx, _, _, _) = CreateContext();
        using var bunit = ctx;
        var cut = await RenderSettledStudioAsync(bunit);

        Assert.NotNull(cut.Find(".gs-brand-mark svg.gs-crest"));
        Assert.Equal("Glacier Studio", cut.Find(".gs-brand-title").TextContent.Trim());

        cut.Find("button.gs-settings-trigger-btn").Click();
        var aboutCard = cut.Find("[data-testid='about-glacier-card']");
        Assert.Contains("Glacier Software", aboutCard.TextContent);
        Assert.NotNull(aboutCard.QuerySelector("svg.gs-crest"));
    }

    [Fact]
    public async Task RawInlineEditSave_And_GitHeadDiffFallback_WorkInFilesDrawer()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        string trackedPath = Path.Combine(_tempRoot, "src", "Tracked.cs");
        File.WriteAllText(trackedPath, "class Tracked { int V => 1; }\n");

        static void RunGit(string cwd, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit(5000);
        }

        RunGit(_tempRoot, "init");
        RunGit(_tempRoot, "config", "user.email", "test@glaciersoftware.dev");
        RunGit(_tempRoot, "config", "user.name", "Glacier Test");
        RunGit(_tempRoot, "add", ".");
        RunGit(_tempRoot, "commit", "-m", "init");

        // External edit without session baseline -> git HEAD fallback diff
        File.WriteAllText(trackedPath, "class Tracked { int V => 2; }\n");

        var (ctx, state, docPreview, _) = CreateContext();
        using var bunit = ctx;
        await docPreview.LoadFileAsync("src/Tracked.cs");
        state.OpenRightPanel("doc");
        var cut = await RenderSettledStudioAsync(bunit);

        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-diff-toggle']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("git HEAD", cut.Find("[data-testid='doc-diff-source']").TextContent.Trim());
            Assert.Contains("+class Tracked { int V => 2; }", cut.Find("[data-testid='doc-diff-viewer']").TextContent);
        });

        // Switch to Raw -> Edit -> Save -> updates disk and records Session baseline
        await cut.InvokeAsync(() => cut.FindAll("button.gs-toggle-btn").First(b => b.TextContent.Trim() == "Raw").Click());
        cut.Find("[data-testid='doc-raw-edit-btn']").Click();
        cut.Find("[data-testid='doc-raw-editor']").Input("class Tracked { int V => 3; }\n");
        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-raw-save-btn']").Click());

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("int V => 3;", File.ReadAllText(trackedPath));
            Assert.True(state.DiffService.HasBaseline(trackedPath));
        });

        await cut.InvokeAsync(() => cut.Find("[data-testid='doc-diff-toggle']").Click());
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Session", cut.Find("[data-testid='doc-diff-source']").TextContent.Trim());
            Assert.Contains("+class Tracked { int V => 3; }", cut.Find("[data-testid='doc-diff-viewer']").TextContent);
        });
    }

    [Fact]
    public async Task MemoryModal_ConsolidateTraces_And_InteractiveSkillsTab_Work()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;

        await state.MemoryService.RememberAsync("Use StudioJsonContext for AOT serialization.", ["StudioJsonContext"], ["AOT"]);
        state.OpenMemoryModal("traces");
        var cut = await RenderSettledStudioAsync(bunit);

        // Consolidate traces -> stages into MEMORY.md draft & switches to curated
        cut.Find("[data-testid='consolidate-traces-btn']").Click();
        Assert.Equal("curated", state.ActiveMemoryModalTab);
        string stagedDraft = cut.Find("[data-testid='workspace-memory-textarea']").GetAttribute("value") ?? "";
        Assert.Contains("StudioJsonContext", stagedDraft);

        // Switch to Skills tab -> create, toggle disable/enable, delete
        cut.Find("[data-testid='memory-tab-skills']").Click();
        Assert.Equal("skills", state.ActiveMemoryModalTab);

        cut.Find("[data-testid='new-skill-btn']").Click();
        cut.Find("[data-testid='skill-editor-textarea']").Input("""
            ---
            name: build-audit
            description: Verify Release build
            triggers: [build]
            read-only: true
            ---
            Run dotnet build -c Release.
            """);
        cut.Find("[data-testid='save-skill-btn']").Click();

        Assert.Single(cut.FindAll("[data-testid='memory-skill-card']"));
        Assert.True(state.SkillsService.IsSkillEnabled("build-audit"));

        cut.Find("[data-testid='skill-toggle-btn']").Click();
        Assert.False(state.SkillsService.IsSkillEnabled("build-audit"));
        Assert.Equal("Enable", cut.Find("[data-testid='skill-toggle-btn']").TextContent.Trim());

        cut.Find("[data-testid='skill-toggle-btn']").Click();
        Assert.True(state.SkillsService.IsSkillEnabled("build-audit"));

        cut.Find("[data-testid='skill-delete-btn']").Click();
        Assert.Empty(cut.FindAll("[data-testid='memory-skill-card']"));
    }

    [Fact]
    public async Task SettingsRuntimesNpuToggle_RoutinesWeekdayPresets_And_ToastNotifications_Work()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;
        state.OpenSettingsModal("runtimes");
        var cut = await RenderSettledStudioAsync(bunit);

        await cut.InvokeAsync(() => cut.Find("[data-testid='npu-memory-embeddings-toggle']").Change(true));
        Assert.True(state.EnableNpuMemoryEmbeddings);
        Assert.Contains("Hash fallback", cut.Find("[data-testid='npu-memory-embeddings-status']").TextContent);

        cut.Find("button.gs-modal-close-btn").Click();
        state.OpenRoutinesModal();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid='routines-modal']")));

        cut.Find("[data-testid='routine-preset-weekdays']").Click();
        cut.Find("[data-testid='routine-prompt-input']").Input("/status");
        cut.Find("[data-testid='routine-add-btn']").Click();

        var row = cut.Find("[data-testid='routine-row']");
        Assert.Contains("weekdays 09:00", row.TextContent);
        Assert.Contains("Weekly", row.TextContent);

        // Routine completion/failure toast renders and dismisses cleanly
        state.PushNotification("Routine Completed", "weekdays 09:00 -> /status", isError: false, routineId: "r1", sessionId: state.ActiveSession.Id);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-testid='routine-toast']")));
        cut.Find("[data-testid='routine-toast-dismiss']").Click();
        Assert.Empty(cut.FindAll("[data-testid='routine-toast']"));
    }

    [Fact]
    public void StudioUiHelpers_SmartTitleGeneration_And_EffectiveLegacyFallback_Work()
    {
        Assert.True(StudioUiHelpers.IsDefaultSessionTitle("Workspace Session"));
        Assert.True(StudioUiHelpers.IsDefaultSessionTitle("New Conversation"));
        Assert.True(StudioUiHelpers.IsDefaultSessionTitle("Initial Chat"));
        Assert.False(StudioUiHelpers.IsDefaultSessionTitle("Custom Thread"));

        Assert.False(StudioUiHelpers.TryGenerateSessionTitleFromPrompt("/status", out _));
        Assert.False(StudioUiHelpers.TryGenerateSessionTitleFromPrompt("/help", out _));

        Assert.True(StudioUiHelpers.TryGenerateSessionTitleFromPrompt(
            "Please fix @Components/Sidebar/StudioSidebar.razor so project folders collapse smoothly across sessions?",
            out string title));
        Assert.StartsWith("Fix StudioSidebar.razor", title, StringComparison.Ordinal);
        Assert.True(title.Length <= 42);
        Assert.EndsWith("…", title, StringComparison.Ordinal);

        // Legacy persisted "Workspace Session" with an existing user turn gets a readable effective title
        var legacy = new StudioSession
        {
            Title = "Workspace Session",
            Messages = new List<ChatMessage>
            {
                new() { Role = "assistant", Content = "Welcome" },
                new() { Role = "user", Content = "/goal Build the release pipeline checks" }
            }
        };
        Assert.Equal("Build the release pipeline checks", StudioUiHelpers.GetEffectiveSessionTitle(legacy));
    }

    [Fact]
    public async Task StudioSidebar_GroupsByProjectAndDay_CollapsesOlderGroups_And_ExpandsOnToggleOrSearch()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;
        string workspace = _tempRoot;

        string otherProject = Path.Combine(Path.GetDirectoryName(workspace) ?? workspace, "OtherRepo_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(otherProject);
        try
        {
            var activeToday = state.ActiveSession;
            activeToday.Title = "Active Today Thread";
            activeToday.UpdatedAt = DateTime.Now;

            var activeYesterday = state.CreateNewSession("Workspace Session");
            activeYesterday.WorkspaceRoot = workspace;
            activeYesterday.UpdatedAt = DateTime.Now.AddDays(-1);
            activeYesterday.Messages.Add(new ChatMessage { Role = "user", Content = "Investigate GPU cache warmup latency" });

            var otherOlder = state.CreateNewSession("Other Repo Audit");
            otherOlder.WorkspaceRoot = otherProject;
            otherOlder.UpdatedAt = DateTime.Now.AddDays(-3);

            // Switch active back to Today session so Yesterday & OtherRepo start collapsed
            state.SwitchSession(activeToday.Id);

            var cut = await RenderSettledStudioAsync(bunit);

            var projectHeaders = cut.FindAll("[data-testid='history-project-toggle']");
            Assert.Equal(2, projectHeaders.Count);
            Assert.Equal("true", projectHeaders[0].GetAttribute("aria-expanded"));
            Assert.Equal("false", projectHeaders[1].GetAttribute("aria-expanded"));

            // Active Today is visible; Yesterday & OtherRepo are collapsed by default
            Assert.Contains("Active Today Thread", cut.Markup);
            Assert.DoesNotContain("Investigate GPU cache warmup latency", cut.Markup);
            Assert.DoesNotContain("Other Repo Audit", cut.Markup);

            // Expanding Yesterday reveals the smart fallback title for the legacy "Workspace Session"
            var dayHeaders = cut.FindAll("[data-testid='history-day-toggle']");
            Assert.Equal(2, dayHeaders.Count);
            Assert.Equal("true", dayHeaders[0].GetAttribute("aria-expanded"));
            Assert.Equal("false", dayHeaders[1].GetAttribute("aria-expanded"));
            dayHeaders[1].Click();
            Assert.Contains("Investigate GPU cache warmup latency", cut.Markup);

            // Collapse Yesterday again, then verify searching auto-expands collapsed project + day
            cut.FindAll("[data-testid='history-day-toggle']")[1].Click();
            Assert.DoesNotContain("Investigate GPU cache warmup latency", cut.Markup);

            cut.Find("input.gs-session-search-input").Input("Other Repo");
            Assert.Contains("Other Repo Audit", cut.Markup);
        }
        finally
        {
            try { Directory.Delete(otherProject, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StudioSidebar_BatchCleanup_SearchSelectProjectDayAllAndConfirmDelete_Works()
    {
        var (ctx, state, _, _) = CreateContext();
        using var bunit = ctx;

        var keep = state.ActiveSession;
        keep.Title = "Production Hotfix";

        var old1 = state.CreateNewSession("Scratch Test One");
        var old2 = state.CreateNewSession("Scratch Test Two");
        var old3 = state.CreateNewSession("Scratch Yesterday");
        old3.UpdatedAt = DateTime.Now.AddDays(-1);
        state.SwitchSession(keep.Id);

        var cut = await RenderSettledStudioAsync(bunit);

        // Enter selection mode and filter by "Scratch"
        cut.Find("[data-testid='history-select-mode-btn']").Click();
        Assert.NotNull(cut.Find("[data-testid='history-batch-bar']"));
        cut.Find("input.gs-session-search-input").Input("Scratch");

        // Select Today's matching group via day checkbox (2 chats), then Select All matching (3 chats)
        var dayCheckboxes = cut.FindAll("[data-testid='history-day-checkbox']");
        Assert.Equal(2, dayCheckboxes.Count);
        dayCheckboxes[0].Change(true);
        Assert.Contains("Delete (2)", cut.Find("[data-testid='history-batch-delete-btn']").TextContent);

        cut.Find("[data-testid='history-select-all-btn']").Click();
        Assert.Contains("Delete (3)", cut.Find("[data-testid='history-batch-delete-btn']").TextContent);

        // 2-step confirmation: arm -> Confirm deletes ONLY the 3 filtered/selected chats, keeping "Production Hotfix"
        cut.Find("[data-testid='history-batch-delete-btn']").Click();
        cut.Find("[data-testid='history-batch-confirm-btn']").Click();

        Assert.Single(state.Sessions);
        Assert.Equal(keep.Id, state.ActiveSession.Id);
        Assert.DoesNotContain(state.Sessions, s => s.Id == old1.Id || s.Id == old2.Id || s.Id == old3.Id);
    }
}
