namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using Bunit;
using Glacier.Studio.Components;
using Glacier.Studio.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public sealed class UiChromeAndMojibakeAuditTests : IDisposable
{
    private static readonly string[] BrokenPlaceholders =
    [
        "TODO",
        "TBD",
        "Placeholder",
        "???"
    ];

    private static readonly string[] MojibakeMarkers =
    [
        "âš¡",
        "ðŸ",
        "â†",
        "â–",
        "â€",
        "Ã—",
        "\uFFFD"
    ];

    private static readonly string[] TailwindBlueMarkers =
    [
        "#3b82f6",
        "#2563eb",
        "#60a5fa"
    ];

    private static readonly Regex JsEvalRegex = new(@"(?<![.\w])(?:eval|Function)\s*\(", RegexOptions.Compiled);

    private readonly string _tempDir;

    public UiChromeAndMojibakeAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_studio_audit_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static string ResolveStudioSourceDir()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            string candidate = Path.Combine(dir, "src", "Glacier.Studio");
            if (File.Exists(Path.Combine(candidate, "Glacier.Studio.csproj")))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        throw new DirectoryNotFoundException("Could not locate Glacier.Studio/src/Glacier.Studio directory.");
    }

    private sealed class QuietStubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"enabled":true,"team_name":"glacier-strix-swarm","members":[]}""", Encoding.UTF8, "application/json")
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new HttpClient(_handler, disposeHandler: false);
    }

    private (TestContext Ctx, GlacierStudioState State) CreateAuditContext()
    {
        var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var handler = new QuietStubHttpHandler();
        var httpClient = new HttpClient(handler, disposeHandler: false);
        var console = new GlacierConsoleService(_tempDir);
        var mcp = new GlacierMcpManager(_tempDir);
        var state = new GlacierStudioState(_tempDir, strixHttpClient: httpClient);
        var docPreview = new GlacierDocTreePreviewService();
        var graph = new GlacierWorkspaceGraphService();
        var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: _tempDir,
            probeClient: httpClient,
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);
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

        return (ctx, state);
    }

    private static void AssertNoChromeOrMojibakeDefects(string text, string context, bool checkTailwindAndPlaceholders)
    {
        foreach (string marker in MojibakeMarkers)
        {
            Assert.False(text.Contains(marker, StringComparison.Ordinal),
                $"UTF-8 mojibake marker '{marker}' found in {context}.");
        }

        if (!checkTailwindAndPlaceholders) return;

        foreach (string color in TailwindBlueMarkers)
        {
            Assert.False(text.Contains(color, StringComparison.OrdinalIgnoreCase),
                $"Tailwind blue '{color}' found in {context}; use Glacier Matte Obsidian & Ice Cyan tokens.");
        }

        foreach (string line in text.Split('\n'))
        {
            foreach (string placeholder in BrokenPlaceholders)
            {
                if (string.Equals(placeholder, "Placeholder", StringComparison.Ordinal))
                {
                    // Allow HTML placeholder="..." and CSS ::placeholder while banning unreplaced "Placeholder" UI labels
                    string stripped = Regex.Replace(line, @"placeholder\s*=\s*""[^""]*""|::placeholder", "", RegexOptions.IgnoreCase);
                    Assert.False(stripped.Contains(placeholder, StringComparison.Ordinal),
                        $"Broken placeholder '{placeholder}' found in {context}: {line.Trim()}");
                }
                else
                {
                    Assert.False(line.Contains(placeholder, StringComparison.Ordinal),
                        $"Broken placeholder '{placeholder}' found in {context}: {line.Trim()}");
                }
            }
        }
    }

    [Fact]
    public void SourceFiles_RazorCssJsHtmlCs_HaveZeroMojibakePlaceholdersTailwindBlueOrEval()
    {
        string srcDir = ResolveStudioSourceDir();
        var files = Directory.EnumerateFiles(srcDir, "*.*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(f => f.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                        f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(files);

        foreach (string file in files)
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string content = File.ReadAllText(file, Encoding.UTF8);
            bool isWebUiFile = file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                               file.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ||
                               file.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                               file.EndsWith(".html", StringComparison.OrdinalIgnoreCase);

            AssertNoChromeOrMojibakeDefects(content, rel, checkTailwindAndPlaceholders: isWebUiFile);

            if (file.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                file.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
            {
                Assert.False(JsEvalRegex.IsMatch(content),
                    $"Dynamic JS eval/Function invocation found in {rel}.");
            }
        }
    }

    [Fact]
    public void Pillar4_Security_CspMetaTagPresent_AndAllMarkupStringUsagesAreSanitized()
    {
        string srcDir = ResolveStudioSourceDir();
        string indexHtml = File.ReadAllText(Path.Combine(srcDir, "wwwroot", "index.html"), Encoding.UTF8);
        string programCs = File.ReadAllText(Path.Combine(srcDir, "Program.cs"), Encoding.UTF8);
        Assert.Contains("Content-Security-Policy", indexHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'self'", indexHtml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Content-Security-Policy", programCs, StringComparison.OrdinalIgnoreCase);

        string[] allowedMarkupStringSources =
        [
            "GlacierMarkdownRenderer.Render(",
            "StudioUiHelpers.GetSlashIconSvg(",
            "ResolveFormattedHtmlWithWorkspaceImages(",
            "log.HtmlMessage"
        ];

        foreach (string razorFile in Directory.EnumerateFiles(srcDir, "*.razor", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                                 !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)))
        {
            string rel = Path.GetRelativePath(srcDir, razorFile);
            string content = File.ReadAllText(razorFile, Encoding.UTF8);
            foreach (Match m in Regex.Matches(content, @"\(\s*MarkupString\s*\)\s*([^\r\n\)]+\)?)"))
            {
                string expr = m.Groups[1].Value.Trim();
                bool isAllowed = allowedMarkupStringSources.Any(s => expr.StartsWith(s, StringComparison.Ordinal));
                Assert.True(isAllowed,
                    $"Unsanitized or unreviewed MarkupString expression '{expr}' found in {rel}.");
            }
        }
    }

    [Fact]
    public async Task RenderedDom_AllDrawersAndModals_HaveValidAriaLabelsLandmarksAndZeroBrokenText()
    {
        File.WriteAllText(Path.Combine(_tempDir, "README.md"), "# Glacier Audit\n\nClean content.\n");
        var (ctx, state) = CreateAuditContext();
        using var bunit = ctx;

        state.UpsertRemoteNode(new RemoteNodeProfile
        {
            Id = "audit-node",
            Name = "Audit Node",
            EndpointUrl = "http://127.0.0.1:8080/v1",
            DefaultModel = "qwen3-8b"
        });

        var cut = bunit.RenderComponent<GlacierStudioMain>();

        // 1. Landmarks in main layout
        var aside = cut.Find("aside.gs-sidebar");
        Assert.False(string.IsNullOrWhiteSpace(aside.GetAttribute("aria-label")));
        Assert.NotNull(cut.Find("main.gs-chat-panel"));
        Assert.NotNull(cut.Find("header.gs-chat-header"));
        Assert.NotNull(cut.Find("svg.gs-crest"));

        // 2. Walk every Right Inspector tab
        state.OpenRightPanel("agents");
        cut.Render();
        string[] drawerTabs = ["agents", "doc", "console", "graph", "telemetry"];
        foreach (string tab in drawerTabs)
        {
            await cut.InvokeAsync(() => state.OpenRightPanel(tab));
            AuditRenderedElements(cut, $"drawer:{tab}");
        }
        await cut.InvokeAsync(() => state.CloseRightPanel());

        // 3. Walk every Settings modal tab
        string[] settingsTabs = ["general", "models", "runtimes", "cluster", "mcp", "security"];
        foreach (string tab in settingsTabs)
        {
            await cut.InvokeAsync(() => state.OpenSettingsModal(tab));
            var dialog = cut.Find("div.gs-modal-card[role='dialog']");
            Assert.Equal("true", dialog.GetAttribute("aria-modal"));
            Assert.False(string.IsNullOrWhiteSpace(dialog.GetAttribute("aria-label")));
            AuditRenderedElements(cut, $"settings:{tab}");
        }
        await cut.InvokeAsync(() => state.CloseSettingsModal());

        // 4. Walk every Memory modal tab
        string[] memoryTabs = ["curated", "traces", "sessions", "skills"];
        foreach (string tab in memoryTabs)
        {
            await cut.InvokeAsync(() => state.OpenMemoryModal(tab));
            var dialog = cut.Find("div.gs-modal-card[role='dialog']");
            Assert.Equal("true", dialog.GetAttribute("aria-modal"));
            Assert.False(string.IsNullOrWhiteSpace(dialog.GetAttribute("aria-label")));
            AuditRenderedElements(cut, $"memory:{tab}");
        }
        await cut.InvokeAsync(() => state.CloseMemoryModal());

        // 5. Routines modal + Command Palette modal
        await cut.InvokeAsync(() => state.OpenRoutinesModal());
        var routinesDialog = cut.Find("[data-testid='routines-modal']");
        Assert.Equal("dialog", routinesDialog.GetAttribute("role"));
        Assert.Equal("true", routinesDialog.GetAttribute("aria-modal"));
        AuditRenderedElements(cut, "routines");
        await cut.InvokeAsync(() => state.CloseRoutinesModal());

        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("command-palette"));
        var paletteDialog = cut.Find("div.gs-palette-card[role='dialog']");
        Assert.Equal("true", paletteDialog.GetAttribute("aria-modal"));
        Assert.False(string.IsNullOrWhiteSpace(paletteDialog.GetAttribute("aria-label")));
        AuditRenderedElements(cut, "command-palette");
        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("escape"));
    }

    private static void AuditRenderedElements(IRenderedFragment root, string viewName)
    {
        AssertNoChromeOrMojibakeDefects(root.Markup, $"dom:{viewName}", checkTailwindAndPlaceholders: true);
        foreach (var el in root.FindAll("*"))
        {
            string tag = el.TagName;
            if (tag.Equals("BUTTON", StringComparison.OrdinalIgnoreCase))
            {
                string text = el.TextContent?.Trim() ?? "";
                bool isIconOnly = string.IsNullOrWhiteSpace(text) || text is "×" or "✕" or "+" or "-" or "⚙" or "⋯" or "▾";
                if (isIconOnly)
                {
                    bool hasLabel = !string.IsNullOrWhiteSpace(el.GetAttribute("aria-label")) ||
                                    !string.IsNullOrWhiteSpace(el.GetAttribute("title"));
                    Assert.True(hasLabel, $"Icon button '{el.OuterHtml}' in '{viewName}' lacks aria-label or title.");
                }
            }
            else if (tag is "INPUT" or "SELECT" or "TEXTAREA")
            {
                string? style = el.GetAttribute("style");
                if (style != null && style.Contains("display: none", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool hasAriaOrTitle = !string.IsNullOrWhiteSpace(el.GetAttribute("aria-label")) ||
                                      !string.IsNullOrWhiteSpace(el.GetAttribute("title"));
                bool wrappedInLabel = el.Closest("label") != null;
                bool hasIdForLabel = !string.IsNullOrWhiteSpace(el.Id) &&
                                     root.FindAll($"label[for='{el.Id}']").Count > 0;
                Assert.True(hasAriaOrTitle || wrappedInLabel || hasIdForLabel,
                    $"Form control <{tag.ToLowerInvariant()}> '{el.OuterHtml}' in '{viewName}' lacks aria-label, title, or associated <label>.");
            }
        }
    }
}
