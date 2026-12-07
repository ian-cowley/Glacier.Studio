namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public class GlacierStudioStateTests
{
    private static GlacierStudioState CreateIsolatedState()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "glacier_test_state_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        return new GlacierStudioState(tempDir);
    }

    [Fact]
    public void StudioState_Initialization_HasDefaultActiveSessionAndIdleStatus()
    {
        var state = CreateIsolatedState();

        Assert.NotNull(state.ActiveSession);
        Assert.Single(state.Sessions);
        Assert.Equal(AgentExecutionStatus.Idle, state.ExecutionStatus);
        Assert.Equal("Ready", state.StatusText);
        Assert.False(state.IsExecutingTurn);
    }

    [Fact]
    public void StudioState_CreateAndSwitchSession_UpdatesActiveSession()
    {
        var state = CreateIsolatedState();
        var initialSession = state.ActiveSession;

        state.CreateNewSession();

        Assert.Equal(2, state.Sessions.Count);
        Assert.NotEqual(initialSession.Id, state.ActiveSession.Id);

        // Switch back to initial session
        state.SwitchSession(initialSession.Id);
        Assert.Equal(initialSession.Id, state.ActiveSession.Id);
    }

    [Fact]
    public void StudioState_DeleteSession_RemovesSessionAndMaintainsValidActive()
    {
        var state = CreateIsolatedState();
        state.CreateNewSession();
        var sessionToDelete = state.ActiveSession;

        Assert.Equal(2, state.Sessions.Count);

        state.DeleteSession(sessionToDelete.Id);

        Assert.Single(state.Sessions);
        Assert.NotEqual(sessionToDelete.Id, state.ActiveSession.Id);
    }

    [Fact]
    public void StudioState_NotifyStateChanged_FiresEvent()
    {
        var state = CreateIsolatedState();
        int eventFiredCount = 0;

        state.OnStateChanged += () => eventFiredCount++;

        state.StatusText = "Working...";
        state.NotifyStateChanged();

        state.ExecutionStatus = AgentExecutionStatus.Thinking;
        state.NotifyStateChanged();

        Assert.Equal(2, eventFiredCount);
    }

    [Fact]
    public void RuntimeLauncher_ResolveSleepBaseUrl_StripsV1SuffixOrFallsBackToPort()
    {
        Assert.Equal("http://127.0.0.1:8080", GlacierRuntimeLauncherService.ResolveSleepBaseUrl("http://127.0.0.1:8080/v1/", 5055));
        Assert.Equal("http://127.0.0.1:5055", GlacierRuntimeLauncherService.ResolveSleepBaseUrl("", 5055));
    }

    [Fact]
    public void RuntimeLauncher_ApplySleepStatusJson_UpdatesTelemetryFields()
    {
        var state = CreateIsolatedState();
        var console = new GlacierConsoleService();
        using var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: Path.GetTempPath(),
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);

        launcher.ApplySleepStatusJson("""
            {"enabled":true,"state":"Idle","completed_cycles":3,"total_dreams_consolidated":12,"pending_dreams":2}
            """);

        Assert.True(launcher.SleepEnabled);
        Assert.Equal("Idle", launcher.SleepState);
        Assert.Equal(3, launcher.SleepCompletedCycles);
        Assert.Equal(12, launcher.SleepTotalDreamsConsolidated);
        Assert.Equal(2, launcher.SleepPendingDreams);
        Assert.Contains("Cycles: 3", launcher.SleepStatusDetail);
    }

    [Fact]
    public void RuntimeLauncher_BuildInferenceServeArguments_AppendsSleepFlagsWhenEnabled()
    {
        string baseArgs = GlacierRuntimeLauncherService.BuildInferenceServeArguments(
            "model.gguf", 5055, "auto", "baremetal", 8192);
        Assert.DoesNotContain("--sleep-memory", baseArgs);

        string sleepArgs = GlacierRuntimeLauncherService.BuildInferenceServeArguments(
            "model.gguf", 5055, "auto", "baremetal", 8192,
            splitArg: " --split auto",
            enableSleepMemory: true,
            sleepCheckpointPath: @"C:\models\sleep.gmoe");
        Assert.Contains("--split auto --sleep-memory --sleep-checkpoint \"C:\\models\\sleep.gmoe\"", sleepArgs);
    }

    [Fact]
    public void MarkdownRendererAndDocPreview_SanitizeDangerousUrls_AndRejectPathTraversal()
    {
        string md = "[xss](javascript:alert(1)) ![bad](data:text/html,<svg>) [ok](https://example.com)";
        string rendered = GlacierMarkdownRenderer.Render(md);
        Assert.DoesNotContain("javascript:", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"https://example.com\"", rendered);

        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_doc_sec_" + Guid.NewGuid().ToString("N"));
        string outsideFile = Path.Combine(Path.GetTempPath(), $"glacier_outside_{Guid.NewGuid():N}.md");
        Directory.CreateDirectory(tempRoot);
        File.WriteAllText(outsideFile, "# Secret Outside Workspace");
        try
        {
            var preview = new GlacierDocTreePreviewService(tempRoot);
            string relEscape = Path.GetRelativePath(tempRoot, outsideFile);
            preview.LoadFile(relEscape);
            Assert.Equal("Access Denied", preview.ActiveDocument.Title);
            Assert.DoesNotContain("Secret Outside Workspace", preview.ActiveDocument.RawContent);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
            try { File.Delete(outsideFile); } catch { }
        }
    }

    [Fact]
    public void RuntimeLauncher_GetDistributedCsprojPath_TargetsGlacierCluster()
    {
        var state = CreateIsolatedState();
        var console = new GlacierConsoleService();
        using var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: Path.GetTempPath(),
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);

        string distPath = launcher.GetDistributedCsprojPath();
        Assert.Equal(launcher.GetClusterCsprojPath(), distPath);
        Assert.EndsWith(Path.Combine("Glacier.Cluster", "src", "Glacier.Cluster", "Glacier.Cluster.csproj"), distPath);
    }

    [Fact]
    public async Task RuntimeLauncher_ProbeDistributedServerAsync_ProbesHttpEvenWhenStandaloneCliAbsent()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_cluster_probe_").FullName;
        try
        {
            using var handler = new StubClusterHttpHandler((req, _) =>
            {
                string path = req.RequestUri?.AbsolutePath ?? "";
                if (path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"data":[{"id":"qwen-cluster-14b"}]}""", Encoding.UTF8, "application/json")
                    });
                }
                if (path.EndsWith("/v1/cluster/status", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"stages":[{"stage_index":0,"role":"coordinator","endpoint":"127.0.0.1:8080","start_layer":0,"end_layer":19,"layer_count":20,"device_name":"RTX 4060"}]}""", Encoding.UTF8, "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });
            using var http = new HttpClient(handler);

            var state = CreateIsolatedState();
            var console = new GlacierConsoleService();
            using var launcher = new GlacierRuntimeLauncherService(
                state,
                console,
                workspaceRoot: tempWs,
                probeClient: http,
                startBackgroundProber: false,
                autoDiscover: false,
                autoProbe: false);

            Assert.False(launcher.IsDistributedProjectPresent);
            bool online = await launcher.ProbeDistributedServerAsync();

            Assert.True(online);
            Assert.Equal(RuntimeHealthState.Online, launcher.DistributedState);
            Assert.Equal("qwen-cluster-14b", launcher.DistributedActiveModel);
            Assert.Single(launcher.DistributedClusterStages);
            Assert.Equal("RTX 4060", launcher.DistributedClusterStages[0].DeviceName);
        }
        finally
        {
            if (Directory.Exists(tempWs)) Directory.Delete(tempWs, recursive: true);
        }
    }

    [Fact]
    public async Task RuntimeLauncher_StartDistributedServerAsync_WorkerWithoutCli_FailsCleanlyOffline()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_cluster_worker_").FullName;
        try
        {
            var state = CreateIsolatedState();
            var console = new GlacierConsoleService();
            using var launcher = new GlacierRuntimeLauncherService(
                state,
                console,
                workspaceRoot: tempWs,
                startBackgroundProber: false,
                autoDiscover: false,
                autoProbe: false);

            launcher.DistributedRole = "worker";
            bool started = await launcher.StartDistributedServerAsync();

            Assert.False(started);
            Assert.Equal(RuntimeHealthState.Offline, launcher.DistributedState);
            Assert.Contains("Glacier.Cluster", launcher.DistributedStatusDetail);
        }
        finally
        {
            if (Directory.Exists(tempWs)) Directory.Delete(tempWs, recursive: true);
        }
    }

    [Fact]
    public async Task StudioState_SgJsonAndEncryptedSecrets_RoundtripAndNeverStorePlaintext()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_studio_sec_" + Guid.NewGuid().ToString("N"));
        string keyFile = Path.Combine(tempRoot, "local.key");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var state = new GlacierStudioState(tempRoot);
            state.SetUiZoomPercent(120);
            var session = state.CreateNewSession("SG-JSON Session");
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Hello SG-JSON" });
            await state.SaveSessionToDiskAsync(session);

            string exported = state.ExportActiveSessionAsJson();
            var roundtrippedExport = System.Text.Json.JsonSerializer.Deserialize(exported, StudioJsonContext.Default.StudioSession);
            Assert.NotNull(roundtrippedExport);
            Assert.Equal("SG-JSON Session", roundtrippedExport.Title);

            var reloaded = new GlacierStudioState(tempRoot);
            Assert.Equal(120, reloaded.UiZoomPercent);
            Assert.Contains(reloaded.Sessions, s => s.Id == session.Id && s.Title == "SG-JSON Session");

            const string dummySecret = "not-a-real-secret-unit-test-value";
            state.SaveProviderApiKey(ModelServerProvider.RemoteOpenAI, dummySecret, keyFile);
            string secretsDiskText = File.ReadAllText(Path.Combine(tempRoot, ".glacier", "studio", "secrets.enc.json"));
            Assert.DoesNotContain(dummySecret, secretsDiskText, StringComparison.Ordinal);
            Assert.Equal(dummySecret, reloaded.LoadProviderApiKey(ModelServerProvider.RemoteOpenAI, keyFile));

            string aesCipher = StudioSecretProtector.EncryptAesGcm(dummySecret, keyFile);
            Assert.Equal(dummySecret, StudioSecretProtector.DecryptAesGcm(aesCipher, keyFile));

            byte[] raw = Convert.FromBase64String(aesCipher);
            Assert.Equal((byte)'G', raw[0]);
            Assert.Equal((byte)'S', raw[1]);
            Assert.Equal((byte)'T', raw[2]);
            Assert.Equal(0x03, raw[3]);

            // Tampering header magic byte (0x03 -> 0x02) must fail AAD check
            byte[] headerTampered = (byte[])raw.Clone();
            headerTampered[3] = 0x02;
            Assert.Equal("", StudioSecretProtector.DecryptAesGcm(Convert.ToBase64String(headerTampered), keyFile));

            raw[^1] ^= 0xFF;
            Assert.Equal("", StudioSecretProtector.DecryptAesGcm(Convert.ToBase64String(raw), keyFile));

            // Corrupt keyfile length != 32 must throw CryptographicException
            File.WriteAllBytes(keyFile, new byte[12]);
            Assert.Throws<System.Security.Cryptography.CryptographicException>(() => StudioSecretProtector.GetOrCreateLocalAesKey(keyFile));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ConsoleServiceAndLauncher_CrossPlatformShellAndExePaths()
    {
        var (psArgs, isPs) = GlacierConsoleService.BuildShellInvocation("pwsh.exe", "echo hi");
        Assert.True(isPs);
        Assert.Contains("-EncodedCommand", psArgs);

        var (shArgs, isShPs) = GlacierConsoleService.BuildShellInvocation("/bin/bash", "echo hi");
        Assert.False(isShPs);
        Assert.Equal(new[] { "-c", "echo hi" }, shArgs);

        var state = CreateIsolatedState();
        var console = new GlacierConsoleService();
        using var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: Path.GetTempPath(),
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);

        if (OperatingSystem.IsWindows())
        {
            Assert.EndsWith(".exe", launcher.GetInferenceExePath(), StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".exe", launcher.GetDistributedExePath(), StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.DoesNotContain(".exe", launcher.GetInferenceExePath(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(".exe", launcher.GetDistributedExePath(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void WorkspaceGraph_IngestFileContent_UsesCSharpLexerAndIgnoresCommentsAndStrings()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_studio_ast_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var graphSvc = new GlacierWorkspaceGraphService(
                tempRoot,
                new WorkspaceRagOptions { EnableNpuEmbeddings = false });

            string sampleCs = """
                namespace Demo.Ast;

                // class FakeCommentClass { public void FakeCommentMethod() {} }
                /*
                   interface IFakeBlockInterface {}
                */
                public interface IRealService
                {
                    void Run();
                }

                public sealed class RealEngine : IRealService
                {
                    private const string Snippet = "public class FakeStringClass {}";
                    public void Run() { }
                }
                """;

            string csPath = Path.Combine(tempRoot, "RealEngine.cs");
            var discovered = graphSvc.IngestFileContent(csPath, sampleCs);

            Assert.Contains(discovered, d => d.Contains("interface IRealService", StringComparison.Ordinal));
            Assert.Contains(discovered, d => d.Contains("class RealEngine", StringComparison.Ordinal));
            Assert.Contains(discovered, d => d.Contains("method Run()", StringComparison.Ordinal));

            Assert.DoesNotContain(discovered, d => d.Contains("FakeCommentClass", StringComparison.Ordinal));
            Assert.DoesNotContain(discovered, d => d.Contains("FakeCommentMethod", StringComparison.Ordinal));
            Assert.DoesNotContain(discovered, d => d.Contains("IFakeBlockInterface", StringComparison.Ordinal));
            Assert.DoesNotContain(discovered, d => d.Contains("FakeStringClass", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class StubClusterHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    [Fact]
    public void RuntimeLauncher_DetectStandaloneVramBudgetGb_AdaptsToGpuOrFallsBack()
    {
        var cpuOnly = new[]
        {
            new Glacier.Inference.Hardware.DeviceInfo
            {
                Id = "cpu",
                Index = 0,
                Name = "CPU",
                Vendor = Glacier.Inference.Hardware.GpuVendor.Cpu,
                DedicatedVramBytes = 0,
                SharedVramBytes = 32UL * 1024 * 1024 * 1024,
                IsDisplayDevice = false,
                SupportedEngines = [Glacier.Inference.Hardware.InferenceEngineType.Cpu],
                RecommendedEngine = Glacier.Inference.Hardware.InferenceEngineType.Cpu,
                SafetyNotes = "CPU"
            }
        };
        Assert.Equal(GlacierRuntimeLauncherService.MaxStandaloneVramBudgetGb,
            GlacierRuntimeLauncherService.DetectStandaloneVramBudgetGb(cpuOnly));

        var gpuList = new[]
        {
            new Glacier.Inference.Hardware.DeviceInfo
            {
                Id = "gpu-1",
                Index = 0,
                Name = "Discrete 16G",
                Vendor = Glacier.Inference.Hardware.GpuVendor.Nvidia,
                DedicatedVramBytes = 16UL * 1024 * 1024 * 1024,
                SharedVramBytes = 32UL * 1024 * 1024 * 1024,
                IsDisplayDevice = true,
                SupportedEngines = [Glacier.Inference.Hardware.InferenceEngineType.BareMetal],
                RecommendedEngine = Glacier.Inference.Hardware.InferenceEngineType.BareMetal,
                SafetyNotes = "Discrete GPU"
            }
        };
        Assert.Equal(12.0, GlacierRuntimeLauncherService.DetectStandaloneVramBudgetGb(gpuList), precision: 1);

        var state = CreateIsolatedState();
        var console = new GlacierConsoleService();
        using var launcher = new GlacierRuntimeLauncherService(
            state,
            console,
            workspaceRoot: Path.GetTempPath(),
            startBackgroundProber: false,
            autoDiscover: false,
            autoProbe: false);
        Assert.Equal("auto", launcher.InferenceDevice);
        Assert.True(launcher.StandaloneVramBudgetGb >= 2.0);
    }

    [Fact]
    public void StudioState_SetProvider_DoesNotLeakApiKeyAcrossProviders_AndTracksStorageKind()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_keys_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var state = new GlacierStudioState(tempRoot);
            state.SetProvider(ModelServerProvider.RemoteOpenAI);
            const string dummyOpenAiVal = "dummy-openai-unit-test-val";
            const string dummyCustomVal = "dummy-custom-unit-test-val";
            state.ApiKey = dummyOpenAiVal;
            Assert.Equal(dummyOpenAiVal, state.ApiKey);
            Assert.Equal("Session", state.GetApiKeyStorageKind(ModelServerProvider.RemoteOpenAI));

            state.SetProvider(ModelServerProvider.RemoteGemini);
            Assert.NotEqual(dummyOpenAiVal, state.ApiKey);

            string keyFile = Path.Combine(tempRoot, "local.key");
            state.SaveProviderApiKey(ModelServerProvider.RemoteCustom, dummyCustomVal, keyFile);
            Assert.True(state.HasSavedApiKey(ModelServerProvider.RemoteCustom, keyFile));

            state.SetProvider(ModelServerProvider.RemoteCustom);
            Assert.Equal(dummyCustomVal, state.ApiKey);

            state.ClearSavedApiKey(ModelServerProvider.RemoteCustom, keyFile);
            Assert.False(state.HasSavedApiKey(ModelServerProvider.RemoteCustom, keyFile));
            Assert.Equal("", state.ApiKey);

            state.SetProvider(ModelServerProvider.RemoteOpenAI);
            Assert.Equal(dummyOpenAiVal, state.ApiKey);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StudioState_SettingsModalPreferencesAndRemoteNodes_PersistAndReload()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_prefs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var state = new GlacierStudioState(tempRoot);
            state.OpenSettingsModal("cluster");
            Assert.True(state.IsSettingsModalOpen);
            Assert.Equal("cluster", state.ActiveSettingsTab);
            state.CloseSettingsModal();
            Assert.False(state.IsSettingsModalOpen);

            state.Theme = "light";
            state.FontSizePx = 16;
            state.ShowThinkingByDefault = true;
            state.AutoExpandToolCards = true;
            state.MaxAgentTurns = 18;
            state.RequireDestructiveApproval = false;

            var node = new RemoteNodeProfile
            {
                Id = "gpu-node-1",
                Name = "Workstation GPU",
                EndpointUrl = "http://192.168.1.50:8080/v1",
                DefaultModel = "qwen2.5-coder-14b",
                CoderModel = "qwen2.5-coder-14b",
                Role = "Cluster"
            };
            state.UpsertRemoteNode(node);
            state.SetProvider(ModelServerProvider.LocalGlacierInference);
            state.SetActiveRemoteNode("gpu-node-1");
            Assert.Equal(ModelServerProvider.ClusterBeastCoder, state.Provider);
            Assert.Equal("http://192.168.1.50:8080/v1", state.EndpointUrl);
            Assert.Equal("qwen2.5-coder-14b", state.SelectedModel);
            Assert.Contains("Remote Cluster", state.ActiveSession.ModelSnapshot, StringComparison.Ordinal);

            var reloaded = new GlacierStudioState(tempRoot);
            Assert.Equal("light", reloaded.Theme);
            Assert.Equal(16, reloaded.FontSizePx);
            Assert.True(reloaded.ShowThinkingByDefault);
            Assert.True(reloaded.AutoExpandToolCards);
            Assert.Equal(18, reloaded.MaxAgentTurns);
            Assert.False(reloaded.RequireDestructiveApproval);
            Assert.Single(reloaded.RemoteNodes);
            Assert.Equal("Workstation GPU", reloaded.RemoteNodes[0].Name);
            Assert.Equal("gpu-node-1", reloaded.ActiveRemoteNodeId);

            reloaded.RemoveRemoteNode("gpu-node-1");
            Assert.Empty(reloaded.RemoteNodes);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StudioState_ToolApprovalGate_ResolvesAndCancelsCleanly()
    {
        var state = CreateIsolatedState();
        var approvalTask = state.RequestToolApprovalAsync("write_file", "src/Foo.cs", "+ new line", CancellationToken.None);

        Assert.NotNull(state.PendingApproval);
        Assert.Equal("write_file", state.PendingApproval!.ToolName);
        Assert.True(state.PendingApproval.IsDestructive);

        state.ResolveToolApproval(true);
        Assert.True(await approvalTask);
        Assert.Null(state.PendingApproval);

        using var cts = new CancellationTokenSource();
        var cancelTask = state.RequestToolApprovalAsync("run_command", "dotnet test", null, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
        Assert.Null(state.PendingApproval);
    }

    [Fact]
    public void StudioModels_SanitizeUrlsAndSessionIdValidation_AndChatMessageJsonIgnore()
    {
        Assert.False(GlacierStudioState.IsValidSessionId("../evil"));
        Assert.False(GlacierStudioState.IsValidSessionId("a/b"));
        Assert.True(GlacierStudioState.IsValidSessionId("abc123_def-4"));

        Assert.Equal("#", GlacierMarkdownRenderer.SanitizeMarkdownUrl("//evil.example/payload"));
        string imgHtml = GlacierMarkdownRenderer.Render("![Banner](https://example.com/banner.png)");
        Assert.Contains("class=\"gs-md-img\"", imgHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("max-height: 22px", imgHtml, StringComparison.Ordinal);

        var msg = new ChatMessage
        {
            Role = "assistant",
            Content = "Hello",
            ThinkingContent = "Internal reasoning",
            ModelUsed = "qwen3-4b",
            PromptTokens = 10,
            CompletionTokens = 20,
            IsCancelled = true
        };
        string json = System.Text.Json.JsonSerializer.Serialize(msg, StudioJsonContext.Default.ChatMessage);
        Assert.DoesNotContain("ReasoningContent", json, StringComparison.Ordinal);
        Assert.Contains("ThinkingContent", json, StringComparison.Ordinal);
        var roundtrip = System.Text.Json.JsonSerializer.Deserialize(json, StudioJsonContext.Default.ChatMessage);
        Assert.NotNull(roundtrip);
        Assert.Equal("Internal reasoning", roundtrip!.ThinkingContent);
        Assert.Equal("qwen3-4b", roundtrip.ModelUsed);
        Assert.True(roundtrip.IsCancelled);
    }
}
