namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components;
using Glacier.Studio.Components.Chat;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public class GlacierStudioUiComponentTests : IDisposable
{
    private readonly string _tempDir;

    public GlacierStudioUiComponentTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_bunit_" + Guid.NewGuid().ToString("N"));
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

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage>? handler = null)
        {
            _handler = handler ?? DefaultHandler;
        }

        private static HttpResponseMessage DefaultHandler(HttpRequestMessage req)
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/sleep/status", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"enabled":true,"state":"Idle","completed_cycles":2,"total_dreams_consolidated":8,"pending_dreams":1}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/sleep/trigger", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"triggered":true,"state":"Idle","expert_slot_index":0,"total_dreams":1,"accepted_dreams":1,"acceptance_rate":1.0,"initial_loss":0.5,"final_loss":0.2,"synaptic_pruning_succeeded":true}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/team/reload", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"ok":true,"team_name":"glacier-strix-swarm","members":4}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/team/dispatch", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "ok": true,
                          "team": "glacier-strix-swarm",
                          "synthesize": true,
                          "worker_wall_ms": 3100.0,
                          "worker_sum_ms": 8153.0,
                          "total_wall_ms": 6200.0,
                          "sum_task_ms": 11253.0,
                          "speedup": 2.63,
                          "tasks": [
                            {"id":"t1","member":"lead","ok":true,"latency_ms":2100.0,"content":"Lead note"},
                            {"id":"t2","member":"beast-108","ok":true,"latency_ms":1850.0,"content":"Beast note"},
                            {"id":"t3","member":"a7-177","ok":true,"latency_ms":2400.0,"content":"A7 note"},
                            {"id":"t4","member":"worker-101","ok":true,"latency_ms":3100.0,"content":"Worker note"}
                          ],
                          "synthesis": {"member":"beast-108","ok":true,"latency_ms":3100.0,"content":"Synthesized result"},
                          "neuralese": {
                            "mode": "shorthand",
                            "active": true,
                            "task_count": 4,
                            "raw_worker_chars": 3000,
                            "compact_worker_chars": 1020,
                            "char_saved_pct": 66.0,
                            "est_tokens_saved_pct": 48.0,
                            "worker_completion_tokens": 460,
                            "wire_compression_ratio": 1.18
                          }
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "enabled": true,
                          "team_name": "glacier-strix-swarm",
                          "default_strategy": "fastest",
                          "default_neuralese": "shorthand",
                          "wire_bytes_saved_pct": 8.4,
                          "members": [
                            {"id":"lead","role":"lead","backend":"local","transport":"local","base_url":"http://192.0.2.200:8085","model":"qwen4-35b-a3b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":25.3,"last_latency_ms":4900,"wire_bytes_saved_pct":0.0},
                            {"id":"beast-108","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.108:8091","model":"qwen3.6-35b-a3b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":31.8,"last_latency_ms":2800,"wire_bytes_saved_pct":9.9},
                            {"id":"a7-177","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.177:8085","model":"gpt-oss-20b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":22.7,"last_latency_ms":5200,"wire_bytes_saved_pct":2.1},
                            {"id":"worker-101","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.101:8085","model":"qwen4-35b-a3b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":15.1,"last_latency_ms":7800,"wire_bytes_saved_pct":14.2}
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/api/tags", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":[{"id":"test-model"}]}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request));
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new HttpClient(_handler, disposeHandler: false);
    }

    private (TestContext Ctx, GlacierStudioState State, GlacierRuntimeLauncherService Launcher) CreateStudioTestContext(
        Func<HttpRequestMessage, HttpResponseMessage>? httpHandler = null)
    {
        var ctx = new TestContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;

        var handler = new StubHttpMessageHandler(httpHandler);
        var httpClient = new HttpClient(handler, disposeHandler: false);
        var console = new GlacierConsoleService(_tempDir);
        var mcp = new GlacierMcpManager();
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
        ctx.Services.AddSingleton(new StudioMediaClient(httpClient, state));
        ctx.Services.AddSingleton(engine);

        return (ctx, state, launcher);
    }

    [Fact]
    public async Task Sidebar_NewThread_Search_Select_And_Delete_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        Assert.Single(state.Sessions);

        cut.Find("button.gs-new-chat-btn").Click();
        Assert.Equal(2, state.Sessions.Count);

        state.Sessions[0].Title = "Alpha Thread";
        state.Sessions[1].Title = "Beta Thread";

        var searchInput = cut.Find("input.gs-session-search-input");
        searchInput.Input("Beta");
        Assert.Equal("Beta", state.SessionSearchQuery);

        cut.Find("button.gs-search-clear-btn").Click();
        Assert.Equal("", state.SessionSearchQuery);

        var deleteButtons = cut.FindAll("button.gs-session-delete");
        Assert.True(deleteButtons.Count >= 2);
        deleteButtons[0].Click();
        Assert.Single(state.Sessions);
    }

    [Fact]
    public async Task Header_And_Composer_MinimalistDefaults_TeamPill_InspectorToggle_And_SlashCommands_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        // Minimalist default: right drawer collapsed, zero provider/setup clutter in chat header/composer
        Assert.False(state.IsRightPanelOpen);
        Assert.Empty(cut.FindAll("[data-testid='right-drawer']"));
        Assert.Empty(cut.FindAll("select.gs-composer-model-select"));
        Assert.Empty(cut.FindAll("button.gs-header-model-pill"));

        // Startup background status check populates compact Strix Team pill
        cut.WaitForAssertion(() =>
        {
            var pill = cut.Find("[data-testid='strix-team-pill']");
            Assert.Contains("4/4 PQ", pill.TextContent);
        });

        // Clicking Strix Team pill opens right drawer directly to Agents tab
        cut.Find("[data-testid='strix-team-pill']").Click();
        Assert.True(state.IsRightPanelOpen);
        Assert.Equal("agents", state.ActiveRightTab);
        Assert.NotEmpty(cut.FindAll("[data-testid='agents-team-tab']"));

        // Empty send input validation: Send button should not execute an agent turn
        var sendBtn = cut.Find("button.gs-btn-send");
        sendBtn.Click();
        Assert.Equal(AgentExecutionStatus.Idle, state.ExecutionStatus);

        // Typing '/' opens slash command menu
        var textarea = cut.Find("textarea.gs-textarea");
        textarea.Input("/");
        var slashMenu = cut.Find("#slashMenuPopup");
        Assert.NotNull(slashMenu);
    }

    [Fact]
    public async Task RightDrawer_DefaultCollapsed_ExpandsToThreePrimaryTabs_AndOverflowRevealsGraphAndSystem()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        // Default collapsed
        Assert.False(state.IsRightPanelOpen);
        Assert.Empty(cut.FindAll("button.gs-aux-tab"));

        // Expand inspector via header toggle button
        var toggleBtn = cut.Find("[data-testid='inspector-toggle-btn']");
        Assert.Equal("false", toggleBtn.GetAttribute("aria-expanded"));
        toggleBtn.Click();

        Assert.True(state.IsRightPanelOpen);
        Assert.Equal("true", cut.Find("[data-testid='inspector-toggle-btn']").GetAttribute("aria-expanded"));

        // Clean 3-tab default: Agents, Files, Output
        var tabs = cut.FindAll("button.gs-aux-tab");
        Assert.Equal(3, tabs.Count);
        Assert.Equal("agents", tabs[0].GetAttribute("data-tab"));
        Assert.Equal("doc", tabs[1].GetAttribute("data-tab"));
        Assert.Equal("console", tabs[2].GetAttribute("data-tab"));

        cut.Find("button.gs-aux-tab[data-tab='doc']").Click();
        Assert.Equal("doc", state.ActiveRightTab);

        cut.Find("button.gs-aux-tab[data-tab='console']").Click();
        Assert.Equal("console", state.ActiveRightTab);
        Assert.Contains("git status", cut.Markup);

        // Overflow '...' reveals Media, Graph, and System tabs
        cut.Find("[data-testid='drawer-overflow-btn']").Click();
        Assert.True(state.ShowAdvancedDrawerTabs);
        Assert.Equal(6, cut.FindAll("button.gs-aux-tab").Count);
        Assert.NotNull(cut.Find("button.gs-aux-tab[data-tab='media']"));

        cut.Find("button.gs-aux-tab[data-tab='graph']").Click();
        Assert.Equal("graph", state.ActiveRightTab);

        cut.Find("button.gs-aux-tab[data-tab='telemetry']").Click();
        Assert.Equal("telemetry", state.ActiveRightTab);
        Assert.Contains("Local Inference", cut.Markup);
        Assert.Empty(cut.FindAll("div.gs-cockpit-tab input, div.gs-cockpit-tab select"));

        // Close button collapses back to 2-pane minimalist mode
        cut.Find("[data-testid='drawer-close-btn']").Click();
        Assert.False(state.IsRightPanelOpen);
        Assert.Empty(cut.FindAll("[data-testid='right-drawer']"));
    }

    [Fact]
    public async Task TelemetryTab_SleepMemory_Checkbox_Checkpoint_Refresh_And_Trigger_Work()
    {
        bool sleepEndpointEnabled = false;
        var (ctx, state, launcher) = CreateStudioTestContext(req =>
        {
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/sleep/status", StringComparison.OrdinalIgnoreCase))
            {
                string json = sleepEndpointEnabled
                    ? """{"enabled":true,"state":"Idle","completed_cycles":2,"total_dreams_consolidated":8,"pending_dreams":1}"""
                    : """{"enabled":false,"state":"Disabled","completed_cycles":0,"total_dreams_consolidated":0,"pending_dreams":0}""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/v1/sleep/trigger", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"triggered":true,"state":"Idle","expert_slot_index":0,"total_dreams":1,"accepted_dreams":1,"acceptance_rate":1.0,"initial_loss":0.5,"final_loss":0.2,"synaptic_pruning_succeeded":true}""",
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var bunit = ctx;
        state.OpenRightPanel("telemetry");
        var cut = await bunit.RenderSettledStudioAsync();

        // Initially SleepEnabled is false, so Trigger Sleep is disabled
        var triggerBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Trigger Sleep"));
        Assert.True(triggerBtn.HasAttribute("disabled"));

        // Enable sleep on server and click Refresh in Sleep Memory card
        sleepEndpointEnabled = true;
        var refreshBtn = cut.FindAll("button").First(b =>
            b.TextContent.Trim() == "Refresh" &&
            b.ParentElement?.TextContent.Contains("Trigger Sleep") == true);
        refreshBtn.Click();

        cut.WaitForAssertion(() => Assert.True(launcher.SleepEnabled));
        Assert.Equal(2, launcher.SleepCompletedCycles);

        // Trigger Sleep should now be enabled and callable
        triggerBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Trigger Sleep"));
        Assert.False(triggerBtn.HasAttribute("disabled"));
        triggerBtn.Click();

        // Deep-link Configure... opens Settings -> Local Runtimes for --sleep-memory and --sleep-checkpoint
        cut.FindAll("button.gs-configure-link").First(b => b.TextContent.Contains("Configure...")).Click();
        Assert.True(state.IsSettingsModalOpen);
        Assert.Equal("runtimes", state.ActiveSettingsTab);

        var sleepCheckbox = cut.FindAll("input[type='checkbox']")
            .First(i => i.ParentElement?.TextContent.Contains("--sleep-memory") == true);
        sleepCheckbox.Change(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = true });
        Assert.True(launcher.InferenceEnableSleepMemory);

        var ckptInput = cut.Find("input[placeholder*='--sleep-checkpoint']");
        ckptInput.Change(@"C:\temp\custom_sleep.gmoe");
        Assert.Equal(@"C:\temp\custom_sleep.gmoe", launcher.InferenceSleepCheckpointPath);
    }

    [Fact]
    public async Task TelemetryTab_DistributedCoordinatorAndWorkerRoles_And_NodeValidation_Work()
    {
        var (ctx, state, launcher) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenRightPanel("telemetry");
        var cut = await bunit.RenderSettledStudioAsync();

        // Deep-link from Cluster Cockpit card opens Settings -> Cluster & Strix Team
        cut.FindAll("button.gs-configure-link").First(b => b.TextContent.Contains("Configure Cluster")).Click();
        Assert.True(state.IsSettingsModalOpen);
        Assert.Equal("cluster", state.ActiveSettingsTab);

        // Expand secondary legacy Glacier.Cluster section
        cut.Find("[data-testid='legacy-cluster-toggle']").Click();

        Assert.Equal("coordinator", launcher.DistributedRole);
        Assert.Contains("Worker Stage Nodes", cut.Markup);

        // Empty node input validation
        int initialCount = launcher.GetConfiguredNodes().Count;
        var addNodeBtn = cut.FindAll("button").First(b => b.TextContent.Contains("+ Node", StringComparison.OrdinalIgnoreCase));
        addNodeBtn.Click();
        Assert.Equal(initialCount, launcher.GetConfiguredNodes().Count);

        // Valid node addition & removal
        var nodeInput = cut.Find("input[placeholder*='Add host:port']");
        nodeInput.Change("127.0.0.1:5099");
        addNodeBtn.Click();
        Assert.Equal(initialCount + 1, launcher.GetConfiguredNodes().Count);
        // Switch role to worker and back
        var roleSelect = cut.FindAll("select.gs-select").First(s => s.InnerHtml.Contains("Coordinator (--role coordinator"));
        roleSelect.Change("worker");
        Assert.Equal("worker", launcher.DistributedRole);
        Assert.DoesNotContain("Worker Stage Nodes", cut.Markup);

        roleSelect = cut.FindAll("select.gs-select").First(s => s.InnerHtml.Contains("Coordinator (--role coordinator"));
        roleSelect.Change("coordinator");
        Assert.Equal("coordinator", launcher.DistributedRole);
        Assert.Equal(initialCount + 1, launcher.GetConfiguredNodes().Count);

        cut.FindAll("button.gs-runtime-node-remove").Last().Click();
        Assert.Equal(initialCount, launcher.GetConfiguredNodes().Count);
    }

    [Fact]
    public async Task SettingsModal_AllSixTabs_Fields_EndpointValidation_And_Close_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        cut.Find("button.gs-settings-trigger-btn").Click();
        Assert.Contains("Settings", cut.Markup);

        // 6 structured tabs
        var navButtons = cut.FindAll("button.gs-modal-nav-item");
        Assert.Equal(6, navButtons.Count);

        // 1. General & Appearance tab
        navButtons[0].Click();
        Assert.Equal("general", state.ActiveSettingsTab);
        Assert.Contains("General & Appearance", cut.Find("div.gs-modal-content").TextContent);

        // 2. Providers & Connections tab
        cut.FindAll("button.gs-modal-nav-item")[1].Click();
        Assert.Equal("models", state.ActiveSettingsTab);

        var endpointInput = cut.Find("input[placeholder='http://127.0.0.1:5055/v1']");
        endpointInput.Change("http://127.0.0.1:9999/v1");
        Assert.Equal("http://127.0.0.1:9999/v1", state.EndpointUrl);

        var modelInput = cut.Find("input[placeholder='e.g. qwen3-4b']");
        modelInput.Change("qwen3-8b");
        Assert.Equal("qwen3-8b", state.SelectedModel);

        // Input validation: Test Connection with invalid URL
        endpointInput.Change("not-a-valid-url");
        var testConnBtn = cut.Find("button.gs-btn-test-conn");
        testConnBtn.Click();
        Assert.Contains("Invalid", cut.Find("div.gs-modal-content").TextContent, StringComparison.OrdinalIgnoreCase);

        var agentToggle = cut.FindAll("input[type='checkbox']").First();
        bool beforeAgent = state.IsAgentMode;
        agentToggle.Change(!beforeAgent);
        Assert.Equal(!beforeAgent, state.IsAgentMode);

        // 3. Local Runtimes tab
        cut.FindAll("button.gs-modal-nav-item")[2].Click();
        Assert.Equal("runtimes", state.ActiveSettingsTab);
        Assert.Contains("Local Inference & NPU Runtimes", cut.Find("div.gs-modal-content").TextContent);

        // 4. Cluster & Strix Team tab + collapsible Legacy Cluster / RemoteNodeProfile section
        cut.FindAll("button.gs-modal-nav-item")[3].Click();
        Assert.Equal("cluster", state.ActiveSettingsTab);
        Assert.Contains("Strix Team Cluster", cut.Find("div.gs-modal-content").TextContent);
        cut.Find("[data-testid='legacy-cluster-toggle']").Click();
        Assert.Contains("Remote Node Profiles", cut.Find("div.gs-modal-content").TextContent);

        // 5. Tools & MCP tab
        cut.FindAll("button.gs-modal-nav-item")[4].Click();
        Assert.Equal("mcp", state.ActiveSettingsTab);
        Assert.Contains("Rescan", cut.Find("div.gs-modal-content").TextContent);

        // 6. Security & Keys tab
        cut.FindAll("button.gs-modal-nav-item")[5].Click();
        Assert.Equal("security", state.ActiveSettingsTab);
        Assert.Contains("Security & Encrypted API Keys", cut.Find("div.gs-modal-content").TextContent);

        // Close modal
        cut.Find("button.gs-modal-close-btn").Click();
        Assert.Empty(cut.FindAll("div.gs-modal-card"));
    }

    [Fact]
    public async Task Sidebar_SwitchSession_SearchFiltersDom_And_DeleteLastSessionKeepsOneActive()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        state.Sessions[0].Title = "Alpha Unique Thread";
        state.Sessions[0].Messages.Add(new ChatMessage { Role = "user", Content = "Alpha prompt" });
        cut.Find("button.gs-new-chat-btn").Click();
        state.Sessions.First(s => s.Title != "Alpha Unique Thread").Title = "Zebra Unique Thread";
        cut.Find("input.gs-session-search-input").Input("Unique");

        Assert.Contains("Alpha Unique Thread", cut.Markup);
        Assert.Contains("Zebra Unique Thread", cut.Markup);

        // Search hides non-matching session
        cut.Find("input.gs-session-search-input").Input("Zebra");
        Assert.DoesNotContain("Alpha Unique Thread", cut.Markup);
        Assert.Contains("Zebra Unique Thread", cut.Markup);

        // Clear restores both
        cut.Find("button.gs-search-clear-btn").Click();
        Assert.Contains("Alpha Unique Thread", cut.Markup);

        // Clicking first session switches active session
        cut.FindAll("div.gs-session-item")[0].Click();
        Assert.Equal(state.Sessions[0].Id, state.ActiveSession.Id);

        // Deleting down to last session hides delete button & keeps 1 valid active session
        cut.FindAll("button.gs-session-delete")[0].Click();
        Assert.Single(state.Sessions);
        Assert.Empty(cut.FindAll("button.gs-session-delete"));
        Assert.NotNull(state.ActiveSession);
    }

    [Theory]
    [InlineData(ModelServerProvider.LocalGlacierDistributed)]
    [InlineData(ModelServerProvider.ClusterBeastCoder)]
    [InlineData(ModelServerProvider.LocalGlacierInference)]
    [InlineData(ModelServerProvider.LocalOllama)]
    [InlineData(ModelServerProvider.LocalLMStudio)]
    [InlineData(ModelServerProvider.RemoteGemini)]
    [InlineData(ModelServerProvider.RemoteOpenAI)]
    [InlineData(ModelServerProvider.LocalCustom)]
    public async Task Settings_ProviderSelect_SupportsAllProviders(ModelServerProvider provider)
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenSettingsModal("models");
        var cut = await bunit.RenderSettledStudioAsync();

        await cut.InvokeAsync(() => cut.Find("#gsProviderSelect").Change(provider.ToString()));
        Assert.Equal(provider, state.Provider);
    }

    [Fact]
    public async Task Header_InspectorToggle_Shortcut_ComposerClear_And_MessageTurnControls_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;

        // Seed a full turn with plan, thinking, and tool call
        state.ActiveSession.Messages.Add(new ChatMessage { Role = "user", Content = "Inspect repo" });
        state.ActiveSession.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "Done inspecting.",
            ExecutionPlan = "1. Read files",
            ThinkingContent = "Checking symbols...",
            ToolCalls = new()
            {
                new AgentToolCallRecord { ToolName = "read_file", ArgumentsJson = "{}", ResultOutput = "ok" }
            }
        });

        var cut = await bunit.RenderSettledStudioAsync();

        // Toggle inspector panel on and off via header button & Ctrl+B shortcut
        Assert.Empty(cut.FindAll("button.gs-aux-tab"));
        cut.Find("[data-testid='inspector-toggle-btn']").Click();
        Assert.Equal(3, cut.FindAll("button.gs-aux-tab").Count);
        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("toggle-right-panel"));
        Assert.Empty(cut.FindAll("button.gs-aux-tab"));

        // Expand/collapse plan, thinking, and tool call headers
        cut.Find("div.gs-plan-header").Click();
        cut.Find("div.gs-thinking-header").Click();
        cut.Find("div.gs-tool-call-header").Click();

        // Message copy & reuse buttons (re-query after each click)
        Assert.True(cut.FindAll("button.gs-msg-footer-copy-btn").Count >= 2);
        cut.FindAll("button.gs-msg-footer-copy-btn")[0].Click();
        cut.FindAll("button.gs-msg-footer-copy-btn")[1].Click();

        // Slash command select closes popup
        cut.Find("textarea.gs-textarea").Input("/");
        var slashItems = cut.FindAll("div.gs-slash-item");
        Assert.NotEmpty(slashItems);
        slashItems[0].Click();
        Assert.Empty(cut.FindAll("#slashMenuPopup"));

        // Composer Clear button resets session cleanly
        cut.FindAll("button.gs-composer-util-btn").First(b => b.TextContent.Contains("Clear", StringComparison.OrdinalIgnoreCase)).Click();
        Assert.Single(state.ActiveSession.Messages);
        Assert.Contains("cleared", state.ActiveSession.Messages[0].Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DocTab_TouchedFiles_Outline_FormattedRawToggle_And_FilePicker_Work()
    {
        var mdPath = Path.Combine(_tempDir, "README.md");
        File.WriteAllText(mdPath, "# Glacier Studio\n\n## Architecture\nDetails here.\n");

        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        state.RecordTouchedFile(mdPath);
        state.OpenRightPanel("doc");
        var cut = await bunit.RenderSettledStudioAsync();

        // Session touched files bar shows README.md chip and clears cleanly
        var touchedChip = cut.Find("button.gs-touched-file-chip");
        Assert.Contains("README.md", touchedChip.TextContent);
        touchedChip.Click();
        cut.Find("button.gs-touched-clear-btn").Click();
        Assert.Empty(state.TouchedFiles);

        cut.FindAll("button.gs-toggle-btn").First(b => b.TextContent.Contains("Outline", StringComparison.OrdinalIgnoreCase)).Click();
        cut.FindAll("button.gs-toggle-btn").First(b => b.TextContent.Contains("Outline", StringComparison.OrdinalIgnoreCase)).Click();

        cut.FindAll("button.gs-toggle-btn").First(b => b.TextContent.Trim() == "Raw").Click();
        cut.FindAll("button.gs-toggle-btn").First(b => b.TextContent.Trim() == "Preview").Click();

        cut.Find("[data-testid='doc-tree-toggle']").Click();
        var fileTree = cut.Find("[data-testid='doc-file-tree']");
        Assert.NotNull(fileTree);
        var readmeBtn = cut.FindAll("[data-testid='doc-tree-file']")
            .FirstOrDefault(b => string.Equals(b.GetAttribute("data-file-path"), "README.md", StringComparison.OrdinalIgnoreCase));
        readmeBtn?.Click();
    }

    [Fact]
    public async Task ConsoleTab_InputValidation_Run_And_Clear_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var console = bunit.Services.GetRequiredService<GlacierConsoleService>();
        console.AddLog("SYSTEM", "Seeded log line");
        state.OpenRightPanel("console");
        var cut = await bunit.RenderSettledStudioAsync();

        Assert.Contains("Seeded log line", cut.Markup);

        // Empty command validation does not throw
        cut.Find("button.gs-console-btn").Click();

        // Clear chip clears previous logs
        cut.FindAll("span.gs-quick-cmd").First(s => s.TextContent.Trim() == "clear").Click();
        Assert.DoesNotContain("Seeded log line", cut.Markup);
    }

    [Fact]
    public async Task GraphTab_SearchInput_And_AllQuickFilterChips_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenRightPanel("graph");
        var cut = await bunit.RenderSettledStudioAsync();

        cut.Find("input[placeholder*='Filter project or symbol']").Input("Glacier.Tune");

        await cut.InvokeAsync(() => cut.FindAll("span.gs-quick-cmd").First(s => s.TextContent.Trim() == "Workspace").Click());
        Assert.True(cut.FindAll("span.gs-quick-cmd").Count >= 1);
    }

    [Theory]
    [InlineData("2048")]
    [InlineData("4096")]
    [InlineData("8192")]
    [InlineData("16384")]
    [InlineData("32768")]
    public async Task TelemetryTab_InferenceParameters_BindAllContextSizes_Port_Device_And_Engine(string ctxSize)
    {
        var (ctx, state, launcher) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenSettingsModal("runtimes");
        var cut = await bunit.RenderSettledStudioAsync();

        await cut.InvokeAsync(() => cut.FindAll("div.gs-runtime-param-grid select.gs-select")[0].Change("cpu"));
        Assert.Equal("cpu", launcher.InferenceDevice);

        await cut.InvokeAsync(() => cut.FindAll("div.gs-runtime-param-grid select.gs-select")[1].Change("vulkan"));
        Assert.Equal("vulkan", launcher.InferenceEngine);

        await cut.InvokeAsync(() => cut.FindAll("div.gs-runtime-param-grid select.gs-select")[2].Change(ctxSize));
        Assert.Equal(int.Parse(ctxSize), launcher.InferenceContextSize);

        await cut.InvokeAsync(() => cut.Find("div.gs-runtime-param-grid input[type='number']").Change("5060"));
        Assert.Equal(5060, launcher.InferencePort);
    }

    [Fact]
    public async Task TelemetryTab_DistributedPresets_Fields_CheckStatus_And_HardwareRefresh_Work()
    {
        var (ctx, state, launcher) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenRightPanel("telemetry");
        var cut = await bunit.RenderSettledStudioAsync();

        // Check Status & Hardware Refresh buttons in Right Drawer Cockpit
        await cut.InvokeAsync(() => cut.FindAll("button.gs-btn-export").First(b => b.TextContent.Contains("Check Status")).ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => cut.FindAll("button.gs-btn-export").First(b => b.TextContent.Trim() == "Refresh").ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => { });

        // Deep-link into Settings -> Cluster & Strix Team
        cut.FindAll("button.gs-configure-link").First(b => b.TextContent.Contains("Configure Cluster")).Click();
        Assert.Equal("cluster", state.ActiveSettingsTab);

        // Expand collapsible legacy Glacier.Cluster section
        cut.Find("[data-testid='legacy-cluster-toggle']").Click();

        // Preset chips: Local :5056, 2x Local, 3-Stage, Host Only, auto
        int chipCount = cut.FindAll("button.gs-runtime-preset-chip").Count;
        Assert.True(chipCount >= 5);
        for (int i = 0; i < chipCount; i++)
        {
            cut.FindAll("button.gs-runtime-preset-chip")[i].Click();
        }
        Assert.Equal("auto", launcher.DistributedLayers);

        // Coordinator inputs
        cut.Find("input[placeholder*='Comma-separated']").Change("127.0.0.1:5056,127.0.0.1:5057");
        Assert.Equal("127.0.0.1:5056,127.0.0.1:5057", launcher.DistributedStages);

        cut.Find("input[placeholder*='auto or e.g.']").Change("12,16");
        Assert.Equal("12,16", launcher.DistributedLayers);

        // Coordinator Host GPU, HTTP Bind, HTTP Port, Slice Cache, Max Tokens
        var hostBindSelect = cut.FindAll("select.gs-select").First(s => s.InnerHtml.Contains("127.0.0.1 (Localhost only)"));
        hostBindSelect.Change("127.0.0.1");
        Assert.Equal("127.0.0.1", launcher.DistributedHttpHost);

        var httpPortInput = cut.FindAll("div.gs-runtime-param-field")
            .First(f => f.TextContent.Contains("--http-port"))
            .QuerySelector("input[type='number']")!;
        httpPortInput.Change("8099");
        Assert.Equal(8099, launcher.DistributedHttpPort);

        var cacheInput = cut.FindAll("div.gs-runtime-param-field")
            .First(f => f.TextContent.Contains("--cache"))
            .QuerySelector("input")!;
        cacheInput.Change(@"C:\cache\dist");
        Assert.Equal(@"C:\cache\dist", launcher.DistributedCacheDir);

        var maxTokensInput = cut.FindAll("div.gs-runtime-param-field")
            .First(f => f.TextContent.Contains("--tokens"))
            .QuerySelector("input[type='number']")!;
        maxTokensInput.Change("4096");
        Assert.Equal(4096, launcher.DistributedMaxTokens);

        // Worker role inputs (--port & --cache)
        var roleSelect = cut.FindAll("select.gs-select").First(s => s.InnerHtml.Contains("Coordinator (--role coordinator"));
        roleSelect.Change("worker");
        Assert.Equal("worker", launcher.DistributedRole);

        var workerPortInput = cut.FindAll("div.gs-runtime-param-field")
            .First(f => f.TextContent.Contains("Worker TCP Port"))
            .QuerySelector("input[type='number']")!;
        workerPortInput.Change("5099");
        Assert.Equal(5099, launcher.DistributedWorkerPort);

        var workerCacheInput = cut.FindAll("div.gs-runtime-param-field")
            .First(f => f.TextContent.Contains("Slice Cache"))
            .QuerySelector("input")!;
        workerCacheInput.Change(@"C:\cache\worker");
        Assert.Equal(@"C:\cache\worker", launcher.DistributedCacheDir);
        Assert.Contains("--port 5099", launcher.BuildDistributedCliArgs());
    }

    [Fact]
    public async Task CommandPalette_Shortcut_Opens_Filters_And_Closes_On_Escape()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("command-palette"));
        Assert.NotEmpty(cut.FindAll("div.gs-palette-card"));

        cut.Find("input.gs-palette-input").Input("Security");
        Assert.Contains("Security & API Keys", cut.Find("div.gs-palette-list").TextContent);

        await cut.InvokeAsync(() => cut.Instance.OnGlobalShortcut("escape"));
        Assert.Empty(cut.FindAll("div.gs-palette-card"));
    }

    [Fact]
    public async Task RemoteNodeProfiles_Add_Use_Remove_WorkAcrossSettingsAndCockpit()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenSettingsModal("cluster");
        var cut = await bunit.RenderSettledStudioAsync();

        cut.Find("[data-testid='legacy-cluster-toggle']").Click();
        cut.Find("input[placeholder*='Node name']").Change("Lab Node 1");
        cut.Find("input[placeholder*='Endpoint URL']").Change("http://192.0.2.77:8080/v1");
        cut.Find("input[placeholder*='Model ID']").Change("qwen2.5-coder-14b");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add Node").Click();

        Assert.Single(state.RemoteNodes);
        Assert.Equal("Lab Node 1", state.RemoteNodes[0].Name);

        cut.Find("button.gs-modal-close-btn").Click();
        state.OpenRightPanel("telemetry");
        cut.Render();
        Assert.Contains("Lab Node 1", cut.Markup);
    }

    [Fact]
    public async Task ToolApprovalBanner_DisplaysPendingApproval_And_Resolves()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        var approvalTask = state.RequestToolApprovalAsync("write_file", "path: foo.cs", "+ new line", CancellationToken.None);
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("div.gs-approval-banner")));

        cut.Find("button.gs-btn-approve").Click();
        Assert.True(await approvalTask);
        Assert.Empty(cut.FindAll("div.gs-approval-banner"));
    }

    [Fact]
    public async Task SettingsModal_RemoteApiKeyVisibility_ModelPreset_TestConnection200_BackdropAndStopPropagation_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        var cut = await bunit.RenderSettledStudioAsync();

        cut.Find("button.gs-settings-trigger-btn").Click();
        cut.FindAll("button.gs-modal-nav-item")[1].Click();
        Assert.Equal("models", state.ActiveSettingsTab);

        // API Key password input appears for RemoteGemini
        cut.Find("#gsProviderSelect").Change(ModelServerProvider.RemoteGemini.ToString());
        var apiKeyInput = cut.Find("input[type='password']");
        apiKeyInput.Change("test-session-value");
        Assert.Equal("test-session-value", state.ApiKey);

        // Switching back to LocalOllama hides API Key input
        cut.Find("#gsProviderSelect").Change(ModelServerProvider.LocalOllama.ToString());
        Assert.Empty(cut.FindAll("input[type='password']"));

        // Model preset selection updates SelectedModel
        var presetSelect = cut.Find("#gsPresetSelect");
        var presets = state.GetModelPresetsForProvider(ModelServerProvider.LocalOllama);
        if (presets.Count > 0)
        {
            presetSelect.Change(presets[0]);
            Assert.Equal(presets[0], state.SelectedModel);
        }

        // Valid Test Connection -> 200 OK -> success span
        cut.Find("#gsEndpointInput").Change("http://127.0.0.1:5055/v1");
        cut.Find("button.gs-btn-test-conn").Click();
        cut.WaitForAssertion(() => Assert.Contains("✓", cut.Markup));

        // Backdrop click closes modal
        cut.Find("div.gs-modal-backdrop").Click();
        Assert.Empty(cut.FindAll("div.gs-modal-card"));
    }

    [Fact]
    public async Task AgentsTeamTab_RendersWorkers_PqBadge_Controls_Probe_Reload_And_LastDispatch()
    {
        bool sawProbe = false;
        bool sawReload = false;
        var (ctx, state, _) = CreateStudioTestContext(req =>
        {
            string uri = req.RequestUri?.ToString() ?? "";
            string path = req.RequestUri?.AbsolutePath ?? "";
            if (uri.Contains("probe=1", StringComparison.OrdinalIgnoreCase)) sawProbe = true;
            if (path.EndsWith("/v1/team/reload", StringComparison.OrdinalIgnoreCase))
            {
                sawReload = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"team_name":"glacier-strix-swarm","members":4}""", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/v1/team/dispatch", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "ok": true,
                          "team": "glacier-strix-swarm",
                          "synthesize": true,
                          "worker_wall_ms": 3100.0,
                          "total_wall_ms": 6200.0,
                          "speedup": 2.63,
                          "tasks": [
                            {"id":"t1","member":"lead","ok":true,"latency_ms":2100.0,"content":"Lead"},
                            {"id":"t2","member":"beast-108","ok":true,"latency_ms":1850.0,"content":"Beast"}
                          ],
                          "synthesis": {"member":"beast-108","ok":true,"latency_ms":3100.0,"content":"Combined"},
                          "neuralese": {"mode":"shorthand","active":true,"char_saved_pct":66.0,"est_tokens_saved_pct":48.0,"wire_compression_ratio":1.18}
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }
            if (path.EndsWith("/v1/team", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "enabled": true,
                          "team_name": "glacier-strix-swarm",
                          "default_strategy": "fastest",
                          "default_neuralese": "shorthand",
                          "wire_bytes_saved_pct": 8.4,
                          "members": [
                            {"id":"lead","role":"lead","backend":"local","transport":"local","base_url":"http://192.0.2.200:8085","model":"qwen4-35b-a3b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":25.3,"wire_bytes_saved_pct":0.0},
                            {"id":"beast-108","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.108:8091","model":"qwen3.6-35b-a3b","enabled":true,"healthy":true,"in_flight":1,"max_concurrency":1,"ewma_tok_s":31.8,"wire_bytes_saved_pct":9.9},
                            {"id":"a7-177","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.177:8085","model":"gpt-oss-20b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":22.7,"wire_bytes_saved_pct":2.1},
                            {"id":"worker-101","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","base_url":"strixs://192.0.2.101:8085","model":"qwen4-35b-a3b","enabled":true,"healthy":true,"in_flight":0,"max_concurrency":1,"ewma_tok_s":15.1,"wire_bytes_saved_pct":14.2}
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var bunit = ctx;
        state.OpenRightPanel("agents");
        var cut = await bunit.RenderSettledStudioAsync();

        cut.WaitForAssertion(() =>
        {
            var tab = cut.Find("[data-testid='agents-team-tab']");
            Assert.Contains("glacier-strix-swarm", tab.TextContent);
            Assert.Contains("4/4 online", tab.TextContent);
            Assert.Contains("X25519+ML-KEM-768", tab.TextContent);
            Assert.Equal(4, cut.FindAll("[data-testid='strix-worker-card']").Count);
        });

        Assert.NotNull(cut.Find("[data-testid='strix-worker-card'][data-member-id='lead']"));
        var beastCard = cut.Find("[data-testid='strix-worker-card'][data-member-id='beast-108']");
        Assert.Contains("31.8 tok/s", beastCard.TextContent);
        Assert.Contains("PQ", beastCard.TextContent);

        // Agentic controls: Neuralese segmented pills, Synthesizer segmented pills, Team Dispatch & Tool Approval toggles
        cut.FindAll(".gs-segmented[aria-label='Neuralese mode'] button").First(b => b.TextContent.Trim() == "auto").Click();
        Assert.Equal("auto", state.StrixNeuraleseMode);
        cut.FindAll(".gs-segmented[aria-label='Neuralese mode'] button").First(b => b.TextContent.Trim() == "off").Click();
        Assert.Equal("off", state.StrixNeuraleseMode);
        cut.FindAll(".gs-segmented[aria-label='Neuralese mode'] button").First(b => b.TextContent.Trim() == "shorthand").Click();
        Assert.Equal("shorthand", state.StrixNeuraleseMode);

        cut.FindAll(".gs-segmented[aria-label='Synthesizer selection'] button").First(b => b.TextContent.Trim() == "lead").Click();
        Assert.Equal("lead", state.StrixSynthesizer);
        cut.FindAll(".gs-segmented[aria-label='Synthesizer selection'] button").First(b => b.TextContent.Trim() == "fastest").Click();
        Assert.Equal("fastest", state.StrixSynthesizer);

        cut.Find("input[aria-label='Allow Autonomous Team Dispatch']").Change(false);
        Assert.False(state.AllowAutonomousTeamDispatch);
        cut.Find("input[aria-label='Allow Autonomous Team Dispatch']").Change(true);
        Assert.True(state.AllowAutonomousTeamDispatch);

        // Probe & Reload buttons
        cut.Find("[data-testid='strix-probe-btn']").Click();
        cut.WaitForAssertion(() => Assert.True(sawProbe));

        cut.Find("[data-testid='strix-reload-btn']").Click();
        cut.WaitForAssertion(() => Assert.True(sawReload));

        // Parallel dispatch card appears with speedup and Neuralese savings
        await state.RunManualTeamDispatchAsync(
            [new StrixTeamTaskInput { Id = "t1", Prompt = "Analyze architecture" }]);
        cut.WaitForAssertion(() =>
        {
            var card = cut.Find("[data-testid='strix-last-dispatch']");
            Assert.Contains("2.63×", card.TextContent);
            Assert.Contains("-48% tokens", card.TextContent);
            Assert.Contains("-66% chars", card.TextContent);
            Assert.Contains("1.18× wire", card.TextContent);
        });
    }

    [Fact]
    public async Task SettingsClusterTab_StrixTeamSettings_Probe_Reload_And_LegacyCollapse_Work()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;
        state.OpenSettingsModal("cluster");
        var cut = await bunit.RenderSettledStudioAsync();

        // Primary Strix Team section visible; legacy section collapsed by default
        Assert.NotNull(cut.Find("[data-testid='strix-settings-section']"));
        var legacyToggle = cut.Find("[data-testid='legacy-cluster-toggle']");
        Assert.Equal("false", legacyToggle.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll("div.gs-runtime-cli-preview"));

        // Edit Strix Team settings
        cut.Find("[data-testid='strix-endpoint-input']").Change("http://192.0.2.200:8085");
        Assert.Equal("http://192.0.2.200:8085", state.StrixTeamEndpoint);

        cut.Find("[data-testid='strix-neuralese-select']").Change("auto");
        Assert.Equal("auto", state.StrixNeuraleseMode);

        cut.Find("[data-testid='strix-synthesizer-select']").Change("lead");
        Assert.Equal("lead", state.StrixSynthesizer);

        cut.Find("#strixHedgeInput").Change("500");
        Assert.Equal(500, state.StrixHedgeMs);

        // Probe & Hot-Reload give inline feedback
        cut.Find("[data-testid='strix-probe-settings-btn']").Click();
        cut.WaitForAssertion(() => Assert.Contains("4/4 nodes healthy", cut.Find("[data-testid='strix-settings-section']").TextContent));

        cut.Find("[data-testid='strix-reload-settings-btn']").Click();
        cut.WaitForAssertion(() => Assert.Contains("Reloaded team.json", cut.Find("[data-testid='strix-settings-section']").TextContent));

        // Toggle disabled & re-enabled
        cut.Find("[data-testid='strix-enabled-toggle']").Change(false);
        Assert.False(state.StrixTeamEnabled);
        cut.Find("[data-testid='strix-enabled-toggle']").Change(true);
        Assert.True(state.StrixTeamEnabled);

        // Expand legacy Glacier.Cluster & Remote Nodes section
        cut.Find("[data-testid='legacy-cluster-toggle']").Click();
        Assert.Equal("true", cut.Find("[data-testid='legacy-cluster-toggle']").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll("div.gs-runtime-cli-preview"));
    }

    [Fact]
    public void MessageTurnCard_PlanAndSuccessfulTools_CollapseByDefault_FailedAutoExpands()
    {
        var (ctx, state, _) = CreateStudioTestContext();
        using var bunit = ctx;

        var msg = new ChatMessage
        {
            Role = "assistant",
            Content = "Review complete.",
            ExecutionPlan = "1. Inspect files",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    ToolName = "list_directory",
                    ArgumentsJson = """{"path":"CurlTools.Cli"}""",
                    ResultOutput = "Program.cs",
                    IsSuccess = true,
                    Duration = TimeSpan.FromMilliseconds(4)
                },
                new AgentToolCallRecord
                {
                    ToolName = "read_file",
                    ArgumentsJson = """{"path":"missing.cs"}""",
                    ResultOutput = "File not found",
                    IsSuccess = false,
                    Duration = TimeSpan.FromMilliseconds(2)
                }
            ]
        };

        var turn = new DisplayTurn("assistant", [msg]);
        var cut = bunit.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, turn)
            .Add(p => p.IsLastTurn, true));

        // Execution Plan + successful tool collapse into outer steps group; failed tool stays outside and auto-expands
        var stepsGroup = cut.Find("[data-testid='steps-group']");
        Assert.Contains("2 steps", stepsGroup.TextContent);
        Assert.Contains("Plan", stepsGroup.TextContent);
        Assert.Contains("1 list_directory", stepsGroup.TextContent);
        Assert.Empty(cut.FindAll("[data-testid='steps-group-body']"));
        Assert.Empty(cut.FindAll(".gs-plan-body"));
        Assert.Single(cut.FindAll(".gs-tool-call-details")); // only the failed tool
        Assert.Contains("File not found", cut.Find(".gs-tool-call-details").TextContent);

        // Level 1 click: open outer steps group — nested plan and successful tool start collapsed (▸)
        cut.Find("[data-testid='steps-group-header']").Click();
        Assert.Single(cut.FindAll("[data-testid='steps-group-body']"));
        Assert.Empty(cut.FindAll(".gs-plan-body"));
        Assert.Single(cut.FindAll(".gs-tool-call-details")); // failed tool still expanded, nested ok tool still collapsed
        Assert.Contains("CurlTools.Cli", cut.Find(".gs-tool-arg-preview").TextContent);

        // Level 2 click: expand nested Plan and successful tool inside the opened group
        cut.Find(".gs-plan-header").Click();
        Assert.Single(cut.FindAll(".gs-plan-body"));

        cut.FindAll(".gs-tool-call-header")[0].Click();
        Assert.Equal(2, cut.FindAll(".gs-tool-call-details").Count);

        // AutoExpandToolCards = true expands single successful tool by default on fresh render
        state.AutoExpandToolCards = true;
        var freshTool = new AgentToolCallRecord
        {
            ToolName = "list_directory",
            ArgumentsJson = """{"path":"src"}""",
            ResultOutput = "App.cs",
            IsSuccess = true
        };
        var freshTurn = new DisplayTurn("assistant", [new ChatMessage { Role = "assistant", ToolCalls = [freshTool] }]);
        var cutAuto = bunit.RenderComponent<MessageTurnCard>(ps => ps.Add(p => p.Turn, freshTurn));
        Assert.Single(cutAuto.FindAll(".gs-tool-call-details"));
        Assert.Empty(cutAuto.FindAll("[data-testid='steps-group']"));
    }

    [Fact]
    public void MessageTurnCard_ConsecutiveStepsAcrossMessages_SubCollapseAndBreakOnNarration()
    {
        var (ctx, _, _) = CreateStudioTestContext();
        using var bunit = ctx;

        var msg1 = new ChatMessage
        {
            Role = "assistant",
            ExecutionPlan = "1. Phase 1\n2. Phase 2",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    ToolName = "list_directory",
                    ArgumentsJson = """{"path":"."}""",
                    ResultOutput = "CurlTools.slnx",
                    IsSuccess = true,
                    Duration = TimeSpan.FromMilliseconds(16)
                }
            ],
            Content = "I'll start by exploring the workspace."
        };
        var msg2 = new ChatMessage
        {
            Role = "assistant",
            ToolCalls =
            [
                new AgentToolCallRecord { ToolName = "list_directory", ArgumentsJson = """{"path":"Core"}""", ResultOutput = "Interfaces/", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(3) },
                new AgentToolCallRecord { ToolName = "list_directory", ArgumentsJson = """{"path":"Cli"}""", ResultOutput = "Program.cs", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(1) },
                new AgentToolCallRecord { ToolName = "list_directory", ArgumentsJson = """{"path":"Tests"}""", ResultOutput = "Tests.csproj", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(1) }
            ]
        };
        var msg3 = new ChatMessage
        {
            Role = "assistant",
            ToolCalls =
            [
                new AgentToolCallRecord { ToolName = "read_file", ArgumentsJson = """{"path":"Core/A.cs"}""", ResultOutput = "interface IA {}", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(5) },
                new AgentToolCallRecord { ToolName = "read_file", ArgumentsJson = """{"path":"Core/B.cs"}""", ResultOutput = "interface IB {}", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(4) },
                new AgentToolCallRecord { ToolName = "read_file", ArgumentsJson = """{"path":"Core/C.cs"}""", ResultOutput = "interface IC {}", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(2) },
                new AgentToolCallRecord { ToolName = "read_file", ArgumentsJson = """{"path":"Core/D.cs"}""", ResultOutput = "interface ID {}", IsSuccess = true, Duration = TimeSpan.FromMilliseconds(2) }
            ],
            Content = "Final review."
        };

        var turn = new DisplayTurn("assistant", [msg1, msg2, msg3]);
        var cut = bunit.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, turn)
            .Add(p => p.IsLastTurn, true));

        var groups = cut.FindAll("[data-testid='steps-group']");
        Assert.Equal(2, groups.Count);
        Assert.Contains("2 steps", groups[0].TextContent);
        Assert.Contains("Plan", groups[0].TextContent);
        Assert.Contains("7 steps", groups[1].TextContent);
        Assert.Contains("3 list_directory", groups[1].TextContent);
        Assert.Contains("4 read_file", groups[1].TextContent);

        var bubbles = cut.FindAll(".gs-message-bubble");
        Assert.Equal(2, bubbles.Count);
        Assert.Contains("exploring the workspace", bubbles[0].TextContent);
        Assert.Contains("Final review", bubbles[1].TextContent);

        // Both groups start collapsed; clicking Group 2 expands 7 collapsed child steps
        Assert.Empty(cut.FindAll("[data-testid='steps-group-body']"));
        cut.FindAll("[data-testid='steps-group-header']")[1].Click();

        var groupBody = cut.Find("[data-testid='steps-group-body']");
        Assert.Equal(7, groupBody.QuerySelectorAll(".gs-tool-call-card").Length);
        Assert.Empty(cut.FindAll(".gs-tool-call-details"));

        // Expanding one nested tool inside Group 2 opens only that card
        groupBody.QuerySelectorAll(".gs-tool-call-header")[0].Click();
        Assert.Single(cut.FindAll(".gs-tool-call-details"));
    }

    [Fact]
    public void MessageTurnCard_PendingTool_StaysOutsideCollapsedStepsGroupWithPendingIndicator()
    {
        var (ctx, _, _) = CreateStudioTestContext();
        using var bunit = ctx;

        var msg = new ChatMessage
        {
            Role = "assistant",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    ToolName = "read_file",
                    ArgumentsJson = """{"path":"A.cs"}""",
                    ResultOutput = "class A {}",
                    IsSuccess = true,
                    IsPending = false,
                    Duration = TimeSpan.FromMilliseconds(5)
                },
                new AgentToolCallRecord
                {
                    ToolName = "read_file",
                    ArgumentsJson = """{"path":"B.cs"}""",
                    ResultOutput = "class B {}",
                    IsSuccess = true,
                    IsPending = false,
                    Duration = TimeSpan.FromMilliseconds(4)
                },
                new AgentToolCallRecord
                {
                    ToolName = "write_file",
                    ArgumentsJson = """{"path":"C.cs","content":"class C {}"}""",
                    IsSuccess = true,
                    IsPending = true
                }
            ]
        };

        var turn = new DisplayTurn("assistant", [msg]);
        var cut = bunit.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, turn)
            .Add(p => p.IsLastTurn, true));

        var stepsGroup = cut.Find("[data-testid='steps-group']");
        Assert.Contains("2 steps", stepsGroup.TextContent);
        Assert.DoesNotContain("write_file", stepsGroup.TextContent);

        var pendingCard = cut.Find(".gs-tool-call-card.pending");
        Assert.NotNull(pendingCard.QuerySelector(".gs-tool-status-dot.pending"));
        Assert.Contains("write_file", pendingCard.TextContent);
        Assert.Contains("running…", pendingCard.TextContent);
    }
}
