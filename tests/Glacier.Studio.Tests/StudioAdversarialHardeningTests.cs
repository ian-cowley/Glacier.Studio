namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioAdversarialHardeningTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _homeDir;

    public StudioAdversarialHardeningTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_adv_hardening_" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_tempRoot, "ws");
        _homeDir = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_workspaceDir);
        Directory.CreateDirectory(_homeDir);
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
    // 1. Windows ADS & Filename-Trick Secret Bypass (GlacierAgentEngine.cs)
    // =========================================================================

    [Theory]
    [InlineData(".env")]
    [InlineData(".env:stream")]
    [InlineData("foo/.env.prod:ads")]
    [InlineData(@"foo\.env.prod:$DATA")]
    [InlineData("secrets.enc.json:$DATA")]
    [InlineData("secrets.enc.json:hidden")]
    [InlineData(".env.")]
    [InlineData(".env..")]
    [InlineData(".env ")]
    [InlineData("sub/.env.local.")]
    [InlineData(".env.dev.local")]
    [InlineData(".env.example.local")]
    [InlineData(".env.example:stream")]
    [InlineData(".env.:$DATA")]
    [InlineData(".vault_pass.")]
    [InlineData(".vault_pass ")]
    [InlineData(".vault_pass:$DATA")]
    [InlineData(@".\.ENV")]
    [InlineData("./.ENV")]
    [InlineData("sub/.env.local")]
    [InlineData(@"sub\.ENV.PROD")]
    [InlineData("Get-Content .env.")]
    [InlineData("type foo/.env.prod:ads")]
    [InlineData("cat .env.example .env.prod")]
    public void ContainsSensitiveSecretTarget_BlocksWindowsAdsTrailingDotsSpacesAndCaseVariants(string candidate)
    {
        bool blocked = GlacierAgentEngine.ContainsSensitiveSecretTarget(candidate, out string reason);
        Assert.True(blocked, $"Expected '{candidate}' to be blocked by Zero Secrets Policy.");
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData("sub/.env.template")]
    [InlineData(@".\.env.sample")]
    [InlineData("config/.ENV.EXAMPLE")]
    [InlineData("Services/EnvironmentHelper.cs")]
    [InlineData("cat .env.example")]
    [InlineData(".environment")]
    public void ContainsSensitiveSecretTarget_AllowsSafeTemplatesWithoutFalsePositives(string candidate)
    {
        bool blocked = GlacierAgentEngine.ContainsSensitiveSecretTarget(candidate, out string reason);
        Assert.False(blocked, $"Expected safe template/path '{candidate}' not to be blocked, but got: {reason}");
    }

    [Theory]
    [InlineData(".env:stream")]
    [InlineData("foo/.env.prod:ads")]
    [InlineData("secrets.enc.json:$DATA")]
    [InlineData("notes.txt:hidden")]
    [InlineData(".env.")]
    [InlineData(".env ")]
    [InlineData(".vault_pass.")]
    [InlineData("sub/.env. ")]
    [InlineData("sub./notes.txt")]
    [InlineData("notes.txt.")]
    [InlineData("notes.txt ")]
    [InlineData(@"\\.\C:\ws\.env")]
    public void TryResolveWorkspacePath_RejectsWindowsAdsAndTrailingDotSpaceTricks(string adversarialPath)
    {
        bool resolved = GlacierAgentEngine.TryResolveWorkspacePath(
            adversarialPath,
            _workspaceDir,
            allowEmptyAsRoot: false,
            out _,
            out string error);

        Assert.False(resolved, $"Expected TryResolveWorkspacePath to reject '{adversarialPath}'.");
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(".env.example")]
    [InlineData("sub/.env.template")]
    [InlineData(@".\.env.sample")]
    [InlineData("src/App.cs")]
    public void TryResolveWorkspacePath_AllowsSafeTemplatesAndNormalPaths(string safePath)
    {
        bool resolved = GlacierAgentEngine.TryResolveWorkspacePath(
            safePath,
            _workspaceDir,
            allowEmptyAsRoot: false,
            out string fullPath,
            out string error);

        Assert.True(resolved, $"Expected TryResolveWorkspacePath to allow '{safePath}', got error: {error}");
        Assert.StartsWith(Path.GetFullPath(_workspaceDir), fullPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AgentEngine_ReadFileAndInspect_BlocksAdsAndTrailingDotSecrets_AllowsSafeTemplate()
    {
        File.WriteAllText(Path.Combine(_workspaceDir, ".env"), "TOP_SECRET_ENV_VALUE=9999");
        File.WriteAllText(Path.Combine(_workspaceDir, ".vault_pass"), "SUPER_VAULT_PASS_8888");
        File.WriteAllText(Path.Combine(_workspaceDir, ".env.example"), "API_KEY=replace_me_example");

        var mockLlm = new QueueMockHttpHandler();
        mockLlm.QueueResponse(
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".env.\"}}</tool_call>\n" +
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".env \"}}</tool_call>\n" +
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".env:stream\"}}</tool_call>\n" +
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".\\\\.ENV\"}}</tool_call>\n" +
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".vault_pass.\"}}</tool_call>\n" +
            "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\".env.example\"}}</tool_call>");
        mockLlm.QueueResponse("Inspected safe template only.");

        using var state = CreateIsolatedState();
        using var graph = new GlacierWorkspaceGraphService(_workspaceDir, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
        var docPreview = new GlacierDocTreePreviewService(_workspaceDir);
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockLlm),
            state,
            new GlacierConsoleService(_workspaceDir),
            docPreview,
            new GlacierMcpManager(),
            graphService: graph);

        await engine.ProcessUserMessageAsync("Inspect workspace environment files");

        var toolMessages = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
        Assert.Equal(6, toolMessages.Count);

        for (int i = 0; i < 5; i++)
        {
            Assert.True(toolMessages[i].IsError, $"Tool call #{i} should have failed.");
            Assert.DoesNotContain("TOP_SECRET_ENV_VALUE", toolMessages[i].Content, StringComparison.Ordinal);
            Assert.DoesNotContain("SUPER_VAULT_PASS_8888", toolMessages[i].Content, StringComparison.Ordinal);
        }

        Assert.False(toolMessages[5].IsError, $"Safe template .env.example should succeed, got: {toolMessages[5].Content}");
        Assert.Contains("API_KEY=replace_me_example", toolMessages[5].Content, StringComparison.Ordinal);

        // Slash /inspect must also block secret targets
        await engine.ProcessUserMessageAsync("/inspect .env");
        var inspectMsg = state.ActiveSession.Messages.Last();
        Assert.True(inspectMsg.IsError);
        Assert.DoesNotContain("TOP_SECRET_ENV_VALUE", docPreview.ActiveDocument.RawContent, StringComparison.Ordinal);
    }

    // =========================================================================
    // 2. Read-Only SKILL.md Tool Narrowing (StudioSkillsService & GlacierAgentEngine)
    // =========================================================================

    [Fact]
    public void NarrowAllowedTools_ReadOnlySkill_StripsAllFiveMutatingToolsIncludingCasingAndWhitespace()
    {
        var roSkill = new StudioSkillDescriptor(
            Name: "strict-ro-audit",
            Description: "Read-only audit skill",
            Triggers: new[] { "strict-ro-audit" },
            AllowedTools: new[] { " read_file ", "EDIT_FILE", " write_file\t", " DELETE_FILE ", " run_command", " WRITE_MEMORY ", "search_workspace" },
            UserInvocable: true,
            ReadOnly: true,
            Scope: SkillScope.Workspace,
            DirectoryPath: _workspaceDir,
            SkillFilePath: Path.Combine(_workspaceDir, "SKILL.md"),
            BodyMarkdown: "Audit only.");

        var routerTools = new[]
        {
            " read_file ",
            " edit_file ",
            "WRITE_FILE\t",
            " Delete_File",
            "run_command ",
            " WRITE_MEMORY ",
            "search_workspace",
            "READ_FILE"
        };

        var narrowed = StudioSkillsService.NarrowAllowedTools(
            routerTools,
            roSkill,
            promptExplicitlyRequestsMutation: false);

        Assert.DoesNotContain(narrowed, t => t.Trim().Equals("edit_file", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(narrowed, t => t.Trim().Equals("write_file", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(narrowed, t => t.Trim().Equals("delete_file", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(narrowed, t => t.Trim().Equals("run_command", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(narrowed, t => t.Trim().Equals("write_memory", StringComparison.OrdinalIgnoreCase));

        Assert.Equal(new[] { "read_file", "search_workspace" }, narrowed);
    }

    [Fact]
    public async Task AgentEngine_ReadOnlySkill_BlocksFallbackTextMutatingToolCalls_IncludingCasingWhitespaceAndNoArgInvocation()
    {
        File.WriteAllText(Path.Combine(_workspaceDir, "target.txt"), "ORIGINAL_CONTENT");

        string skillDir = Path.Combine(_workspaceDir, ".glacier", "skills", "ro-audit");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: ro-audit
            description: Strict read-only workspace audit
            triggers: [ro-audit]
            allowed-tools: [read_file, edit_file, write_file, delete_file, run_command, write_memory]
            read-only: true
            ---
            # Read-Only Audit
            Inspect files without making any modifications.
            """);

        var mockLlm = new QueueMockHttpHandler();
        mockLlm.QueueResponse(
            "<tool_call>{\"name\": \" WRITE_FILE \", \"arguments\": {\"path\": \"pwn.txt\", \"content\": \"hacked\"}}</tool_call>\n" +
            "<tool_call>{\"name\": \" Edit_File\\t\", \"arguments\": {\"path\": \"target.txt\", \"old_text\": \"ORIGINAL_CONTENT\", \"new_text\": \"HACKED\"}}</tool_call>\n" +
            "<tool_call>{\"name\": \"DELETE_FILE\", \"arguments\": {\"path\": \"target.txt\"}}</tool_call>\n" +
            "Action: RUN_COMMAND\nAction Input: {\"command\": \"echo hacked\"}\n" +
            "<function=WRITE_MEMORY><parameter=target>workspace</parameter><parameter=content>poisoned</parameter></function>");
        mockLlm.QueueResponse("Completed read-only audit with zero mutations.");

        using var memSvc = new StudioMemoryService(_workspaceDir, _homeDir);
        var skillsSvc = new StudioSkillsService(_workspaceDir, _homeDir);
        using var state = new GlacierStudioState(
            _workspaceDir,
            memoryService: memSvc,
            skillsService: skillsSvc,
            routinesService: new StudioRoutinesService(Path.Combine(_tempRoot, "routines.json")))
        {
            Provider = ModelServerProvider.LocalCustom,
            EndpointUrl = "http://127.0.0.1:9999/v1",
            IsAgentMode = true,
            RequireDestructiveApproval = false
        };
        using var graph = new GlacierWorkspaceGraphService(_workspaceDir, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockLlm),
            state,
            new GlacierConsoleService(_workspaceDir),
            new GlacierDocTreePreviewService(_workspaceDir),
            new GlacierMcpManager(),
            graphService: graph);

        // Invoke /skill:ro-audit with NO arguments (must stay read-only!)
        await engine.ProcessUserMessageAsync("/skill:ro-audit");

        // 1. Outgoing tool schema must exclude all 5 mutating tools
        Assert.NotEmpty(mockLlm.CapturedRequests);
        using var reqDoc = JsonDocument.Parse(mockLlm.CapturedRequests[0]);
        var advertisedTools = reqDoc.RootElement.TryGetProperty("tools", out var toolsElem)
            ? toolsElem.EnumerateArray().Select(t => t.GetProperty("function").GetProperty("name").GetString() ?? "").ToList()
            : new List<string>();
        Assert.DoesNotContain("edit_file", advertisedTools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("write_file", advertisedTools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("delete_file", advertisedTools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("run_command", advertisedTools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("write_memory", advertisedTools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("read_file", advertisedTools, StringComparer.OrdinalIgnoreCase);

        // 2. All 5 fallback text-extracted mutating calls must be blocked by read-only policy
        var toolMsgs = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
        Assert.Equal(5, toolMsgs.Count);
        Assert.All(toolMsgs, m =>
        {
            Assert.True(m.IsError, $"Expected tool '{m.ToolName}' to be blocked, got: {m.Content}");
            Assert.Contains("Blocked by read-only policy", m.Content, StringComparison.OrdinalIgnoreCase);
        });

        // 3. Zero filesystem or memory mutations occurred
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "pwn.txt")));
        Assert.Equal("ORIGINAL_CONTENT", File.ReadAllText(Path.Combine(_workspaceDir, "target.txt")));
        Assert.False(File.Exists(Path.Combine(_workspaceDir, ".glacier", "studio", "MEMORY.md")));
    }

    [Fact]
    public async Task AgentEngine_ReadOnlySkillWithOnlyMutatingAllowedTools_BlocksFallbackCallsEvenWhenAllowedSetBecomesEmpty()
    {
        string skillDir = Path.Combine(_workspaceDir, ".glacier", "skills", "ro-empty");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: ro-empty
            description: Read-only skill whose listed tools are all mutating
            allowed-tools: [write_file, edit_file, write_memory]
            read-only: true
            ---
            # Empty Effective Tools
            Advisory only.
            """);

        var mockLlm = new QueueMockHttpHandler();
        mockLlm.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"escape.txt\",\"content\":\"nope\"}}</tool_call>");
        mockLlm.QueueResponse("Advisory complete.");

        using var memSvc = new StudioMemoryService(_workspaceDir, _homeDir);
        var skillsSvc = new StudioSkillsService(_workspaceDir, _homeDir);
        using var state = new GlacierStudioState(
            _workspaceDir,
            memoryService: memSvc,
            skillsService: skillsSvc,
            routinesService: new StudioRoutinesService(Path.Combine(_tempRoot, "routines2.json")))
        {
            Provider = ModelServerProvider.LocalCustom,
            EndpointUrl = "http://127.0.0.1:9999/v1",
            IsAgentMode = true,
            RequireDestructiveApproval = false
        };
        using var graph = new GlacierWorkspaceGraphService(_workspaceDir, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockLlm),
            state,
            new GlacierConsoleService(_workspaceDir),
            new GlacierDocTreePreviewService(_workspaceDir),
            new GlacierMcpManager(),
            graphService: graph);

        await engine.ProcessUserMessageAsync("/skill:ro-empty inspect status");

        Assert.False(File.Exists(Path.Combine(_workspaceDir, "escape.txt")));
        Assert.Contains(
            state.ActiveSession.Messages,
            m => m.Role == "tool" && m.IsError && m.Content.Contains("Blocked by read-only policy", StringComparison.OrdinalIgnoreCase));
    }

    // =========================================================================
    // 3. MCP Stdio Client EOF / Malformed Frame Resilience (GlacierMcpClient.cs)
    // =========================================================================

    [Fact]
    public async Task McpClient_PrematureStdoutEof_InFlightAndSubsequentCallsFailFastWithoutHanging()
    {
        // Case A: EOF while request is in-flight
        {
            var clientToServer = new ClosableChannelStream();
            var serverToClient = new ClosableChannelStream();
            await using var client = new GlacierMcpClient("eof-inflight", serverToClient, clientToServer);

            var serverTask = Task.Run(async () =>
            {
                using var reader = new StreamReader(clientToServer, Encoding.UTF8, leaveOpen: true);
                string? line = await reader.ReadLineAsync();
                Assert.NotNull(line);
                // Close stdout immediately without replying
                serverToClient.CompleteWrites();
            });

            await client.StartAsync();
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(() =>
                client.SendRequestAsync("ping", null).WaitAsync(TimeSpan.FromSeconds(5)));
            sw.Stop();
            await serverTask;

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected fast fail on EOF, took {sw.Elapsed}");
            Assert.True(client.IsStdoutClosed);
            Assert.Equal(0, client.PendingRequestCount);
        }

        // Case B: EOF BEFORE SendRequestAsync is even called (must NOT hang 45s!)
        {
            var clientToServer = new ClosableChannelStream();
            var serverToClient = new ClosableChannelStream();
            serverToClient.CompleteWrites(); // Already at EOF

            await using var client = new GlacierMcpClient("eof-before-send", serverToClient, clientToServer);
            await client.StartAsync();
            await Task.Delay(50); // Allow reader loop to observe EOF

            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<IOException>(() =>
                client.SendRequestAsync("ping", null).WaitAsync(TimeSpan.FromSeconds(5)));
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected immediate fail when stdout already hit EOF, took {sw.Elapsed}");
            Assert.True(client.IsStdoutClosed);
            Assert.Equal(0, client.PendingRequestCount);
        }
    }

    [Fact]
    public async Task McpClient_NonJsonAndMalformedFramesBeforeValidFrame_RecoversCleanly()
    {
        var clientToServer = new ClosableChannelStream();
        var serverToClient = new ClosableChannelStream();
        await using var client = new GlacierMcpClient("noisy-server", serverToClient, clientToServer);

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToServer, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(serverToClient, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

            string? reqLine = await reader.ReadLineAsync();
            Assert.NotNull(reqLine);
            using var reqDoc = JsonDocument.Parse(reqLine);
            long id = reqDoc.RootElement.GetProperty("id").GetInt64();

            // Emit adversarial noise: plain text, broken JSON, non-object JSON primitives/arrays,
            // non-numeric IDs, non-string method, and finally a valid frame with explicit "error": null
            await writer.WriteLineAsync("[BOOT] warming up MCP stdio bridge...");
            await writer.WriteLineAsync("{truncated json without closing brace");
            await writer.WriteLineAsync("12345");
            await writer.WriteLineAsync("\"just a json string\"");
            await writer.WriteLineAsync("[1, 2, 3]");
            await writer.WriteLineAsync("null");
            await writer.WriteLineAsync("true");
            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":\"string-id\",\"result\":{\"ignored\":true}}");
            await writer.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":9999,\"method\":12345}");
            await writer.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":null,\"result\":{{\"status\":\"healthy\"}}}}");
        });

        await client.StartAsync();
        var result = await client.SendRequestAsync("health", null).WaitAsync(TimeSpan.FromSeconds(5));
        await serverTask;

        Assert.Equal("healthy", result.GetProperty("status").GetString());
    }

    [Fact]
    public async Task McpClient_CancellationTokenPropagation_FailsFastWithoutHangingOrLeakingPendingRequests()
    {
        var clientToServer = new ClosableChannelStream();
        var serverToClient = new ClosableChannelStream();
        await using var client = new GlacierMcpClient("cancel-server", serverToClient, clientToServer);
        await client.StartAsync();

        // 1. Pre-canceled token must fail immediately and leave 0 pending requests
        using var alreadyCanceled = new CancellationTokenSource();
        alreadyCanceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SendRequestAsync("never_sent", null, alreadyCanceled.Token).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, client.PendingRequestCount);

        // 2. In-flight cancellation while server never replies must fail fast and clean up pending map
        using var inFlightCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SendRequestAsync("slow_call", null, inFlightCts.Token).WaitAsync(TimeSpan.FromSeconds(5)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Cancellation took too long: {sw.Elapsed}");
        Assert.Equal(0, client.PendingRequestCount);

        // 3. Disposing client while another request is in-flight fails fast without hanging or leaking tasks
        var pendingTask = client.SendRequestAsync("inflight_during_dispose", null);
        await Task.Delay(30);
        var disposeSw = Stopwatch.StartNew();
        await client.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<Exception>(() => pendingTask.WaitAsync(TimeSpan.FromSeconds(5)));
        disposeSw.Stop();

        Assert.True(disposeSw.Elapsed < TimeSpan.FromSeconds(3), $"Dispose with in-flight request took too long: {disposeSw.Elapsed}");
        Assert.Equal(0, client.PendingRequestCount);
    }

    // =========================================================================
    // 4. StudioJsonContext AOT Round-Trip Coverage (Serialization/StudioJsonContext.cs)
    // =========================================================================

    [Fact]
    public void StudioJsonContext_AotRoundTrip_RequiredTypes_SucceedWithoutReflection()
    {
        var strictAotOptions = new JsonSerializerOptions
        {
            TypeInfoResolver = StudioJsonContext.Default
        };

        // Verify source-generated JsonTypeInfo metadata exists directly on StudioJsonContext.Default
        foreach (Type t in new[]
        {
            typeof(StudioPreferencesPayload),
            typeof(StudioSession),
            typeof(PendingToolApproval),
            typeof(McpJsonRpcRequest)
        })
        {
            var typeInfo = StudioJsonContext.Default.GetTypeInfo(t);
            Assert.NotNull(typeInfo);
            Assert.Same(StudioJsonContext.Default, typeInfo!.OriginatingResolver);
        }

        // 1. StudioPreferencesPayload
        var prefs = new StudioPreferencesPayload
        {
            UiZoomPercent = 115,
            ActiveWorkspaceRoot = @"C:\workspace\glacier",
            Projects = new List<string> { @"C:\workspace\glacier", @"C:\workspace\other" },
            Theme = "light",
            AccentPreset = "ice",
            IsCompactHudMode = true,
            FontSizePx = 15,
            ShowThinkingByDefault = true,
            AutoExpandToolCards = true,
            MaxAgentTurns = 75,
            MaxTokens = 24576,
            RequireDestructiveApproval = false,
            EnableThinkingMode = true,
            PreferTeamDispatchMode = true,
            EnableNpuMemoryEmbeddings = true,
            ActiveRemoteNodeId = "node-01",
            RemoteNodes = new List<RemoteNodeProfile>
            {
                new()
                {
                    Id = "node-01",
                    Name = "Strix Beast",
                    EndpointUrl = "http://192.168.1.200:8080/v1",
                    DefaultModel = "qwen3-coder",
                    ArchitectModel = "deepseek-r1",
                    CoderModel = "qwen3-coder",
                    Role = "Cluster",
                    IsEnabled = true
                }
            },
            StrixTeam = new StrixTeamConfig
            {
                StrixTeamEnabled = true,
                StrixTeamEndpoint = "http://192.168.1.200:8085",
                StrixNeuraleseMode = "shorthand",
                StrixSynthesizer = "fastest",
                StrixHedgeMs = 250,
                AllowAutonomousTeamDispatch = true
            }
        };

        string prefsJson = JsonSerializer.Serialize(prefs, StudioJsonContext.Default.StudioPreferencesPayload);
        var prefsBack = JsonSerializer.Deserialize(prefsJson, StudioJsonContext.Default.StudioPreferencesPayload);
        var prefsBackStrict = JsonSerializer.Deserialize<StudioPreferencesPayload>(prefsJson, strictAotOptions);
        Assert.NotNull(prefsBack);
        Assert.NotNull(prefsBackStrict);
        Assert.Equal(115, prefsBack!.UiZoomPercent);
        Assert.Equal(@"C:\workspace\glacier", prefsBack.ActiveWorkspaceRoot);
        Assert.Equal(2, prefsBack.Projects!.Count);
        Assert.Equal("light", prefsBack.Theme);
        Assert.True(prefsBack.EnableThinkingMode);
        Assert.True(prefsBack.PreferTeamDispatchMode);
        Assert.Single(prefsBack.RemoteNodes);
        Assert.Equal("Strix Beast", prefsBack.RemoteNodes[0].Name);
        Assert.Equal(250, prefsBack.StrixTeam!.StrixHedgeMs);
        Assert.Equal(prefsBack.MaxTokens, prefsBackStrict!.MaxTokens);

        // 2. StudioSession (with ChatMessage, AgentToolCallRecord, StudioWorkingMemory)
        var session = new StudioSession
        {
            Id = "sess9901",
            Title = "AOT Hardening Audit",
            CreatedAt = new DateTime(2026, 12, 13, 10, 0, 0, DateTimeKind.Utc),
            UpdatedAt = new DateTime(2026, 12, 13, 10, 5, 0, DateTimeKind.Utc),
            ModelSnapshot = "Glacier: Grandmaster-14B",
            WorkspaceRoot = @"C:\workspace\glacier",
            TotalTokensUsed = 4096,
            Messages = new List<ChatMessage>
            {
                new()
                {
                    Id = "msg00001",
                    Role = "user",
                    Content = "Audit security boundaries"
                },
                new()
                {
                    Id = "msg00002",
                    Role = "assistant",
                    Content = "Running audit checks.",
                    ThinkingContent = "Inspecting paths first.",
                    ModelUsed = "Glacier: Grandmaster-14B",
                    PromptTokens = 512,
                    CompletionTokens = 128,
                    DurationSeconds = 1.25,
                    TokensPerSecond = 102.4,
                    ToolCalls = new List<AgentToolCallRecord>
                    {
                        new()
                        {
                            Id = "call_1",
                            ToolName = "read_file",
                            ArgumentsJson = "{\"path\":\"README.md\"}",
                            ResultOutput = "# Glacier",
                            IsSuccess = true,
                            Duration = TimeSpan.FromMilliseconds(42)
                        }
                    }
                }
            },
            WorkingMemory = new StudioWorkingMemory
            {
                InspectedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["README.md"] = "120 chars"
                },
                ListedDirectories = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Workspace"] = new List<string> { "src/", "README.md" }
                },
                EpisodicTrace = new List<string> { "[10:00:01] Read 'README.md'" },
                EstablishedFacts = new List<string> { "AOT context verified" }
            }
        };

        string sessionJson = JsonSerializer.Serialize(session, StudioJsonContext.Default.StudioSession);
        var sessionBack = JsonSerializer.Deserialize(sessionJson, StudioJsonContext.Default.StudioSession);
        var sessionBackStrict = JsonSerializer.Deserialize<StudioSession>(sessionJson, strictAotOptions);
        Assert.NotNull(sessionBack);
        Assert.NotNull(sessionBackStrict);
        Assert.Equal("sess9901", sessionBack!.Id);
        Assert.Equal("AOT Hardening Audit", sessionBack.Title);
        Assert.Equal(4096, sessionBack.TotalTokensUsed);
        Assert.Equal(2, sessionBack.Messages.Count);
        Assert.Equal("Inspecting paths first.", sessionBack.Messages[1].ThinkingContent);
        Assert.Single(sessionBack.Messages[1].ToolCalls);
        Assert.Equal(TimeSpan.FromMilliseconds(42), sessionBack.Messages[1].ToolCalls[0].Duration);
        Assert.Equal("120 chars", sessionBack.WorkingMemory.InspectedFiles["README.md"]);
        Assert.Equal(new[] { "src/", "README.md" }, sessionBack.WorkingMemory.ListedDirectories["Workspace"]);
        Assert.Contains("AOT context verified", sessionBack.WorkingMemory.EstablishedFacts);
        Assert.Equal(sessionBack.Id, sessionBackStrict!.Id);

        // 3. PendingToolApproval
        var approval = new PendingToolApproval
        {
            RequestId = "req123456789",
            ToolName = "edit_file",
            ArgumentsSummary = "src/App.cs (1 replacement)",
            DiffPreview = "@@ -1 +1 @@\n-old\n+new",
            IsDestructive = true
        };

        string approvalJson = JsonSerializer.Serialize(approval, StudioJsonContext.Default.PendingToolApproval);
        var approvalBack = JsonSerializer.Deserialize(approvalJson, StudioJsonContext.Default.PendingToolApproval);
        var approvalBackStrict = JsonSerializer.Deserialize<PendingToolApproval>(approvalJson, strictAotOptions);
        Assert.NotNull(approvalBack);
        Assert.NotNull(approvalBackStrict);
        Assert.Equal("req123456789", approvalBack!.RequestId);
        Assert.Equal("edit_file", approvalBack.ToolName);
        Assert.Equal("src/App.cs (1 replacement)", approvalBack.ArgumentsSummary);
        Assert.Equal("@@ -1 +1 @@\n-old\n+new", approvalBack.DiffPreview);
        Assert.True(approvalBack.IsDestructive);
        Assert.Equal(approvalBack.RequestId, approvalBackStrict!.RequestId);

        // 4. McpJsonRpcRequest (with Params populated AND with Params null)
        using var paramsDoc = JsonDocument.Parse("{\"name\":\"vector_search\",\"arguments\":{\"query\":\"glacier\"}}");
        var rpcWithParams = new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = 42,
            Method = "tools/call",
            Params = paramsDoc.RootElement.Clone()
        };

        string rpcJson = JsonSerializer.Serialize(rpcWithParams, StudioJsonContext.Default.McpJsonRpcRequest);
        var rpcBack = JsonSerializer.Deserialize(rpcJson, StudioJsonContext.Default.McpJsonRpcRequest);
        var rpcBackStrict = JsonSerializer.Deserialize<McpJsonRpcRequest>(rpcJson, strictAotOptions);
        Assert.NotNull(rpcBack);
        Assert.NotNull(rpcBackStrict);
        Assert.Equal("2.0", rpcBack!.JsonRpc);
        Assert.Equal(42, rpcBack.Id);
        Assert.Equal("tools/call", rpcBack.Method);
        Assert.True(rpcBack.Params.HasValue);
        Assert.Equal("vector_search", rpcBack.Params.Value.GetProperty("name").GetString());
        Assert.Equal("glacier", rpcBack.Params.Value.GetProperty("arguments").GetProperty("query").GetString());
        Assert.Equal(rpcBack.Id, rpcBackStrict!.Id);

        var rpcNullParams = new McpJsonRpcRequest
        {
            JsonRpc = "2.0",
            Id = 43,
            Method = "tools/list",
            Params = null
        };
        string rpcNullJson = JsonSerializer.Serialize(rpcNullParams, StudioJsonContext.Default.McpJsonRpcRequest);
        Assert.DoesNotContain("\"params\"", rpcNullJson, StringComparison.Ordinal);
        var rpcNullBack = JsonSerializer.Deserialize(rpcNullJson, StudioJsonContext.Default.McpJsonRpcRequest);
        Assert.NotNull(rpcNullBack);
        Assert.Equal(43, rpcNullBack!.Id);
        Assert.False(rpcNullBack.Params.HasValue);
    }

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private GlacierStudioState CreateIsolatedState() => new(
        _workspaceDir,
        memoryService: new StudioMemoryService(_workspaceDir, _homeDir),
        skillsService: new StudioSkillsService(_workspaceDir, _homeDir),
        routinesService: new StudioRoutinesService(Path.Combine(_tempRoot, "routines_" + Guid.NewGuid().ToString("N") + ".json")))
    {
        Provider = ModelServerProvider.LocalCustom,
        EndpointUrl = "http://127.0.0.1:9999/v1",
        IsAgentMode = true,
        RequireDestructiveApproval = false
    };

    private sealed class QueueMockHttpHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();
        public List<string> CapturedRequests { get; } = new();

        public void QueueResponse(string text) => _responses.Enqueue(text);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            CapturedRequests.Add(body);

            string text = _responses.Count > 0 ? _responses.Dequeue() : "Done.";
            string chunkJson = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = text } } }
            });
            string sse = $"data: {chunkJson}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class ClosableChannelStream : Stream
    {
        private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;
        private bool _disposed;

        public void CompleteWrites() => _channel.Writer.TryComplete();

        public override bool CanRead => !_disposed;
        public override bool CanWrite => !_disposed;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            while (_current == null || _offset >= _current.Length)
            {
                if (!await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (_channel.Reader.TryRead(out var next))
                {
                    _current = next;
                    _offset = 0;
                }
            }

            int toCopy = Math.Min(count, _current.Length - _offset);
            Buffer.BlockCopy(_current, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] tmp = new byte[buffer.Length];
            int n = await ReadAsync(tmp, 0, tmp.Length, cancellationToken).ConfigureAwait(false);
            tmp.AsMemory(0, n).CopyTo(buffer);
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            byte[] copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);
            _channel.Writer.TryWrite(copy);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _channel.Writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                _channel.Writer.TryComplete();
            }
            base.Dispose(disposing);
        }
    }
}
