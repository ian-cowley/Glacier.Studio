using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Graph.CodeGraph;
using Glacier.Studio.Services;
using Xunit;

namespace Glacier.Studio.Tests;

public sealed class Pillar23To26IntegrationTests : IDisposable
{
    private readonly string _tempRoot;

    public Pillar23To26IntegrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "GlacierStudioP23To26_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    // =========================================================================
    // 1. Pillar 23: CodeGraph v2 (>250 files, incremental delta, cross-repo impact)
    // =========================================================================

    [Fact]
    public void CodeGraphV2_IndexesOver250Files_CrossRepoImpact_AndIncrementalDelta()
    {
        string coreSrc = Path.Combine(_tempRoot, "RepoCore", "src", "RepoCore");
        string appSrc = Path.Combine(_tempRoot, "RepoApp", "src", "RepoApp");
        Directory.CreateDirectory(coreSrc);
        Directory.CreateDirectory(appSrc);

        File.WriteAllText(Path.Combine(coreSrc, "RepoCore.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(appSrc, "RepoApp.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="../../../RepoCore/src/RepoCore/RepoCore.csproj" />
              </ItemGroup>
            </Project>
            """);

        // Shared symbol in RepoCore called from RepoApp
        string coreServicePath = Path.Combine(coreSrc, "CoreEngine.cs");
        File.WriteAllText(coreServicePath, """
            namespace RepoCore;
            public interface ICoreRunner { void ExecuteCore(); }
            public sealed class CoreEngine : ICoreRunner
            {
                public void ExecuteCore() { }
            }
            """);

        File.WriteAllText(Path.Combine(appSrc, "AppEntry.cs"), """
            using RepoCore;
            namespace RepoApp;
            public sealed class AppEntry
            {
                public void Run(CoreEngine engine) => engine.ExecuteCore();
            }
            """);

        // Create 268 additional C# files across RepoCore & RepoApp (> 250 total files!)
        for (int i = 0; i < 268; i++)
        {
            string dir = (i % 2 == 0) ? coreSrc : appSrc;
            File.WriteAllText(Path.Combine(dir, $"GeneratedModule{i:D3}.cs"), $$"""
                namespace {{(i % 2 == 0 ? "RepoCore" : "RepoApp")}};
                public sealed class GeneratedModule{{i:D3}}
                {
                    public int Compute{{i:D3}}() => {{i}};
                }
                """);
        }

        using var svc = new GlacierWorkspaceGraphService(
            _tempRoot,
            new WorkspaceRagOptions
            {
                EnableBackgroundBootstrap = false,
                EnableNpuEmbeddings = false,
                MaxWorkspaceFilesToIndex = 16 // semantic chunking stays cleanly bounded
            });

        svc.EnsureBootstrapped();

        // Structural CodeGraph v2 must index all 270 C# files without the old 250-file cap!
        Assert.NotNull(svc.LastCodeGraphStats);
        Assert.True(svc.LastCodeGraphStats!.FilesIndexed >= 270,
            $"Expected >= 270 structurally indexed files, got {svc.LastCodeGraphStats.FilesIndexed}.");

        // Cross-repo .csproj impact: changing RepoCore impacts RepoApp via depends_on_repo
        CodeImpactReport repoImpact = svc.QueryCodeImpact("repo:RepoCore", maxDepth: 2, limit: 20);
        Assert.Contains(repoImpact.AffectedSymbols, h =>
            string.Equals(h.Symbol.Name, "RepoApp", StringComparison.OrdinalIgnoreCase) ||
            h.Symbol.NodeId.Contains("RepoApp", StringComparison.OrdinalIgnoreCase));

        // Caller lookup preserves heuristic/semantic confidence metadata
        var (roots, callers) = svc.FindCodeCallers("ExecuteCore", maxDepth: 2, limit: 20);
        Assert.NotEmpty(roots);
        Assert.NotEmpty(callers);
        Assert.All(callers, c => Assert.Contains(c.Confidence, new[] { CodeGraphConfidence.Heuristic, CodeGraphConfidence.Semantic }));

        // Edit 1 file and verify fast incremental delta only re-indexes that 1 file
        File.WriteAllText(coreServicePath, """
            namespace RepoCore;
            public interface ICoreRunner { void ExecuteCore(); }
            public sealed class CoreEngine : ICoreRunner
            {
                public void ExecuteCore() { }
                public void ExecuteDeltaAdded() { }
            }
            """);

        CodeGraphIndexStats deltaStats = svc.RefreshCodeGraphIncremental();
        Assert.True(deltaStats.Incremental);
        Assert.Equal(1, deltaStats.FilesReindexed);
        Assert.True(deltaStats.FilesUnchanged >= 269, $"Expected >= 269 unchanged files, got {deltaStats.FilesUnchanged}.");
    }

    // =========================================================================
    // 2. Pillar 23: PDF Markdown Conversion + RequiresImageInput Triage
    // =========================================================================

    [Fact]
    public async Task PdfPreviewAndFileTool_ConvertToMarkdown_AndFlagRequiresImageInputPages()
    {
        string cleanPdfPath = Path.Combine(_tempRoot, "clean_spec.pdf");
        string mixedPdfPath = Path.Combine(_tempRoot, "mixed_scan.pdf");

        File.WriteAllBytes(cleanPdfPath, BuildSyntheticPdf(
            [
                BuildTextPageStream("Glacier Architecture Specification", "This page contains pure vector text and technical table rows for low-token Markdown extraction.")
            ],
            imagePageIndexes: []));

        File.WriteAllBytes(mixedPdfPath, BuildSyntheticPdf(
            [
                BuildTextPageStream("Executive Summary", "Page one is clean searchable prose that converts directly into compact Markdown without vision tokens."),
                "q 400 0 0 300 50 400 cm /Im1 Do Q\n" // Scanned/image-only page 2!
            ],
            imagePageIndexes: [1]));

        // 1. GlacierDocTreePreviewService triage on clean text PDF
        var previewSvc = new GlacierDocTreePreviewService(_tempRoot, loadDefaultDocument: false);
        await previewSvc.LoadFileAsync(cleanPdfPath);
        Assert.False(previewSvc.ActiveDocument.IsBinary);
        Assert.False(previewSvc.ActiveDocument.RequiresImageInput);
        Assert.Empty(previewSvc.ActiveDocument.PagesRequiringImageInput);
        Assert.Contains("Glacier Architecture Specification", previewSvc.ActiveDocument.RawContent);

        // 2. GlacierDocTreePreviewService triage on mixed scanned PDF
        await previewSvc.LoadFileAsync(mixedPdfPath);
        Assert.False(previewSvc.ActiveDocument.IsBinary);
        Assert.True(previewSvc.ActiveDocument.RequiresImageInput);
        Assert.Equal([2], previewSvc.ActiveDocument.PagesRequiringImageInput);
        Assert.Contains("RequiresImageInput", previewSvc.ActiveDocument.RawContent);

        // 3. StudioFileToolExecutor zero-Python PDF read_file triage
        var (okClean, outClean) = await StudioFileToolExecutor.ExtractPdfTextBoundedAsync(cleanPdfPath, CancellationToken.None);
        Assert.True(okClean);
        Assert.Contains("RequiresImageInput=false", outClean);
        Assert.Contains("Glacier Architecture Specification", outClean);

        var (okMixed, outMixed) = await StudioFileToolExecutor.ExtractPdfTextBoundedAsync(mixedPdfPath, CancellationToken.None);
        Assert.True(okMixed);
        Assert.Contains("RequiresImageInput=true", outMixed);
        Assert.Contains("image_input_pages=[2]", outMixed);
    }

    // =========================================================================
    // 3. Pillars 25 & 26: Strict Schemas + adapter_id / repo_commit_sha Forwarding
    // =========================================================================

    [Fact]
    public async Task AgentEngine_ForwardsStrictSchemas_AdapterId_AndRepoCommitSha_OnOpenAiAndAnthropic()
    {
        string? capturedRequestBody = null;
        using var handler = new CapturingSseHandler(body => capturedRequestBody = body);
        using var httpClient = new HttpClient(handler);

        var state = CreateIsolatedState(_tempRoot);
        state.EndpointUrl = "http://127.0.0.1:8080/v1";
        state.SelectedModel = "qwen4-35b-a3b";
        state.StreamResponses = false;
        state.BypassIntentRouter = true;
        state.IsAgentMode = true;

        using var graph = new GlacierWorkspaceGraphService(_tempRoot, new WorkspaceRagOptions
        {
            EnableBackgroundBootstrap = false,
            EnableNpuEmbeddings = false
        });
        using var engine = new GlacierAgentEngine(
            httpClient,
            state,
            new GlacierConsoleService(),
            new GlacierDocTreePreviewService(_tempRoot, loadDefaultDocument: false),
            new GlacierMcpManager(),
            graph,
            enableRoutineRunner: false);

        var messages = new List<JsonObject>
        {
            new() { ["role"] = "user", ["content"] = "Return structured status." }
        };
        var tools = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Read a file",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string" }
                        },
                        ["required"] = new JsonArray { "path" }
                    }
                }
            }
        };

        // Default state: backwards-compatible (optional fields omitted!)
        JsonObject defaultPayload = engine.BuildChatCompletionPayload("qwen4-35b-a3b", messages, tools);
        Assert.Null(defaultPayload["response_format"]);
        Assert.Null(defaultPayload["adapter_id"]);
        Assert.Null(defaultPayload["repo_commit_sha"]);
        Assert.Null(defaultPayload["tools"]![0]!["function"]!["strict"]);

        // Configure Pillar 25 + Pillar 26 options on state
        state.ResponseFormatJson = """{"type":"json_schema","json_schema":{"name":"status_out","strict":true,"schema":{"type":"object","properties":{"ok":{"type":"boolean"}},"required":["ok"],"additionalProperties":false}}}""";
        state.StrictTools = true;
        state.AdapterId = "  glacier-studio-lora-r16  ";
        state.RepoCommitSha = "  a1b2c3d4e5f6  ";

        // 1. OpenAI / Glacier.Serve payload
        JsonObject openAiPayload = engine.BuildChatCompletionPayload("qwen4-35b-a3b", messages, tools);
        Assert.Equal("json_schema", openAiPayload["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal("glacier-studio-lora-r16", openAiPayload["adapter_id"]!.GetValue<string>());
        Assert.Equal("a1b2c3d4e5f6", openAiPayload["repo_commit_sha"]!.GetValue<string>());
        Assert.True(openAiPayload["tools"]![0]!["function"]!["strict"]!.GetValue<bool>());
        Assert.False(openAiPayload["tools"]![0]!["function"]!["parameters"]!["additionalProperties"]!.GetValue<bool>());

        // 2. Anthropic /v1/messages payload
        JsonObject anthropicPayload = engine.BuildAnthropicMessagesPayload("qwen4-35b-a3b", messages, tools);
        Assert.Equal("json_schema", anthropicPayload["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal("glacier-studio-lora-r16", anthropicPayload["adapter_id"]!.GetValue<string>());
        Assert.Equal("a1b2c3d4e5f6", anthropicPayload["repo_commit_sha"]!.GetValue<string>());
        Assert.True(anthropicPayload["tools"]![0]!["strict"]!.GetValue<bool>());
        Assert.False(anthropicPayload["tools"]![0]!["input_schema"]!["additionalProperties"]!.GetValue<bool>());

        // 3. End-to-end HTTP dispatch through ProcessUserMessageAsync verifies wire serialization
        await engine.ProcessUserMessageAsync("Emit status JSON.");
        Assert.False(string.IsNullOrWhiteSpace(capturedRequestBody));
        using JsonDocument wireDoc = JsonDocument.Parse(capturedRequestBody!);
        JsonElement root = wireDoc.RootElement;
        Assert.Equal("glacier-studio-lora-r16", root.GetProperty("adapter_id").GetString());
        Assert.Equal("a1b2c3d4e5f6", root.GetProperty("repo_commit_sha").GetString());
        Assert.Equal("json_schema", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.True(root.GetProperty("tools")[0].GetProperty("function").GetProperty("strict").GetBoolean());
    }

    // =========================================================================
    // 4. Pillar 23: Zero-Alloc OTLP Trace Exporter When Unset + Correlation When Active
    // =========================================================================

    [Fact]
    public void AgentEngine_OtlpExporter_IsNullAndZeroAllocWhenEnvUnset_AndEmitsCorrelatedSpansWhenListened()
    {
        string? prevEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        try
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", null);

            var state = CreateIsolatedState(_tempRoot);
            using var httpClient = new HttpClient();
            using var graph = new GlacierWorkspaceGraphService(_tempRoot, new WorkspaceRagOptions
            {
                EnableBackgroundBootstrap = false,
                EnableNpuEmbeddings = false
            });
            using var engine = new GlacierAgentEngine(
                httpClient,
                state,
                new GlacierConsoleService(),
                new GlacierDocTreePreviewService(_tempRoot, loadDefaultDocument: false),
                new GlacierMcpManager(),
                graph,
                enableRoutineRunner: false);

            Assert.Null(engine.OtlpExporter);

            // Warmup JIT
            _ = GlacierAgentEngine.StartStudioActivity("studio.agent.turn", "s1", "model-a");

            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++)
            {
                using Activity? act = GlacierAgentEngine.StartStudioActivity("studio.agent.turn", "s1", "model-a", "adapter-1", strictTools: true);
                Assert.Null(act);
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;
            Assert.Equal(0L, allocated);

            // When a listener is active, correlated parent/child spans and tags are emitted cleanly
            var captured = new System.Collections.Concurrent.ConcurrentQueue<Activity>();
            using var listener = new ActivityListener
            {
                ShouldListenTo = src => src.Name == "Glacier.Studio",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a =>
                {
                    if (string.Equals(a.GetTagItem("session.id") as string, "sess-42", StringComparison.Ordinal))
                    {
                        captured.Enqueue(a);
                    }
                }
            };
            ActivitySource.AddActivityListener(listener);

            using (Activity? turn = GlacierAgentEngine.StartStudioActivity("studio.agent.turn", "sess-42", "qwen4-35b"))
            {
                using Activity? llm = GlacierAgentEngine.StartStudioActivity("studio.llm.request", "sess-42", "qwen4-35b", "lora-repo", strictTools: true);
                Assert.NotNull(turn);
                Assert.NotNull(llm);
                Assert.Equal(turn!.TraceId, llm!.TraceId);
                Assert.Equal(turn.SpanId, llm.ParentSpanId);
            }

            Activity[] sess42Spans = captured.ToArray();
            Assert.Equal(2, sess42Spans.Length);
            Activity llmSpan = sess42Spans.Single(a => a.OperationName == "studio.llm.request");
            Assert.Equal("sess-42", llmSpan.GetTagItem("session.id"));
            Assert.Equal("lora-repo", llmSpan.GetTagItem("glacier.adapter_id"));
            Assert.Equal(true, llmSpan.GetTagItem("glacier.strict_tools"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT", prevEndpoint);
        }
    }

    private static GlacierStudioState CreateIsolatedState(string root)
    {
        return new GlacierStudioState(
            workspaceRoot: root,
            options: new StudioStateOptions(
                LoadPersistedSessions: false,
                LoadPreferences: false,
                IncludeWelcomeMessage: false,
                EnableRoutines: false,
                EnableMemory: false,
                EnableSkills: false,
                EnableDocPreview: false,
                EnableGraphBootstrap: false));
    }

    private sealed class CapturingSseHandler(Action<string> onBody) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : "";
            onBody(body);

            const string respJson = """{"id":"chatcmpl-1","object":"chat.completion","choices":[{"index":0,"message":{"role":"assistant","content":"{\"ok\":true}"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(respJson, Encoding.UTF8, "application/json")
            };
        }
    }

    private static string BuildTextPageStream(string heading, string paragraph)
    {
        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        return $"BT /F1 16 Tf 50 740 Td ({Esc(heading)}) Tj /F1 11 Tf 0 -24 Td ({Esc(paragraph)}) Tj ET\n";
    }

    private static byte[] BuildSyntheticPdf(IReadOnlyList<string> pageStreams, HashSet<int> imagePageIndexes)
    {
        var objects = new List<string>();
        int pageCount = pageStreams.Count;
        // 1 = Catalog, 2 = Pages, 3 = Font, 4 = Optional Image XObject, then pairs of (Page, Content)
        bool hasImage = imagePageIndexes.Count > 0;
        int firstPageObj = hasImage ? 5 : 4;

        var kids = new StringBuilder();
        for (int i = 0; i < pageCount; i++)
        {
            if (i > 0) kids.Append(' ');
            kids.Append($"{firstPageObj + i * 2} 0 R");
        }

        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        if (hasImage)
        {
            objects.Add("<< /Type /XObject /Subtype /Image /Width 800 /Height 600 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length 12 >>\nstream\n0123456789AB\nendstream");
        }

        for (int i = 0; i < pageCount; i++)
        {
            int contentObj = firstPageObj + i * 2 + 1;
            string xobj = imagePageIndexes.Contains(i) ? " /XObject << /Im1 4 0 R >>" : "";
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >>{xobj} >> /Contents {contentObj} 0 R >>");

            string stream = pageStreams[i];
            int byteLen = Encoding.ASCII.GetByteCount(stream);
            objects.Add($"<< /Length {byteLen} >>\nstream\n{stream}endstream");
        }

        using var ms = new MemoryStream();
        void WriteAscii(string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            ms.Write(b, 0, b.Length);
        }

        WriteAscii("%PDF-1.4\n");
        var offsets = new List<long> { 0 };
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            WriteAscii($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        long xrefOffset = ms.Position;
        WriteAscii($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }
        WriteAscii($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }
}
