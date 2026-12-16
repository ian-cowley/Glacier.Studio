namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Agent.Llm;
using Glacier.Studio.Components.Chat;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public class StudioHarnessHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public StudioHarnessHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_harness_hardening_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void TruncateCommandOutput_PreservesShort_AndTruncatesHugeWithHeadAndTail()
    {
        Assert.Equal("", GlacierAgentEngine.TruncateCommandOutput(null));
        Assert.Equal("Build succeeded.", GlacierAgentEngine.TruncateCommandOutput("Build succeeded."));

        string head = "HEAD_MARKER:" + new string('A', 75_000);
        string tail = new string('Z', 75_000) + ":TAIL_MARKER";
        string huge = head + tail;

        string truncated = GlacierAgentEngine.TruncateCommandOutput(huge, maxChars: 12000);

        Assert.True(truncated.Length < 12300, $"Expected truncated output near 12k chars, got {truncated.Length}");
        Assert.StartsWith("HEAD_MARKER:", truncated);
        Assert.EndsWith(":TAIL_MARKER", truncated);
        Assert.Contains($"[truncated {huge.Length - 12000} chars of command output]", truncated);
    }

    [Fact]
    public void StripLeakedToolCallMarkup_RemovesXmlAndDanglingTags_PreservesProse()
    {
        string raw = "Summary before.\n<function=run_command>\n<parameter=command>dotnet new xunit</parameter>\n</function>\n</tool_call>\n<tool_call>{\"name\":\"list_directory\"}</tool_call>\nSummary after.";

        string cleaned = GlacierAgentEngine.StripLeakedToolCallMarkup(raw);

        Assert.Equal("Summary before.\n\nSummary after.", cleaned);
        Assert.DoesNotContain("<function=", cleaned);
        Assert.DoesNotContain("</tool_call>", cleaned);
    }

    [Fact]
    public void ExtractToolCallsFromContent_ParsesBareQwenFunctionBlock_AndCleansTrailingTag()
    {
        string raw = "\n<function=run_command>\n<parameter=command>\ndotnet build\n</parameter>\n</function>\n</tool_call>";

        var (calls, cleaned) = GlacierAgentEngine.ExtractToolCallsFromContent(raw);

        var call = Assert.Single(calls);
        Assert.Equal("run_command", call.Name);
        Assert.Contains("dotnet build", call.Arguments);
        Assert.Equal("", cleaned);
    }

    [Fact]
    public void StudioState_MaxAgentTurns_DefaultsTo50_AndAllowsUpTo250()
    {
        var state = new GlacierStudioState(_tempDir);

        Assert.Equal(50, state.MaxAgentTurns);

        state.MaxAgentTurns = 250;
        Assert.Equal(250, state.MaxAgentTurns);

        state.MaxAgentTurns = 300;
        Assert.Equal(250, state.MaxAgentTurns);
    }

    [Fact]
    public async Task ToolApprovalBanner_ApproveAllAuto_ResolvesTrue_AndDisablesRequireApproval()
    {
        using var ctx = new TestContext();
        var state = new GlacierStudioState(_tempDir)
        {
            RequireDestructiveApproval = true
        };
        state.HasUiApprovalSubscriber = true;
        ctx.Services.AddSingleton(state);

        var cut = ctx.RenderComponent<ToolApprovalBanner>();
        var approvalTask = state.RequestToolApprovalAsync("run_command", "dotnet build", null, CancellationToken.None);
        cut.SetParametersAndRender(parameters => parameters.Add(p => p.StateTick, 1));

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("button.gs-btn-approve-auto")));
        cut.Find("button.gs-btn-approve-auto").Click();
        cut.SetParametersAndRender(parameters => parameters.Add(p => p.StateTick, 2));

        Assert.True(await approvalTask);
        Assert.False(state.RequireDestructiveApproval);
        Assert.Empty(cut.FindAll("div.gs-approval-banner"));
    }

    [Fact]
    public void BuildMessagesPayload_PinsActiveUserPrompt_EvenAfter90ToolTurns()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            Provider = ModelServerProvider.LocalGlacierInference,
            IsAgentMode = true
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = "PINNED_CHRONODAG_SPEC_REQUEST" });
        for (int i = 0; i < 45; i++)
        {
            string tcId = $"call_{i}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = tcId,
                        ToolName = "list_directory",
                        ArgumentsJson = $"{{\"path\":\"dir_{i}\"}}"
                    }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = tcId,
                ToolName = "list_directory",
                Content = $"entry_{i}"
            });
        }

        var payload = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false);

        Assert.Equal("system", payload[0]["role"]?.GetValue<string>());
        Assert.Equal("user", payload[1]["role"]?.GetValue<string>());
        Assert.Equal("PINNED_CHRONODAG_SPEC_REQUEST", payload[1]["content"]?.GetValue<string>());

        bool hasActiveAssistantToolCalls = false;
        foreach (var msg in payload)
        {
            string role = msg["role"]?.GetValue<string>() ?? "";
            if (role == "assistant")
            {
                hasActiveAssistantToolCalls = msg["tool_calls"] is System.Text.Json.Nodes.JsonArray arr && arr.Count > 0;
            }
            else if (role == "tool")
            {
                Assert.True(hasActiveAssistantToolCalls, "Tool message must be preceded by an assistant tool_calls entry.");
            }
            else
            {
                hasActiveAssistantToolCalls = false;
            }
        }
    }

    [Fact]
    public void BuildMessagesPayload_DoesNotDuplicateToolCallsIntoAssistantContent()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            Provider = ModelServerProvider.LocalGlacierInference,
            IsAgentMode = true
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Build ChronoDAG" });
        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    Id = "call_once",
                    ToolName = "write_file",
                    ArgumentsJson = "{\"path\":\"a.cs\",\"content\":\"class A {}\"}"
                }
            ]
        });
        session.Messages.Add(new ChatMessage
        {
            Role = "tool",
            ToolCallId = "call_once",
            ToolName = "write_file",
            Content = "Wrote a.cs"
        });

        var payload = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false);
        var assistantMsg = payload.First(m => m["role"]?.GetValue<string>() == "assistant");

        Assert.Null(assistantMsg["content"]?.GetValue<string>());
        Assert.NotNull(assistantMsg["tool_calls"]);
        string serialized = assistantMsg.ToJsonString();
        Assert.DoesNotContain("<tool_call>", serialized);
    }

    [Fact]
    public void StudioState_MaxTokens_DefaultsTo16384_AndPersistsToPreferences()
    {
        var state = new GlacierStudioState(_tempDir);
        Assert.Equal(16384, state.MaxTokens);

        state.MaxTokens = 24576;
        Assert.Equal(24576, state.MaxTokens);

        var reloaded = new GlacierStudioState(_tempDir);
        Assert.Equal(24576, reloaded.MaxTokens);
    }

    [Fact]
    public void BuildMessagesPayload_PreservesByteIdenticalPrefixAcrossToolTurns()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            Provider = ModelServerProvider.LocalGlacierInference,
            IsAgentMode = true
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Build ChronoDAG" });

        List<string>? prevSerialized = null;
        for (int turn = 1; turn <= 6; turn++)
        {
            session.WorkingMemory.AddTrace($"Ran command turn {turn}");
            session.WorkingMemory.RecordFact($"Created file_{turn}.cs");

            string tcId = $"call_turn_{turn}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = tcId,
                        ToolName = "read_file",
                        ArgumentsJson = $"{{\"path\":\"file_{turn}.cs\"}}"
                    }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = tcId,
                ToolName = "read_file",
                Content = $"FILE_{turn}_" + new string('X', 2000)
            });

            var payload = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false);
            var serialized = payload.Select(m => m.ToJsonString()).ToList();

            if (prevSerialized != null)
            {
                for (int k = 0; k < prevSerialized.Count; k++)
                {
                    Assert.Equal(prevSerialized[k], serialized[k]);
                }
            }

            prevSerialized = serialized;
        }

        var synthPayload = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: true);
        string synthSystem = synthPayload[0]["content"]?.GetValue<string>() ?? "";
        Assert.Contains("Created file_6.cs", synthSystem);
    }

    [Fact]
    public void HasRepeatingToolCycle_DetectsOscillatingLoops_AndAllowsProgress()
    {
        Assert.True(GlacierAgentEngine.HasRepeatingToolCycle(["A", "B", "A", "B"]));
        Assert.True(GlacierAgentEngine.HasRepeatingToolCycle(["X", "A", "B", "C", "A", "B", "C"]));
        Assert.True(GlacierAgentEngine.HasRepeatingToolCycle(["A", "A", "A"]));

        Assert.False(GlacierAgentEngine.HasRepeatingToolCycle(["A", "A"]));
        Assert.False(GlacierAgentEngine.HasRepeatingToolCycle(["A", "B", "A", "C"]));
        Assert.False(GlacierAgentEngine.HasRepeatingToolCycle(["A", "B", "C"]));
    }

    [Fact]
    public void BuildMessagesPayload_KeepsSystemImmutableEvenPastEvictionThreshold()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            Provider = ModelServerProvider.LocalGlacierInference,
            IsAgentMode = true
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = "PINNED_PAST_160_SPEC" });
        for (int i = 0; i < 85; i++)
        {
            string tcId = $"call_evict_{i}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = tcId,
                        ToolName = "list_directory",
                        ArgumentsJson = $"{{\"path\":\"d_{i}\"}}"
                    }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = tcId,
                ToolName = "list_directory",
                Content = $"out_{i}"
            });
            session.WorkingMemory.RecordFact($"Fact_{i}");
        }

        var payload1 = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false);
        string sys1 = payload1[0]["content"]?.GetValue<string>() ?? "";
        Assert.Equal("user", payload1[1]["role"]?.GetValue<string>());
        Assert.Equal("PINNED_PAST_160_SPEC", payload1[1]["content"]?.GetValue<string>());
        Assert.Contains("Fact_84", sys1);

        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "",
            ToolCalls =
            [
                new AgentToolCallRecord
                {
                    Id = "call_evict_next",
                    ToolName = "list_directory",
                    ArgumentsJson = "{\"path\":\"d_next\"}"
                }
            ]
        });
        session.Messages.Add(new ChatMessage
        {
            Role = "tool",
            ToolCallId = "call_evict_next",
            ToolName = "list_directory",
            Content = "out_next"
        });
        session.WorkingMemory.RecordFact("Fact_85");

        var payload2 = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false, pinnedSystemPrompt: sys1);
        string sys2 = payload2[0]["content"]?.GetValue<string>() ?? "";

        Assert.Equal(sys1, sys2);
        Assert.Equal("PINNED_PAST_160_SPEC", payload2[1]["content"]?.GetValue<string>());
    }

    [Fact]
    public void StudioState_DefaultSession_InheritsPersistedActiveWorkspaceRootOnReload()
    {
        string projectDir = Path.Combine(Path.GetTempPath(), "glacier_proj_reload_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(projectDir);
        try
        {
            var initial = new GlacierStudioState(_tempDir);
            Assert.True(initial.SwitchProject(projectDir));

            var reloaded = new GlacierStudioState(_tempDir);
            Assert.Equal(projectDir, reloaded.ActiveWorkspaceRoot);
            Assert.Equal(projectDir, reloaded.ActiveSession.WorkspaceRoot);
        }
        finally
        {
            try
            {
                if (Directory.Exists(projectDir))
                    Directory.Delete(projectDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void BuildMessagesPayload_LocalModel_IncludesUpfrontTeamDispatchGuidance()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            Provider = ModelServerProvider.LocalGlacierInference,
            IsAgentMode = true,
            StrixTeamEnabled = true,
            AllowAutonomousTeamDispatch = true
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Build ChronoDAG" });

        var payload = engine.BuildMessagesPayload(session, _tempDir, isSynthesisTurn: false);
        string sys = payload[0]["content"]?.GetValue<string>() ?? "";

        Assert.Contains("team_dispatch", sys);
        Assert.Contains("upfront", sys);
    }

    [Fact]
    public async Task ConsoleService_AgentCommand_TimesOutAndKillsProcessTree()
    {
        using var console = new GlacierConsoleService(_tempDir);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var (exitCode, output) = await console.ExecuteCommandAsync(
            "Start-Sleep -Seconds 15",
            source: "AGENT",
            timeout: TimeSpan.FromMilliseconds(500));
        sw.Stop();

        Assert.Equal(-1, exitCode);
        Assert.Contains("timed out", output, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"Expected timeout cleanup under 8s, got {sw.Elapsed}");
    }

    [Fact]
    public void ResolveFastCompactorTarget_UsesDiscoveredPeerWhenStrixTeamDisabled_AndRespectsDisableFlag()
    {
        var state = new GlacierStudioState(_tempDir)
        {
            EndpointUrl = "http://192.168.1.200:8085/v1",
            SelectedModel = "lead",
            StrixTeamEnabled = false,
            DisablePeerCompactorOffload = false,
            TeamStatus = new StrixTeamStatus
            {
                Ok = true,
                Members =
                [
                    new StrixTeamMemberStatus { Id = "lead", Role = "lead", Enabled = true, Healthy = true },
                    new StrixTeamMemberStatus { Id = "a7-177", Role = "worker", Enabled = true, Healthy = true }
                ]
            }
        };
        using var http = new HttpClient();
        using var console = new GlacierConsoleService(_tempDir);
        using var engine = new GlacierAgentEngine(http, state, console, new GlacierDocTreePreviewService(_tempDir), new GlacierMcpManager());

        var (_, peerModel, isPeer) = engine.ResolveFastCompactorTarget();
        Assert.True(isPeer);
        Assert.Equal("a7-177", peerModel);

        state.DisablePeerCompactorOffload = true;
        var (_, fallbackModel, isPeerDisabled) = engine.ResolveFastCompactorTarget();
        Assert.False(isPeerDisabled);
        Assert.Equal("lead", fallbackModel);
    }

    [Fact]
    public async Task AgentEngine_FailingBuildOrTestEscalatesDraftToHigh_AndRestoresOnCleanPass()
    {
        var escalateHandler = new ScriptedToolHttpHandler();
        escalateHandler.EnqueueToolCall("call_f1", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-A\"}");
        escalateHandler.EnqueueToolCall("call_f2", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-B\"}");
        escalateHandler.EnqueueToolCall("call_pass", "run_command", "{\"command\":\"echo Passed! dotnet test\"}");
        escalateHandler.EnqueueText("All tests fixed.");

        using var console1 = new GlacierConsoleService(_tempDir);
        var state1 = new GlacierStudioState(_tempDir)
        {
            EndpointUrl = "http://127.0.0.1:19511/v1",
            SelectedModel = "lead",
            ReasoningEffort = "draft",
            IsAgentMode = true,
            RequireDestructiveApproval = false,
            DisableLocalFallback = true
        };
        using var engine1 = new GlacierAgentEngine(
            new HttpClient(escalateHandler),
            state1,
            console1,
            new GlacierDocTreePreviewService(_tempDir),
            new GlacierMcpManager(_tempDir),
            enableRoutineRunner: false);

        await engine1.ProcessUserMessageAsync("Fix tests", isScheduled: false);

        Assert.Equal(4, escalateHandler.ReasoningEfforts.Count);
        Assert.Equal("draft", escalateHandler.ReasoningEfforts[0]);
        Assert.Equal("high", escalateHandler.ReasoningEfforts[1]);
        Assert.Equal("high", escalateHandler.ReasoningEfforts[2]);
        Assert.Equal("draft", escalateHandler.ReasoningEfforts[3]);
        Assert.Contains(console1.Logs, l => l.Message.Contains("[AdaptiveEffort] Escalated reasoning_effort 'draft' -> 'high'", StringComparison.Ordinal));
        Assert.Contains(console1.Logs, l => l.Message.Contains("[AdaptiveEffort] Restored reasoning_effort 'high' -> 'draft'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AgentEngine_RotatingFailingCommands_EscalateAndRestoreOrHaltAt6()
    {
        var handler = new ScriptedToolHttpHandler();
        handler.EnqueueToolCall("c1", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-A\"}");
        handler.EnqueueToolCall("c2", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-B\"}");
        handler.EnqueueToolCall("c3", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-C\"}");
        handler.EnqueueToolCall("c4", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-D\"}");
        handler.EnqueueToolCall("c5", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-E\"}");
        handler.EnqueueToolCall("c6", "run_command", "{\"command\":\"dotnet test --nonexistent-filter-F\"}");
        handler.EnqueueText("Stopped cleanly at cumulative stall limit 6.");

        using var console = new GlacierConsoleService(_tempDir);
        var state = new GlacierStudioState(_tempDir)
        {
            EndpointUrl = "http://127.0.0.1:19512/v1",
            SelectedModel = "lead",
            ReasoningEffort = "draft",
            IsAgentMode = true,
            RequireDestructiveApproval = false,
            DisableLocalFallback = true
        };
        using var engine = new GlacierAgentEngine(
            new HttpClient(handler),
            state,
            console,
            new GlacierDocTreePreviewService(_tempDir),
            new GlacierMcpManager(_tempDir),
            enableRoutineRunner: false);

        await engine.ProcessUserMessageAsync("Run tests", isScheduled: false);

        Assert.Equal(7, handler.ReasoningEfforts.Count);
        Assert.Equal("draft", handler.ReasoningEfforts[0]);
        Assert.All(handler.ReasoningEfforts.Skip(1), e => Assert.Equal("high", e));
        Assert.Contains(console.Logs, l => l.Message.Contains("Cumulative zero-edit failing run_command limit (#6)", StringComparison.Ordinal));
        Assert.Contains(console.Logs, l => l.Message.Contains("[AdaptiveEffort] Escalated reasoning_effort 'draft' -> 'high'", StringComparison.Ordinal));
    }

    private sealed class ScriptedToolHttpHandler : HttpMessageHandler
    {
        private readonly Queue<string> _sseResponses = new();
        public List<string?> ReasoningEfforts { get; } = new();

        public void EnqueueToolCall(string callId, string toolName, string argsJson)
        {
            string chunk = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new
                        {
                            tool_calls = new[]
                            {
                                new { index = 0, id = callId, function = new { name = toolName, arguments = argsJson } }
                            }
                        }
                    }
                },
                usage = new { prompt_tokens = 50, completion_tokens = 12, total_tokens = 62 }
            });
            _sseResponses.Enqueue($"data: {chunk}\n\ndata: [DONE]\n\n");
        }

        public void EnqueueText(string text)
        {
            string chunk = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = text } } },
                usage = new { prompt_tokens = 50, completion_tokens = 10, total_tokens = 60 }
            });
            _sseResponses.Enqueue($"data: {chunk}\n\ndata: [DONE]\n\n");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                string body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                string? effort = doc.RootElement.TryGetProperty("reasoning_effort", out var p) ? p.GetString() : null;
                ReasoningEfforts.Add(effort);
            }

            string sse = _sseResponses.Count > 0 ? _sseResponses.Dequeue() : "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
