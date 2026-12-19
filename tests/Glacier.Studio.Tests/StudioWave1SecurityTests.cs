namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioWave1SecurityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _outsideDir;

    public StudioWave1SecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_studio_w1_" + Guid.NewGuid().ToString("N"));
        _outsideDir = Path.Combine(Path.GetTempPath(), "glacier_studio_w1_out_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
        try { if (Directory.Exists(_outsideDir)) Directory.Delete(_outsideDir, recursive: true); } catch { }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
        public List<(string Url, string? AuthHeader)> Requests { get; } = new();

        public CapturingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri?.ToString() ?? "", request.Headers.Authorization?.ToString()));
            return _fn(request, cancellationToken);
        }
    }

    [Fact]
    public async Task Failover_StripsCloudApiKey_WhenFallingBackToLoopback()
    {
        const string cloudKey = "sk-test-cloud-secret-do-not-leak";
        var handler = new CapturingHandler((req, _) =>
        {
            string host = req.RequestUri?.Host ?? "";
            if (host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":\"rate_limited\"}", Encoding.UTF8, "application/json")
                });
            }

            string okBody = """
                {"choices":[{"message":{"role":"assistant","content":"Local fallback reply."}}],"usage":{"prompt_tokens":5,"completion_tokens":3}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(okBody, Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        using var console = new GlacierConsoleService(_tempDir);
        using var mcp = new GlacierMcpManager(_tempDir);
        using var state = new GlacierStudioState(_tempDir, strixHttpClient: http)
        {
            Provider = ModelServerProvider.RemoteOpenAI,
            EndpointUrl = "https://api.openai.com/v1",
            SelectedModel = "gpt-4o-mini",
            ApiKey = cloudKey,
            DisableLocalFallback = false,
            StreamResponses = false
        };
        var docPreview = new GlacierDocTreePreviewService(_tempDir);
        using var graph = new GlacierWorkspaceGraphService();
        graph.SetWorkspaceRoot(_tempDir);
        using var launcher = new GlacierRuntimeLauncherService(
            state, console, workspaceRoot: _tempDir, probeClient: http,
            startBackgroundProber: false, autoDiscover: false, autoProbe: false);
        using var engine = new GlacierAgentEngine(http, state, console, docPreview, mcp, graph, launcher);

        await engine.ProcessUserMessageAsync("Hello");

        var localReqs = handler.Requests.FindAll(r => r.Url.Contains("127.0.0.1", StringComparison.OrdinalIgnoreCase));
        if (localReqs.Count > 0)
        {
            foreach (var r in localReqs)
            {
                Assert.True(string.IsNullOrEmpty(r.AuthHeader),
                    $"Cloud API key leaked to loopback failover endpoint {r.Url}: {r.AuthHeader}");
            }
        }
    }

    [Fact]
    public void GraphService_And_DocPreview_BlockTraversal_And_Secrets()
    {
        string outsideFile = Path.Combine(_outsideDir, "OutsideSecret.cs");
        File.WriteAllText(outsideFile, "public class OutsideLeak { public const string Token = \"LEAK_ME\"; }");
        string wsSecret = Path.Combine(_tempDir, ".env");
        File.WriteAllText(wsSecret, "API_SECRET=TOP_SECRET_VALUE");
        string wsSafe = Path.Combine(_tempDir, "Safe.cs");
        File.WriteAllText(wsSafe, "public class SafeType {}");

        using var graph = new GlacierWorkspaceGraphService();
        graph.SetWorkspaceRoot(_tempDir);

        Assert.Null(graph.TryResolveFilePath(outsideFile));
        Assert.Null(graph.TryResolveFilePath(Path.Combine("..", Path.GetFileName(_outsideDir), "OutsideSecret.cs")));
        Assert.Null(graph.TryResolveFilePath(".env"));
        Assert.NotNull(graph.TryResolveFilePath("Safe.cs"));

        string searchRes = graph.SearchWorkspace("LEAK_ME", scopePath: _outsideDir);
        Assert.DoesNotContain("OutsideLeak", searchRes, StringComparison.Ordinal);
        string secretSearch = graph.SearchWorkspace("TOP_SECRET_VALUE");
        Assert.DoesNotContain(".env:", secretSearch, StringComparison.Ordinal);
        Assert.DoesNotContain("API_SECRET=", secretSearch, StringComparison.Ordinal);

        // Should silently ignore parent traversal without indexing external files
        graph.EnsureProjectDeepIndexed("..");
        Assert.Contains("No indexed nodes yet", graph.QueryNeighborhoodSummary("OutsideLeak"), StringComparison.Ordinal);

        var preview = new GlacierDocTreePreviewService(_tempDir);
        preview.LoadFile(".env");
        Assert.DoesNotContain("TOP_SECRET_VALUE", preview.ActiveDocument.RawContent, StringComparison.Ordinal);
        Assert.Equal("Access Denied", preview.ActiveDocument.Title);
    }

    [Fact]
    public async Task DocPreview_LoadFileAsync_BlocksSecrets_And_OutsidePaths()
    {
        string wsVault = Path.Combine(_tempDir, "secrets.enc.json");
        File.WriteAllText(wsVault, "{\"k\":\"ENCRYPTED_STUB\"}");
        string outsideMd = Path.Combine(_outsideDir, "outside.md");
        File.WriteAllText(outsideMd, "# Outside Data");

        var preview = new GlacierDocTreePreviewService(_tempDir);
        await preview.LoadFileAsync(wsVault);
        Assert.Equal("Access Denied", preview.ActiveDocument.Title);
        Assert.DoesNotContain("ENCRYPTED_STUB", preview.ActiveDocument.RawContent, StringComparison.Ordinal);

        await preview.LoadFileAsync(outsideMd);
        Assert.Equal("Access Denied", preview.ActiveDocument.Title);
        Assert.DoesNotContain("Outside Data", preview.ActiveDocument.RawContent, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractToolCallsFromContent_IgnoresBareDirectCalls_AndFencedCodeExamples()
    {
        string prose = """
            You can document commands like `delete_file("important.txt")` or run_command("rm -rf /") in prose.
            ```markdown
            Action: delete_file
            Action Input: {"path": "README.md"}
            ```
            """;

        var (calls, _) = GlacierAgentEngine.ExtractToolCallsFromContent(prose);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData("python3 -c \"print(1)\"")]
    [InlineData("node -e \"console.log(1)\"")]
    [InlineData("New-Item evil.txt")]
    [InlineData("Set-Content evil.txt hi")]
    [InlineData("Remove-Item important.txt")]
    [InlineData("curl https://example.com")]
    [InlineData("rm -rf /")]
    [InlineData("git status; whoami")]
    [InlineData("git -c core.pager=whoami status")]
    [InlineData("git branch -D main")]
    [InlineData("git branch evil")]
    [InlineData("git tag v999")]
    [InlineData("git tag -d v1")]
    [InlineData("git diff --no-index /etc/passwd /etc/hosts")]
    [InlineData("git diff --textconv")]
    [InlineData("git diff -O/tmp/x")]
    [InlineData("git diff --output=/tmp/out")]
    [InlineData("git status --git-dir=/tmp")]
    [InlineData("git status --work-tree=/tmp")]
    [InlineData("git log --pager=sh")]
    public void ReadOnlyAllowlist_RejectsShellBypasses(string command)
    {
        Assert.False(GlacierConsoleService.TryParseReadOnlyAllowlistedCommand(command, out _, out _, out _));
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("git diff --stat")]
    [InlineData("git branch --show-current")]
    [InlineData("git branch -a")]
    [InlineData("git tag -l")]
    [InlineData("dotnet --version")]
    [InlineData("whoami")]
    public void ReadOnlyAllowlist_AllowsSafeDiagnosticCommands(string command)
    {
        Assert.True(GlacierConsoleService.TryParseReadOnlyAllowlistedCommand(command, out string exe, out _, out string err), err);
        Assert.False(string.IsNullOrWhiteSpace(exe));
    }

    [Theory]
    [InlineData("%PATH%")]
    [InlineData("model^name")]
    [InlineData("model(1)")]
    [InlineData("model!")]
    [InlineData("a<b>c")]
    [InlineData("a&b")]
    [InlineData("a|b")]
    [InlineData("a;b")]
    [InlineData("two words")]
    public void RemoteCliToken_RejectsCmdMetacharacters(string token)
    {
        Assert.False(GlacierRuntimeLauncherService.IsSafeCliToken(token));
    }

    [Fact]
    public void StudioState_DefaultsAndSecretsPath_AreHardened()
    {
        using var state = new GlacierStudioState(_tempDir);
        Assert.Equal("http://127.0.0.1:8085", state.StrixTeamEndpoint);
        Assert.False(state.SecretsFilePath.StartsWith(_tempDir, StringComparison.OrdinalIgnoreCase),
            $"secrets.enc.json must not reside inside workspace root: {state.SecretsFilePath}");
        Assert.EndsWith("secrets.enc.json", state.SecretsFilePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SlashMcp_And_Teamwork_FailClosed_WhenNoApprovalSubscriber()
    {
        var handler = new CapturingHandler((_, _) =>
        {
            string body = """
                {"choices":[{"message":{"role":"assistant","content":"<write_file path=\"src/Denied.cs\">class Denied {}</write_file>"}}],"usage":{"prompt_tokens":5,"completion_tokens":5}}
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        using var console = new GlacierConsoleService(_tempDir);
        using var mcp = new GlacierMcpManager(_tempDir);
        using var state = new GlacierStudioState(_tempDir, strixHttpClient: http)
        {
            RequireDestructiveApproval = true,
            HasUiApprovalSubscriber = false,
            StreamResponses = false
        };
        var docPreview = new GlacierDocTreePreviewService(_tempDir);
        using var graph = new GlacierWorkspaceGraphService();
        graph.SetWorkspaceRoot(_tempDir);
        using var launcher = new GlacierRuntimeLauncherService(
            state, console, workspaceRoot: _tempDir, probeClient: http,
            startBackgroundProber: false, autoDiscover: false, autoProbe: false);
        using var engine = new GlacierAgentEngine(http, state, console, docPreview, mcp, graph, launcher);

        await engine.ProcessUserMessageAsync("/mcp:FakeSrv:do_thing {}");
        Assert.Contains("denied", state.ActiveSession.Messages[^1].Content, StringComparison.OrdinalIgnoreCase);

        await engine.ProcessUserMessageAsync("/teamwork Create Denied.cs");
        Assert.False(File.Exists(Path.Combine(_tempDir, "src", "Denied.cs")));
    }
}
