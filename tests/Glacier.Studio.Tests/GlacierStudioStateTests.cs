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
            Assert.False(File.Exists(Path.Combine(tempRoot, ".glacier", "studio", "secrets.enc.json")));
            string secretsDiskText = File.ReadAllText(state.SecretsFilePath);
            Assert.DoesNotContain(dummySecret, secretsDiskText, StringComparison.Ordinal);
            Assert.Equal(dummySecret, reloaded.LoadProviderApiKey(ModelServerProvider.RemoteOpenAI, keyFile));
            try
            {
                string? vaultDir = Path.GetDirectoryName(state.SecretsFilePath);
                if (!string.IsNullOrEmpty(vaultDir) && Directory.Exists(vaultDir))
                    Directory.Delete(vaultDir, recursive: true);
            }
            catch { }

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

    [Fact]
    public void StudioState_MinimalistDrawerDefaults_And_TouchedFiles_Work()
    {
        var state = CreateIsolatedState();

        Assert.False(state.IsRightPanelOpen);
        Assert.False(state.ShowAdvancedDrawerTabs);
        Assert.Equal("agents", state.ActiveRightTab);

        state.ToggleRightPanel();
        Assert.True(state.IsRightPanelOpen);
        state.CloseRightPanel();
        Assert.False(state.IsRightPanelOpen);

        // Opening an overflow tab automatically reveals advanced tabs and opens drawer
        state.OpenRightPanel("telemetry");
        Assert.True(state.IsRightPanelOpen);
        Assert.True(state.ShowAdvancedDrawerTabs);
        Assert.Equal("telemetry", state.ActiveRightTab);

        // TouchedFiles records most-recent-first and deduplicates case-insensitively
        state.RecordTouchedFile("src/Program.cs");
        state.RecordTouchedFile("README.md");
        state.RecordTouchedFile("src/Program.cs");
        Assert.Equal(2, state.TouchedFiles.Count);
        Assert.Equal("src/Program.cs", state.TouchedFiles[0]);
        Assert.Equal("README.md", state.TouchedFiles[1]);

        state.ClearTouchedFiles();
        Assert.Empty(state.TouchedFiles);
    }

    [Fact]
    public void StudioState_StrixTeamSettings_PersistAndReload()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_strix_prefs_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var state = new GlacierStudioState(tempRoot);
            Assert.True(state.StrixTeamEnabled);
            Assert.Equal("http://127.0.0.1:8085", state.StrixTeamEndpoint);
            Assert.Equal("shorthand", state.StrixNeuraleseMode);
            Assert.Equal("fastest", state.StrixSynthesizer);
            Assert.Equal(0, state.StrixHedgeMs);
            Assert.True(state.AllowAutonomousTeamDispatch);

            state.StrixTeamEndpoint = "http://192.168.1.210:8085";
            state.StrixNeuraleseMode = "auto";
            state.StrixSynthesizer = "lead";
            state.StrixHedgeMs = 99999; // clamped to 30000
            state.AllowAutonomousTeamDispatch = false;
            state.StrixTeamEnabled = false;

            Assert.Equal(30000, state.StrixHedgeMs);

            var reloaded = new GlacierStudioState(tempRoot);
            Assert.False(reloaded.StrixTeamEnabled);
            Assert.Equal("http://192.168.1.210:8085", reloaded.StrixTeamEndpoint);
            Assert.Equal("auto", reloaded.StrixNeuraleseMode);
            Assert.Equal("lead", reloaded.StrixSynthesizer);
            Assert.Equal(30000, reloaded.StrixHedgeMs);
            Assert.False(reloaded.AllowAutonomousTeamDispatch);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StudioState_StrixTeam_Refresh_Reload_And_ManualDispatch_Work()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_strix_http_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            bool sawProbe = false;
            bool sawReload = false;
            using var handler = new StubClusterHttpHandler((req, _) =>
            {
                string uri = req.RequestUri?.ToString() ?? "";
                string path = req.RequestUri?.AbsolutePath ?? "";
                if (uri.Contains("probe=1", StringComparison.OrdinalIgnoreCase)) sawProbe = true;
                if (path.EndsWith("/v1/team/reload", StringComparison.OrdinalIgnoreCase))
                {
                    sawReload = true;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"ok":true,"team_name":"glacier-strix-swarm","members":4}""", Encoding.UTF8, "application/json")
                    });
                }
                if (path.EndsWith("/v1/team/dispatch", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """
                            {
                              "ok": true,
                              "team": "glacier-strix-swarm",
                              "synthesize": true,
                              "worker_wall_ms": 2200.0,
                              "total_wall_ms": 4800.0,
                              "speedup": 2.40,
                              "tasks": [
                                {"id":"a","member":"lead","ok":true,"latency_ms":1800.0,"content":"A"},
                                {"id":"b","member":"beast-108","ok":true,"latency_ms":2200.0,"content":"B"}
                              ],
                              "synthesis": {"member":"beast-108","ok":true,"latency_ms":2600.0,"content":"Merged A+B"},
                              "neuralese": {"mode":"shorthand","active":true,"char_saved_pct":61.5,"est_tokens_saved_pct":45.0,"wire_compression_ratio":1.15}
                            }
                            """,
                            Encoding.UTF8,
                            "application/json")
                    });
                }
                if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """
                            {
                              "enabled": true,
                              "team_name": "glacier-strix-swarm",
                              "default_strategy": "fastest",
                              "default_neuralese": "shorthand",
                              "wire_bytes_saved_pct": 8.03,
                              "members": [
                                {"id":"lead","role":"lead","backend":"local","transport":"local","enabled":true,"healthy":true,"ewma_tok_s":25.2},
                                {"id":"beast-108","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","enabled":true,"healthy":true,"ewma_tok_s":31.8},
                                {"id":"a7-177","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","enabled":true,"healthy":true,"ewma_tok_s":22.6},
                                {"id":"worker-101","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","enabled":true,"healthy":true,"ewma_tok_s":15.1}
                              ]
                            }
                            """,
                            Encoding.UTF8,
                            "application/json")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var http = new HttpClient(handler);
            using var state = new GlacierStudioState(tempRoot, strixHttpClient: http);

            var status = await state.RefreshStrixTeamAsync(probe: true);
            Assert.NotNull(status);
            Assert.True(sawProbe);
            Assert.Equal(4, state.OnlineTeamNodeCount);
            Assert.Equal(4, state.TotalTeamNodeCount);
            Assert.True(state.HasPostQuantumTransport);
            Assert.NotNull(state.LastTeamProbeUtc);

            bool reloaded = await state.ReloadStrixTeamAsync();
            Assert.True(reloaded);
            Assert.True(sawReload);

            var dispatch = await state.RunManualTeamDispatchAsync(
                [
                    new StrixTeamTaskInput { Id = "a", Prompt = "Task A" },
                    new StrixTeamTaskInput { Id = "b", Prompt = "Task B" }
                ],
                synthesisPrompt: "Merge A and B");

            Assert.NotNull(dispatch);
            Assert.True(dispatch!.Ok);
            Assert.False(state.IsTeamDispatchActive);
            Assert.Same(dispatch, state.LastTeamDispatch);
            Assert.Equal("Merged A+B", dispatch.Synthesis?.Content);
            Assert.Equal("shorthand", dispatch.Neuralese?.Mode);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void StudioState_AccentPreset_CompactHud_ModalFlags_And_ActiveContextTokensReset_Work()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_wave2b_state_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var state = new GlacierStudioState(tempRoot);
            Assert.Equal("cyan", state.AccentPreset);
            Assert.False(state.IsCompactHudMode);
            Assert.False(state.IsMemoryModalOpen);
            Assert.False(state.IsRoutinesModalOpen);

            state.AccentPreset = "invalid-color";
            Assert.Equal("cyan", state.AccentPreset);

            state.AccentPreset = "violet";
            state.ToggleCompactHudMode();
            Assert.True(state.IsCompactHudMode);

            state.OpenMemoryModal("traces");
            Assert.True(state.IsMemoryModalOpen);
            Assert.Equal("traces", state.ActiveMemoryModalTab);
            state.CloseMemoryModal();
            Assert.False(state.IsMemoryModalOpen);

            state.OpenRoutinesModal();
            Assert.True(state.IsRoutinesModalOpen);
            state.CloseRoutinesModal();
            Assert.False(state.IsRoutinesModalOpen);

            string firstSessionId = state.ActiveSession.Id;
            state.ActiveContextTokens = 4096;
            state.CreateNewSession("Second");
            Assert.Equal(0, state.ActiveContextTokens);

            state.ActiveContextTokens = 2048;
            state.SwitchSession(firstSessionId);
            Assert.Equal(0, state.ActiveContextTokens);

            using var reloaded = new GlacierStudioState(tempRoot);
            Assert.Equal("violet", reloaded.AccentPreset);
            Assert.True(reloaded.IsCompactHudMode);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Wave2B1_SkillsTab_NpuOptIn_Toasts_RefreshNoOp_And_CanEditActiveDocument_Work()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_wave2b_state_2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. ActiveMemoryModalTab supports "skills" & EnableNpuMemoryEmbeddings persists
            using var state = new GlacierStudioState(tempRoot);
            state.OpenMemoryModal("skills");
            Assert.Equal("skills", state.ActiveMemoryModalTab);

            Assert.False(state.EnableNpuMemoryEmbeddings);
            state.EnableNpuMemoryEmbeddings = true;
            Assert.True(state.EnableNpuMemoryEmbeddings);
            Assert.False(await state.TryConfigureMemoryNpuAsync(null));

            using var reloaded = new GlacierStudioState(tempRoot);
            Assert.True(reloaded.EnableNpuMemoryEmbeddings);

            // 2. Bounded toast notifications (max 5) & dismiss
            for (int i = 1; i <= 7; i++)
            {
                state.PushNotification($"Routine {i}", $"Body {i}", isError: i == 7, routineId: $"r{i}");
            }
            Assert.Equal(5, state.Notifications.Count);
            Assert.Equal("Routine 7", state.Notifications[0].Title);
            Assert.True(state.Notifications[0].IsError);
            Assert.True(state.DismissNotification(state.Notifications[0].Id));
            Assert.Equal(4, state.Notifications.Count);

            // 3. RefreshStrixTeamAsync (probe=false) emits zero extra notifications when disabled/unchanged
            state.StrixTeamEnabled = false;
            await state.RefreshStrixTeamAsync(probe: false); // transitions LastTeamError -> "Strix Team is disabled."
            int notifyCount = 0;
            state.OnStateChanged += () => notifyCount++;
            await state.RefreshStrixTeamAsync(probe: false);
            Assert.Equal(0, notifyCount);

            // 4. GlacierDocTreePreviewService.CanEditActiveDocument fails closed on synthetic/binary/truncated/secret
            var preview = new GlacierDocTreePreviewService(tempRoot);
            Assert.False(preview.CanEditActiveDocument); // synthetic welcome.md not on disk

            string normalFile = Path.Combine(tempRoot, "notes.md");
            File.WriteAllText(normalFile, "# Notes\nHello");
            await preview.LoadFileAsync(normalFile);
            Assert.True(preview.CanEditActiveDocument);

            string secretFile = Path.Combine(tempRoot, ".env");
            File.WriteAllText(secretFile, "SECRET=123");
            await preview.LoadFileAsync(secretFile);
            Assert.False(preview.CanEditActiveDocument);

            string binFile = Path.Combine(tempRoot, "bin.dat");
            File.WriteAllBytes(binFile, [0x01, 0x00, 0x02]);
            await preview.LoadFileAsync(binFile);
            Assert.False(preview.CanEditActiveDocument);

            string bigFile = Path.Combine(tempRoot, "huge.txt");
            File.WriteAllText(bigFile, new string('a', GlacierDocTreePreviewService.MaxPreviewBytes + 64));
            await preview.LoadFileAsync(bigFile);
            Assert.False(preview.CanEditActiveDocument);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DeleteSessions_RemovesBatchFromMemoryAndDisk_And_CreatesFreshDefaultWhenAllDeleted()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "glacier_batch_del_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var state = new GlacierStudioState(tempRoot);
            var s1 = state.ActiveSession;
            var s2 = state.CreateNewSession("Temp Alpha");
            var s3 = state.CreateNewSession("Keep Beta");

            string sessionsDir = Path.Combine(tempRoot, ".glacier", "studio", "sessions");
            Assert.True(File.Exists(Path.Combine(sessionsDir, $"{s2.Id}.json")));
            Assert.True(File.Exists(Path.Combine(sessionsDir, $"{s3.Id}.json")));

            int removed = state.DeleteSessions([s1.Id, s2.Id, "missing-id"]);
            Assert.Equal(2, removed);
            Assert.Single(state.Sessions);
            Assert.Equal(s3.Id, state.ActiveSession.Id);
            Assert.False(File.Exists(Path.Combine(sessionsDir, $"{s2.Id}.json")));
            Assert.True(File.Exists(Path.Combine(sessionsDir, $"{s3.Id}.json")));

            // Deleting the last remaining session creates a fresh fallback session
            int removedLast = state.DeleteSessions([s3.Id]);
            Assert.Equal(1, removedLast);
            Assert.Single(state.Sessions);
            Assert.NotEqual(s3.Id, state.ActiveSession.Id);
            Assert.False(File.Exists(Path.Combine(sessionsDir, $"{s3.Id}.json")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
