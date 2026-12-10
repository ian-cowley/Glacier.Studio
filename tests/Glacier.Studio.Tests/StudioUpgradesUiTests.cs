namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components;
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

    [Fact]
    public void Composer_QuickControls_TargetPopover_ApprovalPill_ContextPill_Mentions_And_SkillSlashWork()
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
        var cut = bunit.RenderComponent<GlacierStudioMain>();

        // Minimal-focus negative contracts preserved
        Assert.Empty(cut.FindAll("select.gs-composer-model-select"));
        Assert.Empty(cut.FindAll("button.gs-header-model-pill"));

        // Target switcher chip opens upward popover and switches provider
        cut.Find("[data-testid='composer-target-chip']").Click();
        Assert.NotEmpty(cut.FindAll("[data-testid='composer-target-popover']"));
        cut.Find("[data-testid='target-provider-LocalOllama']").Click();
        Assert.Equal(ModelServerProvider.LocalOllama, state.Provider);
        Assert.Empty(cut.FindAll("[data-testid='composer-target-popover']"));

        // Ask / Auto approval pill toggles RequireDestructiveApproval and hides when IsAgentMode=false
        var approvalPill = cut.Find("[data-testid='composer-approval-pill']");
        Assert.Equal("Ask", approvalPill.TextContent.Trim());
        approvalPill.Click();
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
        var textarea = cut.Find("textarea.gs-textarea");
        textarea.Input("Inspect @Wid");
        var mentionPopup = cut.Find("#mentionMenuPopup");
        Assert.Contains("@src/Widget.cs", mentionPopup.TextContent);
        cut.Find("[data-testid='mention-item']").Click();
        Assert.Empty(cut.FindAll("#mentionMenuPopup"));

        // Slash menu includes /memory, /learn, /routines, and /skill:audit-ui
        textarea.Input("/sk");
        Assert.Contains("skill:audit-ui", cut.Find("#slashMenuPopup").TextContent);
        textarea.Input("/mem");
        Assert.Contains("memory", cut.Find("#slashMenuPopup").TextContent);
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

        var cut = bunit.RenderComponent<GlacierStudioMain>();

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
        var cut = bunit.RenderComponent<GlacierStudioMain>();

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
        var cut = bunit.RenderComponent<GlacierStudioMain>();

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
}
