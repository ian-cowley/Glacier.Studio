namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public class GlacierAgentEngineTests
{
    [Fact]
    public async Task SlashCommand_Help_ReturnsCommandCatalog()
    {
        var (engine, state, _) = CreateTestEngine();

        await engine.ProcessUserMessageAsync("/help");

        var session = state.ActiveSession;
        Assert.True(session.Messages.Count >= 2); // User prompt + Assistant response
        var assistantMsg = session.Messages.Last();
        Assert.Equal("assistant", assistantMsg.Role);
        Assert.Contains("Glacier Studio Slash Commands", assistantMsg.Content);
        Assert.Contains("/help", assistantMsg.Content);
        Assert.Contains("/reset", assistantMsg.Content);
        Assert.Contains("/clear", assistantMsg.Content);
        Assert.Contains("/status", assistantMsg.Content);
        Assert.Contains("/mcp", assistantMsg.Content);
        Assert.Contains("/compact", assistantMsg.Content);
        Assert.Contains("/btw", assistantMsg.Content);
        Assert.Contains("/browser", assistantMsg.Content);
        Assert.Contains("/grill-me", assistantMsg.Content);
        Assert.Contains("/runtimes", assistantMsg.Content);
    }

    [Fact]
    public async Task SlashCommand_Status_ReturnsSessionAndModelStatus()
    {
        var (engine, state, _) = CreateTestEngine();
        state.SelectedModel = "Glacier-Grandmaster-7B-Q4_K_M";
        state.Provider = ModelServerProvider.LocalGlacierInference;

        await engine.ProcessUserMessageAsync("/status");

        var session = state.ActiveSession;
        var assistantMsg = session.Messages.Last();
        Assert.Equal("assistant", assistantMsg.Role);
        Assert.Contains("Glacier Studio Status", assistantMsg.Content);
        Assert.DoesNotContain("📊", assistantMsg.Content);
        Assert.Contains("Glacier-Grandmaster-7B-Q4_K_M", assistantMsg.Content);
        Assert.Contains("LocalGlacierInference", assistantMsg.Content);
        Assert.Contains(session.Id, assistantMsg.Content);
    }

    [Fact]
    public async Task SlashCommand_ResetAndClear_ResetsSessionAndWorkingMemory()
    {
        var (engine, state, _) = CreateTestEngine();
        var session = state.ActiveSession;

        // Seed messages and working memory
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Test query 1" });
        session.Messages.Add(new ChatMessage { Role = "assistant", Content = "Test answer 1" });
        session.WorkingMemory.EstablishedFacts.Add("Fact 1");
        session.WorkingMemory.InspectedFiles["test.cs"] = "summary 1";

        Assert.True(session.Messages.Count >= 2);
        Assert.NotEmpty(session.WorkingMemory.EstablishedFacts);

        // Execute /reset
        await engine.ProcessUserMessageAsync("/reset");

        Assert.Single(session.Messages); // Only the reset confirmation message
        Assert.Empty(session.WorkingMemory.EstablishedFacts);
        Assert.Empty(session.WorkingMemory.InspectedFiles);
        Assert.Contains("cleared", session.Messages[0].Content, StringComparison.OrdinalIgnoreCase);

        // Seed again and test /clear
        session.Messages.Add(new ChatMessage { Role = "user", Content = "Test query 2" });
        session.WorkingMemory.EstablishedFacts.Add("Fact 2");

        await engine.ProcessUserMessageAsync("/clear");
        Assert.Single(session.Messages);
        Assert.Empty(session.WorkingMemory.EstablishedFacts);
    }

    [Fact]
    public async Task SystemPrompt_InAgentMode_RegistersToolsAndGuidelines()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("I am ready to help.");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = true;

        await engine.ProcessUserMessageAsync("Analyze the codebase structure");

        Assert.NotEmpty(mockHttp.CapturedRequests);
        var firstRequest = mockHttp.CapturedRequests[0];
        using var doc = JsonDocument.Parse(firstRequest.Content);
        var root = doc.RootElement;

        // Verify Chat messages structure
        var messages = root.GetProperty("messages");
        Assert.True(messages.GetArrayLength() >= 2);

        var systemMsg = messages[0];
        Assert.Equal("system", systemMsg.GetProperty("role").GetString());
        string systemContent = systemMsg.GetProperty("content").GetString() ?? "";

        Assert.Contains("Glacier Studio Autonomous Agent", systemContent);
        Assert.Contains("Zero Secrets Policy", systemContent);
        Assert.Contains("AVAILABLE TOOLS", systemContent);
        Assert.Contains("run_command", systemContent);
        Assert.Contains("read_file", systemContent);
        Assert.Contains("write_file", systemContent);
        Assert.Contains("list_directory", systemContent);
        Assert.Contains("<tool_call>", systemContent);

        // Verify tool registration
        Assert.True(root.TryGetProperty("tools", out var toolsArray));
        Assert.True(toolsArray.GetArrayLength() > 0);
        Assert.Equal("auto", root.GetProperty("tool_choice").GetString());
    }

    [Fact]
    public async Task SystemPrompt_InNonAgentMode_DoesNotRegisterToolSchemas()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("Direct conversation response without tool calling.");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = false;

        await engine.ProcessUserMessageAsync("Tell me about .NET 10");

        Assert.NotEmpty(mockHttp.CapturedRequests);
        var firstRequest = mockHttp.CapturedRequests[0];
        using var doc = JsonDocument.Parse(firstRequest.Content);

        // In non-agent mode, tools payload must not be populated
        bool hasTools = doc.RootElement.TryGetProperty("tools", out var toolsElem) && toolsElem.GetArrayLength() > 0;
        Assert.False(hasTools, "Non-agent mode should not register tool calling schema.");
    }

    [Fact]
    public async Task ChatMlParsing_StripsTokensFromContent()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("<|im_start|>assistant\nArchitecture analysis completed successfully.<|im_end|><|endoftext|>");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = false;

        await engine.ProcessUserMessageAsync("Verify ChatML token stripping");

        var assistantMsg = state.ActiveSession.Messages.Last();
        Assert.Equal("assistant", assistantMsg.Role);
        Assert.DoesNotContain("<|im_start|>", assistantMsg.Content);
        Assert.DoesNotContain("<|im_end|>", assistantMsg.Content);
        Assert.DoesNotContain("<|endoftext|>", assistantMsg.Content);
        Assert.Contains("Architecture analysis completed successfully.", assistantMsg.Content);
    }

    [Fact]
    public async Task ChatMlParsing_ExtractsXmlToolCallsAndDispatchesTool()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_xml_list_").FullName;
        Directory.CreateDirectory(Path.Combine(tempWs, ".git"));
        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            // Turn 1: Model outputs XML tool call
            mockHttp.QueueResponse("Let me list the directory.\n<tool_call>{\"name\": \"list_directory\", \"arguments\": {\"path\": \"\"}}</tool_call>");
            // Turn 2: Model outputs final synthesis
            mockHttp.QueueResponse("I found all repository root items.");

            var state = new GlacierStudioState(tempWs) { IsAgentMode = true };
            var console = new GlacierConsoleService(tempWs);
            var docPreview = new GlacierDocTreePreviewService(tempWs);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, docPreview, new GlacierMcpManager());

            await engine.ProcessUserMessageAsync("List the workspace root items");

            var session = state.ActiveSession;
            // Turn 1 assistant message should have extracted tool call
            var turn1Assistant = session.Messages.FirstOrDefault(m => m.Role == "assistant" && m.ToolCalls.Count > 0);
            Assert.NotNull(turn1Assistant);
            Assert.Single(turn1Assistant.ToolCalls);
            Assert.Equal("list_directory", turn1Assistant.ToolCalls[0].ToolName);
            Assert.DoesNotContain("<tool_call>", turn1Assistant.Content);

            // A tool result message must be recorded in session history
            var toolMsg = session.Messages.FirstOrDefault(m => m.Role == "tool");
            Assert.NotNull(toolMsg);
            Assert.Contains(".git", toolMsg.Content);

            // Final assistant message must deliver synthesis
            var finalAssistant = session.Messages.Last();
            Assert.Equal("assistant", finalAssistant.Role);
            Assert.Contains("I found all repository root items.", finalAssistant.Content);
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ChatMlParsing_ExtractsMarkdownCodeBlockToolCalls()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.QueueResponse("Inspecting solution:\n```tool_call\n{\"name\": \"read_file\", \"arguments\": {\"path\": \"Glacier.Studio.slnx\"}}\n```");
        mockHttp.QueueResponse("File read complete.");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = true;

        await engine.ProcessUserMessageAsync("Check the solution structure");

        var session = state.ActiveSession;
        var toolAssistant = session.Messages.FirstOrDefault(m => m.Role == "assistant" && m.ToolCalls.Count > 0);
        Assert.NotNull(toolAssistant);
        Assert.Equal("read_file", toolAssistant.ToolCalls[0].ToolName);
        Assert.DoesNotContain("```tool_call", toolAssistant.Content);
    }

    [Fact]
    public async Task ReActTurnLoop_ExecutesMultiTurnToolExecutionAndReturnsFinalAnswer()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        // Turn 1: tool call
        mockHttp.QueueResponse("<tool_call>{\"name\": \"read_file\", \"arguments\": {\"path\": \"Glacier.Studio.slnx\"}}</tool_call>");
        // Turn 2: final answer
        mockHttp.QueueResponse("The solution contains Glacier.Studio and Glacier.Studio.Tests projects.");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = true;

        await engine.ProcessUserMessageAsync("What projects are in Glacier.Studio.slnx?");

        Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
        var session = state.ActiveSession;

        // Total messages: User prompt, Assistant turn 1 (tool call), Tool result, Assistant turn 2 (synthesis)
        Assert.True(session.Messages.Count >= 4);

        var toolMsg = session.Messages.First(m => m.Role == "tool");
        Assert.NotNull(toolMsg.Content);

        var finalMsg = session.Messages.Last();
        Assert.Equal("assistant", finalMsg.Role);
        Assert.Contains("Glacier.Studio.Tests", finalMsg.Content);
    }

    [Fact]
    public void CancelCurrentExecution_AbortsActiveLoopAndSetsStatus()
    {
        var (engine, state, _) = CreateTestEngine();

        engine.CancelCurrentExecution();

        Assert.Equal(AgentExecutionStatus.Cancelled, state.ExecutionStatus);
        Assert.Equal("Cancelled by user", state.StatusText);
    }

    [Fact]
    public async Task SlashCommand_Schedule_ExecutesDelayedCommandOnTimer()
    {
        var (engine, state, _) = CreateTestEngine();
        state.SelectedModel = "Glacier-Grandmaster-7B-Q4_K_M";

        await engine.ProcessUserMessageAsync("/schedule 80ms /status");
        Assert.Contains("Timer Armed", state.ActiveSession.Messages.Last().Content);
        Assert.NotEmpty(state.ActiveSession.WorkingMemory.EstablishedFacts);

        for (int i = 0; i < 60 && !state.ActiveSession.Messages.Any(m => m.Role == "assistant" && m.Content.Contains("Glacier Studio Status")); i++)
        {
            await Task.Delay(50);
        }
        Assert.Contains(state.ActiveSession.Messages, m => m.Role == "assistant" && m.Content.Contains("Glacier Studio Status"));
    }

    private static (GlacierAgentEngine Engine, GlacierStudioState State, CapturingMockHttpMessageHandler MockHttp) CreateTestEngine(CapturingMockHttpMessageHandler? handler = null)
    {
        var mockHttp = handler ?? new CapturingMockHttpMessageHandler();
        var httpClient = new HttpClient(mockHttp);
        var state = new GlacierStudioState();
        var consoleService = new GlacierConsoleService();
        var docPreviewService = new GlacierDocTreePreviewService();
        var mcpManager = new GlacierMcpManager();

        var engine = new GlacierAgentEngine(
            httpClient,
            state,
            consoleService,
            docPreviewService,
            mcpManager);

        return (engine, state, mockHttp);
    }

    /// <summary>
    /// Mock HTTP message handler that captures incoming requests and returns configurable Server-Sent Events (SSE) or JSON responses.
    /// </summary>
    private sealed class CapturingMockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<(string Content, int PromptTokens)> _responseQueue = new();
        private string? _defaultResponse;

        public List<(string Url, string Content)> CapturedRequests { get; } = new();
        public List<Dictionary<string, string>> CapturedHeaders { get; } = new();

        public void SetResponse(string content)
        {
            _defaultResponse = content;
        }

        public void QueueResponse(string content, int promptTokens = 0)
        {
            _responseQueue.Enqueue((content, promptTokens));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string requestBody = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";

            CapturedRequests.Add((request.RequestUri?.ToString() ?? "", requestBody));
            var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers)
            {
                hdrs[h.Key] = string.Join(",", h.Value);
            }
            CapturedHeaders.Add(hdrs);

            (string textToEmit, int promptTokens) = _responseQueue.Count > 0
                ? _responseQueue.Dequeue()
                : (_defaultResponse ?? "OK", 0);

            // Format as OpenAI-compatible Server-Sent Events stream
            var sseSb = new StringBuilder();
            object payloadObj = promptTokens > 0
                ? new
                {
                    choices = new[] { new { delta = new { content = textToEmit } } },
                    usage = new { prompt_tokens = promptTokens, completion_tokens = 20, total_tokens = promptTokens + 20 }
                }
                : new
                {
                    choices = new[] { new { delta = new { content = textToEmit } } }
                };
            var chunkJson = JsonSerializer.Serialize(payloadObj);
            sseSb.AppendLine($"data: {chunkJson}");
            sseSb.AppendLine();
            sseSb.AppendLine("data: [DONE]");
            sseSb.AppendLine();

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseSb.ToString(), Encoding.UTF8, "text/event-stream")
            };

            return response;
        }
    }

    [Theory]
    [InlineData("echo hi && whoami")]
    [InlineData("echo hi; whoami")]
    [InlineData("iex (New-Object Net.WebClient)")]
    [InlineData("pwsh -enc AAAA")]
    [InlineData("cmd.exe /c dir")]
    public async Task ConsoleService_AgentSource_BlocksShellMetacharactersAndNestedShells(string dangerousCmd)
    {
        var console = new GlacierConsoleService();
        var (exitCode, output) = await console.ExecuteCommandAsync(dangerousCmd, source: "AGENT");
        Assert.NotEqual(0, exitCode);
        Assert.Contains("rejected", output, StringComparison.OrdinalIgnoreCase);
        if (dangerousCmd.Contains("&&", StringComparison.Ordinal) || dangerousCmd.Contains(";", StringComparison.Ordinal))
        {
            Assert.Contains("search_workspace", output, StringComparison.Ordinal);
            Assert.Contains("read_file", output, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("93.184.216.34", false)]
    public void AgentEngine_SsrfIpBlocking_ClassifiesPrivateAndPublicIpsCorrectly(string ipStr, bool expectedBlocked)
    {
        IPAddress ip = IPAddress.Parse(ipStr);
        Assert.Equal(expectedBlocked, GlacierAgentEngine.IsBlockedIpAddress(ip));
    }

    [Fact]
    public void AgentEngine_SsrfIpBlocking_BlocksRfc1918PrivateSubnets()
    {
        Assert.True(GlacierAgentEngine.IsBlockedIpAddress(new IPAddress([10, 0, 0, 1])));
        Assert.True(GlacierAgentEngine.IsBlockedIpAddress(new IPAddress([172, 16, 0, 1])));
        Assert.True(GlacierAgentEngine.IsBlockedIpAddress(new IPAddress([192, 168, 1, 10])));
    }

    [Fact]
    public async Task AgentEngine_FetchWebUrl_BlocksUnsafeSchemesUserinfoAndOversizedBodies()
    {
        Assert.Throws<InvalidOperationException>(() => GlacierAgentEngine.ValidateWebFetchUri("file:///C:/Windows/win.ini"));
        Assert.Throws<InvalidOperationException>(() => GlacierAgentEngine.ValidateWebFetchUri("https://user:pass@example.com/"));

        using var bigInvoker = new HttpMessageInvoker(new OversizedResponseHandler());
        string result = await GlacierAgentEngine.FetchWebUrlCoreAsync(
            "https://93.184.216.34/huge",
            bigInvoker,
            skipDnsCheckForTestInvoker: true,
            CancellationToken.None);

        Assert.Contains("exceed", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SlashCommand_Mcp_OpensSettingsModalMcpTab()
    {
        var (engine, state, _) = CreateTestEngine();
        state.ActiveRightTab = "doc";

        await engine.ProcessUserMessageAsync("/mcp");

        Assert.True(state.IsSettingsModalOpen);
        Assert.Equal("mcp", state.ActiveSettingsTab);
        Assert.Equal("doc", state.ActiveRightTab);
    }

    [Fact]
    public async Task WorkspaceSwitch_UpdatesAgentEngineToolBoundary()
    {
        string ws1 = Directory.CreateTempSubdirectory("glacier_ws1_").FullName;
        string ws2 = Directory.CreateTempSubdirectory("glacier_ws2_").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(ws1, "one.txt"), "WS1_SECRET");
            await File.WriteAllTextAsync(Path.Combine(ws2, "two.txt"), "WS2_CONTENT");

            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("<tool_call>{\"name\": \"read_file\", \"arguments\": {\"path\": \"two.txt\"}}</tool_call>");
            mockHttp.QueueResponse("<tool_call>{\"name\": \"read_file\", \"arguments\": {\"path\": \"" + Path.Combine(ws1, "one.txt").Replace("\\", "\\\\") + "\"}}</tool_call>");
            mockHttp.QueueResponse("Done");

            var state = new GlacierStudioState(ws1);
            Assert.True(state.SwitchProject(ws2));

            using var graph = new GlacierWorkspaceGraphService(ws2, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                new GlacierConsoleService(ws2),
                new GlacierDocTreePreviewService(ws2),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Read two.txt");

            var toolMsgs = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Contains(toolMsgs, m => m.Content.Contains("WS2_CONTENT", StringComparison.Ordinal));
            Assert.Contains(toolMsgs, m => m.IsError && m.Content.Contains("outside the workspace boundary", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(ws1, recursive: true); } catch { }
            try { Directory.Delete(ws2, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentEngine_RegenerateAndEditReplay_TruncatesAndReplaysCleanly()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.QueueResponse("First answer");
        mockHttp.QueueResponse("Regenerated answer");
        mockHttp.QueueResponse("Edited answer");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = false;

        await engine.ProcessUserMessageAsync("Original prompt");
        var userMsg = state.ActiveSession.Messages.Last(m => m.Role == "user");
        Assert.Equal("First answer", state.ActiveSession.Messages.Last().Content);

        await engine.RegenerateLastResponseAsync();
        Assert.Equal("Regenerated answer", state.ActiveSession.Messages.Last().Content);
        Assert.Single(state.ActiveSession.Messages, m => m.Role == "user");

        await engine.EditUserMessageAndReplayAsync(userMsg.Id, "Updated prompt");
        Assert.Equal("Updated prompt", state.ActiveSession.Messages.Last(m => m.Role == "user").Content);
        Assert.Equal("Edited answer", state.ActiveSession.Messages.Last().Content);
    }

    [Fact]
    public async Task AgentEngine_SseMultiLineFraming_And_ErrorPayload_HandledCleanly()
    {
        var rawHandler = new RawSseMockHandler();
        // Response 1: single JSON split across two SSE data: lines
        rawHandler.QueueSse(
            "data: {\"choices\":[{\"delta\":\n" +
            "data: {\"content\":\"split-ok\"}}]}\n\n" +
            "data: [DONE]\n\n");
        // Response 2: SSE error object
        rawHandler.QueueSse("data: {\"error\":{\"message\":\"context limit exceeded\"}}\n\n");

        using var http = new HttpClient(rawHandler);
        var state = new GlacierStudioState();
        state.IsAgentMode = false;
        using var engine = new GlacierAgentEngine(http, state, new GlacierConsoleService(), new GlacierDocTreePreviewService(), new GlacierMcpManager());

        await engine.ProcessUserMessageAsync("Test multiline");
        Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
        Assert.Equal("split-ok", state.ActiveSession.Messages.Last().Content);

        await engine.ProcessUserMessageAsync("Test error chunk");
        Assert.Equal(AgentExecutionStatus.Error, state.ExecutionStatus);
        Assert.Contains("context limit exceeded", state.ActiveSession.Messages.Last().Content);
    }

    [Fact]
    public async Task AgentEngine_ContextSlicing_NeverOrphansToolMessages()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("Final reply");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.Provider = ModelServerProvider.LocalGlacierInference;
        state.IsAgentMode = true;

        var s = state.ActiveSession;
        // Seed history such that last 6 messages would start inside a tool result if sliced blindly
        for (int i = 0; i < 3; i++)
        {
            s.Messages.Add(new ChatMessage { Role = "user", Content = $"Turn {i}" });
            string tcId = $"call_{i}";
            s.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "",
                ToolCalls = [new AgentToolCallRecord { Id = tcId, ToolName = "read_file", ArgumentsJson = "{\"path\":\"a.cs\"}" }]
            });
            s.Messages.Add(new ChatMessage { Role = "tool", ToolCallId = tcId, ToolName = "read_file", Content = "ok" });
            s.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Done {i}" });
        }

        await engine.ProcessUserMessageAsync("Next question");

        using var doc = JsonDocument.Parse(mockHttp.CapturedRequests.Last().Content);
        var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();

        // Every 'tool' message in the outgoing payload must be preceded by an 'assistant' with 'tool_calls'
        bool hasActiveAssistantToolCalls = false;
        foreach (var m in msgs)
        {
            string role = m.GetProperty("role").GetString() ?? "";
            if (role == "assistant")
            {
                hasActiveAssistantToolCalls = m.TryGetProperty("tool_calls", out var tc) && tc.GetArrayLength() > 0;
            }
            else if (role == "tool")
            {
                Assert.True(hasActiveAssistantToolCalls, "Outgoing payload contained an orphaned tool message without a preceding assistant tool_calls.");
            }
            else
            {
                hasActiveAssistantToolCalls = false;
            }
        }
    }

    [Fact]
    public async Task AgentEngine_ReasoningContentToolCall_IsNotExecuted()
    {
        var rawHandler = new RawSseMockHandler();
        rawHandler.QueueSse(
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Maybe <tool_call>{\\\"name\\\":\\\"list_directory\\\",\\\"arguments\\\":{\\\"path\\\":\\\"\\\"}}</tool_call> no need\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"Direct answer without tools.\"}}]}\n\n" +
            "data: [DONE]\n\n");

        using var http = new HttpClient(rawHandler);
        var state = new GlacierStudioState();
        state.IsAgentMode = true;
        using var engine = new GlacierAgentEngine(http, state, new GlacierConsoleService(), new GlacierDocTreePreviewService(), new GlacierMcpManager());

        await engine.ProcessUserMessageAsync("Explain briefly");

        Assert.DoesNotContain(state.ActiveSession.Messages, m => m.Role == "tool");
        Assert.Equal("Direct answer without tools.", state.ActiveSession.Messages.Last().Content);
    }

    [Fact]
    public async Task AgentEngine_DestructiveToolApproval_BlocksWhenRejected()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_approve_").FullName;
        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("<tool_call>{\"name\": \"write_file\", \"arguments\": {\"path\": \"secret.txt\", \"content\": \"blocked\"}}</tool_call>");
            mockHttp.QueueResponse("Write was denied.");

            var state = new GlacierStudioState(tempWs)
            {
                IsAgentMode = true,
                RequireDestructiveApproval = true,
                HasUiApprovalSubscriber = true
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, new GlacierConsoleService(tempWs), new GlacierDocTreePreviewService(tempWs), new GlacierMcpManager(), graphService: graph);

            var runTask = engine.ProcessUserMessageAsync("Write secret.txt");
            for (int i = 0; i < 40 && state.PendingApproval == null; i++)
            {
                await Task.Delay(20);
            }
            Assert.NotNull(state.PendingApproval);
            Assert.Equal("write_file", state.PendingApproval!.ToolName);
            state.ResolveToolApproval(false);

            await runTask;
            Assert.False(File.Exists(Path.Combine(tempWs, "secret.txt")));
            Assert.Contains(state.ActiveSession.Messages, m => m.Role == "tool" && m.IsError && m.Content.Contains("denied", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IntentRouter_CodingPromptMentioningArticleOrWebsite_DoesNotTriggerWebResearch()
    {
        var intent = GlacierIntentRouter.Analyze("Refactor ArticleService.cs and fix website layout in app.css", "Workspace");
        Assert.NotEqual(DeveloperIntentArchetype.WebResearchAndNews, intent.Archetype);
    }

    [Fact]
    public async Task AgentEngine_SendsStickyXAgentIdHeader_And_RegistersTeamDispatchTool()
    {
        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("Ready.");

        var (engine, state, _) = CreateTestEngine(mockHttp);
        state.IsAgentMode = true;
        state.StrixTeamEnabled = true;
        state.AllowAutonomousTeamDispatch = true;

        await engine.ProcessUserMessageAsync("Inspect workspace");

        Assert.NotEmpty(mockHttp.CapturedHeaders);
        Assert.True(mockHttp.CapturedHeaders[0].TryGetValue("X-Agent-Id", out string? agentId));
        Assert.Equal($"studio-{state.ActiveSession.Id}", agentId);

        using var doc = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content);
        var toolNames = doc.RootElement.GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToList();
        Assert.Contains("team_dispatch", toolNames);

        // Disabling autonomous team dispatch omits team_dispatch from tool schemas
        state.AllowAutonomousTeamDispatch = false;
        await engine.ProcessUserMessageAsync("Inspect again");
        using var doc2 = JsonDocument.Parse(mockHttp.CapturedRequests.Last().Content);
        var toolNames2 = doc2.RootElement.GetProperty("tools")
            .EnumerateArray()
            .Select(t => t.GetProperty("function").GetProperty("name").GetString())
            .ToList();
        Assert.DoesNotContain("team_dispatch", toolNames2);
    }

    [Fact]
    public async Task AgentEngine_TeamDispatchTool_And_SlashTeam_IntegrateWithStrixClient()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_team_engine_").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempWs, "sample.txt"), "hello world");

            using var strixHandler = new StrixMockHttpHandler();
            using var strixHttp = new HttpClient(strixHandler);
            var mockLlm = new CapturingMockHttpMessageHandler();
            mockLlm.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"sample.txt\"}}</tool_call>");
            mockLlm.QueueResponse("<tool_call>{\"name\":\"team_dispatch\",\"arguments\":{\"tasks\":[{\"id\":\"t1\",\"prompt\":\"Summarize sample\"},{\"id\":\"t2\",\"prompt\":\"Check risks\"}]}}</tool_call>");
            mockLlm.QueueResponse("All specialist findings merged.");

            using var state = new GlacierStudioState(tempWs, strixHttpClient: strixHttp)
            {
                IsAgentMode = true,
                StrixTeamEnabled = true,
                AllowAutonomousTeamDispatch = true
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Read sample.txt and dispatch team");

            Assert.Contains("sample.txt", state.TouchedFiles);
            Assert.NotNull(state.LastTeamDispatch);
            Assert.True(state.LastTeamDispatch!.Ok);
            Assert.False(state.IsTeamDispatchActive);
            Assert.Contains(state.ActiveSession.Messages, m => m.Role == "tool" && m.ToolName == "team_dispatch" && m.Content.Contains("Merged team synthesis"));

            // /team status
            await engine.ProcessUserMessageAsync("/team status");
            Assert.Contains("glacier-strix-swarm", state.ActiveSession.Messages.Last().Content);
            Assert.Contains("X25519+ML-KEM-768", state.ActiveSession.Messages.Last().Content);

            // /team reload
            await engine.ProcessUserMessageAsync("/team reload");
            Assert.Contains("Reloaded `team.json`", state.ActiveSession.Messages.Last().Content);

            // /team <prompt>
            await engine.ProcessUserMessageAsync("/team analyze storage; analyze network");
            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            Assert.Contains("Merged team synthesis", state.ActiveSession.Messages.Last().Content);
            Assert.NotEmpty(strixHandler.DispatchBodies);
            using var dispatchDoc = JsonDocument.Parse(strixHandler.DispatchBodies.Last());
            Assert.Equal(650, dispatchDoc.RootElement.GetProperty("synthesis_max_tokens").GetInt32());
            var firstTaskPrompt = dispatchDoc.RootElement.GetProperty("tasks")[0]
                .GetProperty("messages")[1].GetProperty("content").GetString();
            Assert.Contains("sample.txt", firstTaskPrompt);
            Assert.Contains("hello world", firstTaskPrompt);
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentEngine_AutoRoutesPrimaryChatToOnlineStrixTeam_WhenLocal5055IsOffline()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_autoroute_").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempWs, "README.md"), "# AutoRouteDemo");
            using var strixHandler = new StrixMockHttpHandler();
            using var strixHttp = new HttpClient(strixHandler);
            var mockLlm = new CapturingMockHttpMessageHandler();
            mockLlm.SetResponse("Routed cleanly to Strix lead.");

            using var state = new GlacierStudioState(tempWs, strixHttpClient: strixHttp)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = "http://127.0.0.1:5055/v1",
                StrixTeamEnabled = true,
                StrixTeamEndpoint = "http://192.0.2.200:8085"
            };
            await state.RefreshStrixTeamAsync(probe: false);
            Assert.True(state.OnlineTeamNodeCount > 0);

            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Hello team");

            Assert.NotEmpty(mockLlm.CapturedRequests);
            Assert.StartsWith("http://192.0.2.200:8085/v1/chat/completions", mockLlm.CapturedRequests[0].Url, StringComparison.OrdinalIgnoreCase);
            using var reqDoc = JsonDocument.Parse(mockLlm.CapturedRequests[0].Content);
            Assert.Equal("lead", reqDoc.RootElement.GetProperty("model").GetString());
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NormalizeToolSignature_CanonicalizesPropertyOrderAndWhitespace()
    {
        Assert.True(GlacierAgentEngine.IsReadOnlyCacheableTool("read_file"));
        Assert.True(GlacierAgentEngine.IsReadOnlyCacheableTool("LIST_DIRECTORY"));
        Assert.False(GlacierAgentEngine.IsReadOnlyCacheableTool("write_file"));
        Assert.False(GlacierAgentEngine.IsReadOnlyCacheableTool("run_command"));

        string sigA = GlacierAgentEngine.NormalizeToolSignature("read_file", """{ "b" : "2", "a": "1" }""");
        string sigB = GlacierAgentEngine.NormalizeToolSignature("READ_FILE", """{"a":"1","b":"2"}""");
        Assert.Equal(sigA, sigB);
        Assert.Equal("""read_file|{"a":"1","b":"2"}""", sigA);
    }

    [Fact]
    public async Task ProcessUserMessageAsync_RepeatingMultiToolBatch_DeduplicatesAndForcesSynthesis()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_dedup_").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempWs, "a.txt"), "Alpha content");
            await File.WriteAllTextAsync(Path.Combine(tempWs, "b.txt"), "Beta content");

            var mockLlm = new CapturingMockHttpMessageHandler();
            string batchXml =
                "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.txt\"}}</tool_call>\n" +
                "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"b.txt\"}}</tool_call>";

            // Cycle 1: new 2-file read batch; Cycles 2 & 3 & 4: model loops repeating the exact same 2-file batch
            // Cycle 3 (consecutiveDuplicateToolCycles == 2) keeps tools enabled with recovery temperature >= 0.6 on Turn 4;
            // Cycle 4 (consecutiveDuplicateToolCycles == 3) forces synthesis on Turn 5 (tools disabled).
            mockLlm.QueueResponse(batchXml);
            mockLlm.QueueResponse(batchXml);
            mockLlm.QueueResponse(batchXml);
            mockLlm.QueueResponse(batchXml);
            // Cycle 5: forced synthesis turn (tools disabled)
            mockLlm.QueueResponse("Synthesized review from cached reads.");

            using var state = new GlacierStudioState(tempWs)
            {
                Provider = ModelServerProvider.LocalCustom,
                EndpointUrl = "http://127.0.0.1:9999/v1",
                Temperature = 0.2f,
                IsAgentMode = true,
                MaxAgentTurns = 10
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Inspect a.txt and b.txt");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            Assert.Equal(5, mockLlm.CapturedRequests.Count);
            Assert.Contains("Synthesized review from cached reads.", state.ActiveSession.Messages.Last().Content);

            var skippedTools = state.ActiveSession.Messages
                .Where(m => m.Role == "tool" && m.Content.Contains("Duplicate call skipped", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(6, skippedTools.Count);

            // Turn 4 (consecutiveDuplicateToolCycles == 2) must keep tools enabled and bump recovery temperature >= 0.6
            using var recoveryReq = JsonDocument.Parse(mockLlm.CapturedRequests[3].Content);
            Assert.True(recoveryReq.RootElement.TryGetProperty("tools", out _));
            double recoveryTemp = recoveryReq.RootElement.GetProperty("temperature").GetDouble();
            Assert.True(recoveryTemp >= 0.6, $"Expected recovery temperature >= 0.6 on duplicate cycle 2, got {recoveryTemp}");

            // Turn 5 (consecutiveDuplicateToolCycles >= 3) forced synthesis request must disable tools
            using var synthReq = JsonDocument.Parse(mockLlm.CapturedRequests[4].Content);
            Assert.False(synthReq.RootElement.TryGetProperty("tools", out _));
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ArchitectureReview_ExcludesMutatingTools_AndBlocksHallucinatedWriteFile()
    {
        string tempWs = Directory.CreateTempSubdirectory("glacier_ro_guard_").FullName;
        try
        {
            var readOnlyIntent = GlacierIntentRouter.Analyze("please review this solution", tempWs);
            Assert.DoesNotContain("write_file", readOnlyIntent.AllowedTools, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("delete_file", readOnlyIntent.AllowedTools, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("run_command", readOnlyIntent.AllowedTools, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("read_file", readOnlyIntent.AllowedTools, StringComparer.OrdinalIgnoreCase);

            var explicitFixIntent = GlacierIntentRouter.Analyze("please review this solution and fix the auth bug", tempWs);
            Assert.Contains("write_file", explicitFixIntent.AllowedTools, StringComparer.OrdinalIgnoreCase);

            var mockLlm = new CapturingMockHttpMessageHandler();
            mockLlm.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"hack.cs\",\"content\":\"x\"}}</tool_call>");
            mockLlm.QueueResponse("## Architecture Review\n\n- Reviewed the project layout and interfaces in read-only mode.\n- No files were modified during this architecture assessment.");

            using var state = new GlacierStudioState(tempWs)
            {
                Provider = ModelServerProvider.LocalCustom,
                EndpointUrl = "http://127.0.0.1:9999/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = true,
                HasUiApprovalSubscriber = true
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("please review this solution");

            Assert.Null(state.PendingApproval);
            Assert.False(File.Exists(Path.Combine(tempWs, "hack.cs")));
            Assert.Contains(
                state.ActiveSession.Messages,
                m => m.Role == "tool" && m.IsError && m.Content.Contains("Blocked by read-only policy", StringComparison.Ordinal));

            using var cycle1Doc = JsonDocument.Parse(mockLlm.CapturedRequests[0].Content);
            var toolNames = cycle1Doc.RootElement.GetProperty("tools")
                .EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                .ToList();
            Assert.DoesNotContain("write_file", toolNames);
            Assert.DoesNotContain("delete_file", toolNames);
            Assert.Contains("read_file", toolNames);
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentEngine_ScheduledRun_AutoDeniesDestructiveWriteAndUnsafeShell_WithoutBlocking()
    {
        string tempRoot = Directory.CreateTempSubdirectory("glacier_sched_guard_").FullName;
        string tempWs = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(tempWs);
        try
        {
            var routinesSvc = new StudioRoutinesService(Path.Combine(tempRoot, "routines.json"));
            var mockLlm = new CapturingMockHttpMessageHandler();
            mockLlm.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"pwned.txt\",\"content\":\"nope\"}}</tool_call>");
            mockLlm.QueueResponse("Completed scheduled check without writing.");

            using var state = new GlacierStudioState(
                tempWs,
                routinesService: routinesSvc)
            {
                Provider = ModelServerProvider.LocalCustom,
                EndpointUrl = "http://127.0.0.1:9999/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = true,
                HasUiApprovalSubscriber = true
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            // Unsafe shell construct in /schedule must be rejected on registration
            await engine.ProcessUserMessageAsync("/schedule every 5m /terminal Get-Date | Out-Null");
            Assert.True(state.ActiveSession.Messages.Last().IsError);
            Assert.Empty(routinesSvc.List(tempWs));

            // Valid recurring routine saved, then manually triggered with isScheduled=true
            await engine.ProcessUserMessageAsync("/schedule every 5m check status and update pwned.txt");
            var saved = Assert.Single(routinesSvc.List(tempWs));

            await engine.ProcessUserMessageAsync($"/schedule run {saved.Id}");

            Assert.Null(state.PendingApproval);
            Assert.False(File.Exists(Path.Combine(tempWs, "pwned.txt")));
            Assert.Contains(
                state.ActiveSession.Messages,
                m => m.Role == "tool" && m.IsError && m.Content.Contains("auto-denied", StringComparison.OrdinalIgnoreCase));

            // Scheduled /teamwork and mutating /team must also be blocked
            await engine.ProcessUserMessageAsync("/teamwork build feature", isScheduled: true);
            Assert.True(state.ActiveSession.Messages.Last().IsError);
            Assert.Contains("Scheduled runs cannot execute", state.ActiveSession.Messages.Last().Content);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task AgentEngine_MemoryTurn1_Skills_DiffBaselines_AtMentions_And_SlashCommands_Work()
    {
        string tempRoot = Directory.CreateTempSubdirectory("glacier_wave2b_eng_").FullName;
        string tempWs = Path.Combine(tempRoot, "ws");
        string tempHome = Path.Combine(tempRoot, "home");
        Directory.CreateDirectory(Path.Combine(tempWs, "src"));
        Directory.CreateDirectory(tempHome);
        File.WriteAllText(Path.Combine(tempRoot, "outside.txt"), "TOP_SECRET_OUTSIDE");
        File.WriteAllText(Path.Combine(tempWs, "src", "sample.cs"), "line1\nline2\n");

        string skillDir = Path.Combine(tempWs, ".glacier", "skills", "build-check");
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), """
            ---
            name: build-check
            description: Run build verification checklist
            triggers: [build-check, verify build]
            read-only: true
            ---
            # Build Check
            Inspect src/sample.cs before running checks.
            """);

        try
        {
            using var memSvc = new StudioMemoryService(tempWs, tempHome);
            Assert.True(memSvc.TryWriteWorkspaceMemory("- Always preserve TreatWarningsAsErrors.", out _, out _));
            var skillsSvc = new StudioSkillsService(tempWs, tempHome);
            var routinesSvc = new StudioRoutinesService(Path.Combine(tempRoot, "routines.json"));
            var diffSvc = new StudioDiffService();

            var mockLlm = new CapturingMockHttpMessageHandler();
            mockLlm.QueueResponse("Verified build-check and @src/sample.cs.");
            mockLlm.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"src/sample.cs\",\"content\":\"line1\\nline2_updated\\n\"}}</tool_call>");
            mockLlm.QueueResponse("Updated src/sample.cs.");

            using var state = new GlacierStudioState(
                tempWs,
                memoryService: memSvc,
                skillsService: skillsSvc,
                routinesService: routinesSvc,
                diffService: diffSvc)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                EndpointUrl = "https://api.openai.com/v1",
                SelectedModel = "gpt-4o",
                IsAgentMode = true,
                RequireDestructiveApproval = true,
                HasUiApprovalSubscriber = true
            };
            using var graph = new GlacierWorkspaceGraphService(tempWs, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockLlm),
                state,
                new GlacierConsoleService(tempWs),
                new GlacierDocTreePreviewService(tempWs),
                new GlacierMcpManager(),
                graphService: graph);

            // Turn 1: injects MEMORY.md, SKILL.md Tier-1/Tier-2, and @src/sample.cs (rejects @../outside.txt)
            await engine.ProcessUserMessageAsync("Run build-check on @src/sample.cs and ignore @../outside.txt");
            Assert.Single(mockLlm.CapturedRequests);
            string req1 = mockLlm.CapturedRequests[0].Content;
            Assert.Contains("TreatWarningsAsErrors", req1);
            Assert.Contains("/skill:build-check", req1);
            Assert.Contains("line2", req1);
            Assert.DoesNotContain("TOP_SECRET_OUTSIDE", req1);
            Assert.Contains("load_skill", req1);

            // Unified diff approval preview + baseline preservation on write_file
            var editTask = engine.ProcessUserMessageAsync("Update src/sample.cs");
            for (int i = 0; i < 50 && state.PendingApproval == null; i++)
            {
                await Task.Delay(20);
            }
            Assert.NotNull(state.PendingApproval);
            Assert.Contains("@@", state.PendingApproval!.DiffPreview);
            Assert.Contains("-line2", state.PendingApproval.DiffPreview);
            Assert.Contains("+line2_updated", state.PendingApproval.DiffPreview);
            state.ResolveToolApproval(true);
            await editTask;

            Assert.True(diffSvc.TryGetBaseline(Path.Combine(tempWs, "src", "sample.cs"), out string? baseline));
            Assert.Equal("line1\nline2\n", baseline);

            // Slash commands /memory, /routines, /learn, /clear
            await engine.ProcessUserMessageAsync("/memory traces");
            Assert.True(state.IsMemoryModalOpen);
            Assert.Equal("traces", state.ActiveMemoryModalTab);
            state.CloseMemoryModal();

            await engine.ProcessUserMessageAsync("/routines");
            Assert.True(state.IsRoutinesModalOpen);
            state.CloseRoutinesModal();

            var learnTask = engine.ProcessUserMessageAsync("/learn sample-flow");
            for (int i = 0; i < 50 && state.PendingApproval == null; i++)
            {
                await Task.Delay(20);
            }
            Assert.NotNull(state.PendingApproval);
            Assert.Equal("save_skill", state.PendingApproval!.ToolName);
            state.ResolveToolApproval(true);
            await learnTask;
            Assert.NotNull(skillsSvc.FindSkill("sample-flow"));

            state.ActiveContextTokens = 900;
            await engine.ProcessUserMessageAsync("/clear");
            Assert.Equal(0, state.ActiveContextTokens);
            Assert.Equal(0, diffSvc.TrackedBaselineCount);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class StrixMockHttpHandler : HttpMessageHandler
    {
        public List<string> DispatchBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/v1/team/reload", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"team_name":"glacier-strix-swarm","members":4}""", Encoding.UTF8, "application/json")
                };
            }
            if (path.EndsWith("/v1/team/dispatch", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Content != null)
                {
                    DispatchBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "ok": true,
                          "team": "glacier-strix-swarm",
                          "synthesize": true,
                          "worker_wall_ms": 1900.0,
                          "total_wall_ms": 4100.0,
                          "speedup": 2.55,
                          "tasks": [
                            {"id":"t1","member":"lead","ok":true,"latency_ms":1500.0,"content":"Summary note"},
                            {"id":"t2","member":"beast-108","ok":true,"latency_ms":1900.0,"content":"Risk note"}
                          ],
                          "synthesis": {"member":"beast-108","ok":true,"latency_ms":2200.0,"content":"Merged team synthesis"},
                          "neuralese": {"mode":"shorthand","active":true,"char_saved_pct":62.0,"est_tokens_saved_pct":46.0,"wire_compression_ratio":1.16}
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
                          "wire_bytes_saved_pct": 8.0,
                          "members": [
                            {"id":"lead","role":"lead","backend":"local","transport":"local","model":"qwen4-35b-a3b","enabled":true,"healthy":true,"ewma_tok_s":25.3},
                            {"id":"beast-108","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","model":"qwen3.6-35b-a3b","enabled":true,"healthy":true,"ewma_tok_s":31.8},
                            {"id":"a7-177","role":"worker","backend":"strixs","transport":"strixs (X25519+ML-KEM-768+ChaCha20-Poly1305)","model":"gpt-oss-20b","enabled":true,"healthy":true,"ewma_tok_s":18.4}
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class RawSseMockHandler : HttpMessageHandler
    {
        private readonly Queue<string> _bodies = new();
        public void QueueSse(string sse) => _bodies.Enqueue(sse);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = _bodies.Count > 0 ? _bodies.Dequeue() : "data: [DONE]\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/event-stream")
            });
        }
    }

    private sealed class OversizedResponseHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] oversized = new byte[GlacierAgentEngine.MaxWebResponseBytes + 1024];
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(oversized)
            };
            return Task.FromResult(resp);
        }
    }

    [Fact]
    public void ApplySurgicalTextEdit_PreservesCrLf_EnforcesUniqueness_AndReportsClosestLineHint()
    {
        string crlfSource = "int alpha = 1;\r\nint beta = 2;\r\nint gamma = 3;\r\n";

        var (ok1, updated1, count1, err1) = GlacierAgentEngine.ApplySurgicalTextEdit(
            crlfSource,
            "int beta = 2;",
            "int beta = 42;");

        Assert.True(ok1, err1);
        Assert.Equal(1, count1);
        Assert.Equal("int alpha = 1;\r\nint beta = 42;\r\nint gamma = 3;\r\n", updated1);

        // Duplicate match requires replace_all or more context
        string dupSource = "return 0;\nfoo();\nreturn 0;\n";
        var (okDup, _, _, errDup) = GlacierAgentEngine.ApplySurgicalTextEdit(dupSource, "return 0;", "return 1;", replaceAll: false);
        Assert.False(okDup);
        Assert.Contains("matched 2 locations", errDup);

        var (okAll, updatedAll, countAll, errAll) = GlacierAgentEngine.ApplySurgicalTextEdit(dupSource, "return 0;", "return 1;", replaceAll: true);
        Assert.True(okAll, errAll);
        Assert.Equal(2, countAll);
        Assert.DoesNotContain("return 0;", updatedAll);

        // Missing snippet reports closest line numbers
        var (okMiss, _, _, errMiss) = GlacierAgentEngine.ApplySurgicalTextEdit(crlfSource, "int beta = 999;", "int beta = 0;");
        Assert.False(okMiss);
        Assert.Contains("L2:", errMiss);
    }

    [Fact]
    public void ApplySurgicalTextEdit_ReplaceAll_PreservesCrLfAndLfLineEndings()
    {
        string crlfSource = "return 0;\r\nfoo();\r\nreturn 0;\r\n";
        var (okCrLf, updatedCrLf, countCrLf, errCrLf) = GlacierAgentEngine.ApplySurgicalTextEdit(
            crlfSource,
            "return 0;",
            "return 1;",
            replaceAll: true);

        Assert.True(okCrLf, errCrLf);
        Assert.Equal(2, countCrLf);
        Assert.Equal("return 1;\r\nfoo();\r\nreturn 1;\r\n", updatedCrLf);
        Assert.DoesNotContain("\n", updatedCrLf.Replace("\r\n", "", StringComparison.Ordinal));

        string lfSource = "return 0;\nfoo();\nreturn 0;\n";
        var (okLf, updatedLf, countLf, errLf) = GlacierAgentEngine.ApplySurgicalTextEdit(
            lfSource,
            "return 0;",
            "return 1;",
            replaceAll: true);

        Assert.True(okLf, errLf);
        Assert.Equal(2, countLf);
        Assert.Equal("return 1;\nfoo();\nreturn 1;\n", updatedLf);
        Assert.DoesNotContain("\r\n", updatedLf);
    }

    [Fact]
    public async Task Round4Harness_EditFile_ReadDedup_BinaryGuard_PromptOrder_And_LocalHistoryBudget()
    {
        string tempRoot = Directory.CreateTempSubdirectory("glacier_r4_harness_").FullName;
        string ws = Path.Combine(tempRoot, "ws");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "app.cs"), "public class Demo\r\n{\r\n    public int Value => 10;\r\n}\r\n");
        File.WriteAllBytes(Path.Combine(ws, "blob.bin"), [0x7F, 0x45, 0x4C, 0x46, 0x00, 0x01, 0x02]);

        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"blob.bin\"}}</tool_call>");
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"app.cs\"}}</tool_call>");
            mockHttp.QueueResponse("First inspection complete.");
            // Turn 2 (new user prompt): re-reading unchanged app.cs hits cross-turn _readFileDedupCache!
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"app.cs\"}}</tool_call>");
            // Surgical edit_file invalidates dedup cache and preserves CRLF
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"app.cs\",\"old_text\":\"public int Value => 10;\",\"new_text\":\"public int Value => 99;\"}}</tool_call>");
            // Reading after edit_file reads updated content cleanly!
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"app.cs\"}}</tool_call>");
            // Workspace escape blocked
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"../escape.txt\",\"old_text\":\"a\",\"new_text\":\"b\"}}</tool_call>");
            mockHttp.QueueResponse("Completed verification.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                SelectedModel = "qwen4-35b-a3b",
                IsAgentMode = true,
                MaxAgentTurns = 10,
                RequireDestructiveApproval = false,
                EnableThinkingMode = false
            };

            // Seed > 6 messages & > 8K chars to verify expanded local history retention (up to 24 msgs / 32K chars)
            for (int i = 0; i < 4; i++)
            {
                state.ActiveSession.Messages.Add(new ChatMessage { Role = "user", Content = $"Prior Question {i}: " + new string('q', 1200) });
                state.ActiveSession.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Prior Answer {i}: " + new string('a', 1200) });
            }

            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, doc, new GlacierMcpManager());

            await engine.ProcessUserMessageAsync("Inspect and update app.cs");
            await engine.ProcessUserMessageAsync("Re-read app.cs, edit it, and verify");

            // Check prefix-cache-stable system prompt ordering & Fast non-thinking flag on Turn 1 request
            string turn1Body = mockHttp.CapturedRequests[0].Content;
            using var reqDoc = JsonDocument.Parse(turn1Body);
            Assert.False(reqDoc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            var msgs = reqDoc.RootElement.GetProperty("messages");
            string sysPrompt = msgs[0].GetProperty("content").GetString() ?? "";
            int idxTools = sysPrompt.IndexOf("## AVAILABLE TOOLS:", StringComparison.Ordinal);
            int idxDyn = sysPrompt.IndexOf("## CURRENT WORKSPACE & SESSION CONTEXT:", StringComparison.Ordinal);
            Assert.True(idxTools > 0 && idxDyn > idxTools, "Static tools block must precede dynamic session context.");

            // Prior messages beyond old 6-message / 6K-char cap must be preserved
            Assert.Contains("Prior Question 0:", turn1Body);

            var toolResults = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Contains("binary file", toolResults[0].Content, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("public int Value => 10;", toolResults[1].Content);
            Assert.Contains("[Already in context]", toolResults[2].Content);
            Assert.Contains("Successfully applied 1 edit(s)", toolResults[3].Content);
            Assert.Contains("public int Value => 99;", toolResults[4].Content);
            Assert.True(toolResults[5].IsError);

            string diskText = File.ReadAllText(Path.Combine(ws, "app.cs"));
            Assert.Equal("public class Demo\r\n{\r\n    public int Value => 99;\r\n}\r\n", diskText);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StrixTeam_LiveStreamingTelemetry_And_PreferTeamDispatchMode_Work()
    {
        var strixHandler = new StrixMockHttpHandler();
        string tempWs = Directory.CreateTempSubdirectory("glacier_r4_team_").FullName;
        Directory.CreateDirectory(Path.Combine(tempWs, "src"));
        File.WriteAllText(Path.Combine(tempWs, "README.md"), "# R4 Workspace");

        try
        {
            using var strixHttp = new HttpClient(strixHandler);
            using var state = new GlacierStudioState(tempWs, strixHttp)
            {
                StrixTeamEnabled = true,
                StrixTeamEndpoint = "http://127.0.0.1:8085",
                PreferTeamDispatchMode = true
            };
            await state.RefreshStrixTeamAsync();
            Assert.Equal(3, state.OnlineTeamNodeCount);

            // Verify live state transition helper sequence
            state.BeginLiveTeamRun([new LiveTeamTaskStatus { Id = "risks", Member = "a7-177", Status = "running" }]);
            state.ApplyLiveTeamStreamEvent(new Glacier.Agent.Llm.StrixTeamStreamEvent(
                Glacier.Agent.Llm.StrixTeamStreamEventKind.WorkerDone,
                "worker_done",
                TaskId: "risks",
                Member: "a7-177",
                Ok: true,
                LatencyMs: 123.0,
                Content: "Found 0 risks"));
            Assert.Equal("done", state.LiveDispatchTasks.Single().Status);
            Assert.Equal(123.0, state.LiveDispatchTasks.Single().LatencyMs);

            state.ApplyLiveTeamStreamEvent(new Glacier.Agent.Llm.StrixTeamStreamEvent(
                Glacier.Agent.Llm.StrixTeamStreamEventKind.SynthesisStart,
                "synthesis_start",
                Member: "lead"));
            Assert.True(state.IsSynthesisRunning);

            using var console = new GlacierConsoleService(tempWs);
            var doc = new GlacierDocTreePreviewService(tempWs);
            using var engine = new GlacierAgentEngine(strixHttp, state, console, doc, new GlacierMcpManager());

            // Non-slash prompt automatically routes through Team Dispatch when PreferTeamDispatchMode = true!
            await engine.ProcessUserMessageAsync("Review README.md architecture");
            Assert.Single(strixHandler.DispatchBodies);
            using var dispDoc = JsonDocument.Parse(strixHandler.DispatchBodies[0]);
            var risksTask = dispDoc.RootElement.GetProperty("tasks").EnumerateArray()
                .First(t => t.GetProperty("id").GetString() == "risks");
            Assert.Equal("a7-177", risksTask.GetProperty("prefer_member").GetString());
            string risksPrompt = risksTask.GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
            Assert.StartsWith("Active Workspace Snapshot:", risksPrompt);
            Assert.Contains("Merged team synthesis", state.ActiveSession.Messages.Last().Content);
        }
        finally
        {
            try { Directory.Delete(tempWs, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ContainsSensitiveSecretTarget_BlocksDotEnvAndVaults_AllowsTemplates()
    {
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget(".env", out _));
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget(@"C:\repo\sub\.env.local", out _));
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget("cat .env.production", out _));
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget("/root/.vault_pass", out _));
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget(".strix_cluster_psk", out _));
        Assert.True(GlacierAgentEngine.ContainsSensitiveSecretTarget("http-client.private.env.json", out _));

        Assert.False(GlacierAgentEngine.ContainsSensitiveSecretTarget(".env.example", out _));
        Assert.False(GlacierAgentEngine.ContainsSensitiveSecretTarget("sub/.env.template", out _));
        Assert.False(GlacierAgentEngine.ContainsSensitiveSecretTarget(".env.sample", out _));
        Assert.False(GlacierAgentEngine.ContainsSensitiveSecretTarget("Services/EnvironmentHelper.cs", out _));
    }

    [Fact]
    public async Task ThinkModeAndSameTurnDuplicateToolCallGuard_WorkAsExpected()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_r4_think_dup_").FullName;
        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse(
                "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"echo hello_once\"}}</tool_call>\n" +
                "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"echo hello_once\"}}</tool_call>");
            mockHttp.QueueResponse("Done.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                SelectedModel = "qwen4-35b-a3b",
                IsAgentMode = true,
                MaxAgentTurns = 4,
                RequireDestructiveApproval = false,
                EnableThinkingMode = true
            };

            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, doc, new GlacierMcpManager());

            await engine.ProcessUserMessageAsync("Run echo hello_once");

            using var reqDoc = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content);
            Assert.True(reqDoc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());

            var toolResults = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Equal(2, toolResults.Count);
            Assert.Contains("hello_once", toolResults[0].Content);
            Assert.Contains("[Duplicate call skipped]", toolResults[1].Content);
            Assert.False(toolResults[1].IsError);

            // Diverse-model resolver picks gpt-oss-20b over qwen siblings and returns null on homogeneous fleets
            var diverse = new Glacier.Agent.Llm.StrixTeamStatus
            {
                Members =
                [
                    new() { Id = "lead", Model = "qwen4-35b-a3b", Enabled = true, Healthy = true },
                    new() { Id = "beast-108", Model = "qwen3.6-35b-a3b", Enabled = true, Healthy = true },
                    new() { Id = "a7-177", Model = "gpt-oss-20b", Enabled = true, Healthy = true }
                ]
            };
            Assert.Equal("a7-177", GlacierAgentEngine.ResolveDiverseRisksMember(diverse));
            var homogeneous = new Glacier.Agent.Llm.StrixTeamStatus
            {
                Members =
                [
                    new() { Id = "lead", Model = "qwen4-35b-a3b", Enabled = true, Healthy = true },
                    new() { Id = "worker-101", Model = "qwen4-35b-a3b-compact", Enabled = true, Healthy = true }
                ]
            };
            Assert.Null(GlacierAgentEngine.ResolveDiverseRisksMember(homogeneous));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Wave2B1_SecretBoundary_DeleteInspectMentionsAndSnapshot_BlockSecrets()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_w2b1_secrets_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(ws, ".env.local"), "SECRET_TOKEN=super_secret_value_123456");
            File.WriteAllText(Path.Combine(ws, "secrets.enc.json"), "{\"Version\":2,\"Secret\":\"ENC_SECRET_DATA_999\"}");
            File.WriteAllText(Path.Combine(ws, "README.md"), "# Safe Workspace");

            string snapshot = GlacierAgentEngine.BuildWorkspaceContextSnapshot(
                ws,
                "Check .env.local and secrets.enc.json",
                touchedFiles: [".env.local", "secrets.enc.json", "README.md"]);
            Assert.DoesNotContain(".env.local", snapshot);
            Assert.DoesNotContain("secrets.enc.json", snapshot);
            Assert.Contains("README.md", snapshot);

            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse(
                "<tool_call>{\"name\":\"delete_file\",\"arguments\":{\"path\":\".env.local\"}}</tool_call>\n" +
                "<tool_call>{\"name\":\"inspect_document\",\"arguments\":{\"path\":\"secrets.enc.json\"}}</tool_call>");
            mockHttp.QueueResponse("Blocked cleanly.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                MaxAgentTurns = 4
            };
            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, doc, new GlacierMcpManager());

            await engine.ProcessUserMessageAsync("Delete @.env.local and inspect @secrets.enc.json and @README.md");

            Assert.True(File.Exists(Path.Combine(ws, ".env.local")));
            Assert.Equal(2, mockHttp.CapturedRequests.Count);
            var toolMsgs = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Equal(2, toolMsgs.Count);
            Assert.All(toolMsgs, tm =>
            {
                Assert.True(tm.IsError);
                Assert.Contains("Zero Secrets Policy", tm.Content);
            });
            string sysPrompt = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content)
                .RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.DoesNotContain("super_secret_value_123456", sysPrompt);
            Assert.DoesNotContain("ENC_SECRET_DATA_999", sysPrompt);
            Assert.DoesNotContain("#### `secrets.enc.json`", sysPrompt);
            Assert.Contains("Safe Workspace", sysPrompt);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Wave2B1_ClusterAndLocalCustom_EnableThinking_And_EditFileBlocksBinary()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_w2b1_local_").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(ws, "data.bin"), [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01]);
            Assert.True(GlacierAgentEngine.IsLocalModelProvider(ModelServerProvider.ClusterBeastCoder));
            Assert.True(GlacierAgentEngine.IsLocalModelProvider(ModelServerProvider.LocalCustom));

            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"data.bin\",\"old_text\":\"PNG\",\"new_text\":\"TXT\"}}</tool_call>");
            mockHttp.QueueResponse("Skipped binary edit.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.ClusterBeastCoder,
                SelectedModel = "qwen3.5-coder",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                EnableThinkingMode = false,
                MaxAgentTurns = 4
            };
            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, doc, new GlacierMcpManager());

            await engine.ProcessUserMessageAsync("Patch data.bin");

            using var reqDoc = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content);
            Assert.False(reqDoc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());

            var toolMsg = state.ActiveSession.Messages.First(m => m.Role == "tool");
            Assert.True(toolMsg.IsError);
            Assert.Contains("binary file", toolMsg.Content, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Wave2B1_WriteMemory_ApprovalGated_And_ScheduledTeamBypassBlocked()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_w2b1_mem_").FullName;
        string home = Directory.CreateTempSubdirectory("glacier_w2b1_mem_home_").FullName;
        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            // Turn 1 (approved write_memory)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_memory\",\"arguments\":{\"target\":\"workspace\",\"content\":\"- Use Span<char> in hot loops\"}}</tool_call>");
            mockHttp.QueueResponse("Memory updated.");
            // Turn 2 (scheduled routine even with PreferTeamDispatchMode=true + online Strix team)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_memory\",\"arguments\":{\"target\":\"workspace\",\"content\":\"- Should be auto-denied\"}}</tool_call>");
            mockHttp.QueueResponse("Scheduled check complete.");

            var mem = new StudioMemoryService(ws, home);
            var routines = new StudioRoutinesService(Path.Combine(home, ".glacier", "studio", "routines.json"));
            var state = new GlacierStudioState(ws, memoryService: mem, routinesService: routines)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                IsAgentMode = true,
                RequireDestructiveApproval = true,
                HasUiApprovalSubscriber = true,
                StrixTeamEnabled = true,
                PreferTeamDispatchMode = true,
                MaxAgentTurns = 4
            };
            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(new HttpClient(mockHttp), state, console, doc, new GlacierMcpManager());

            // 1. Interactive approved write_memory
            var runTask = engine.ProcessUserMessageAsync("Remember to use Span<char> in hot loops");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (state.PendingApproval == null && sw.ElapsedMilliseconds < 3000)
            {
                await Task.Delay(15);
            }
            Assert.NotNull(state.PendingApproval);
            Assert.Equal("write_memory", state.PendingApproval!.ToolName);
            Assert.True(state.PendingApproval.IsDestructive);
            state.ResolveToolApproval(true);
            await runTask;

            Assert.True(mem.TryReadWorkspaceMemory(out string wsMem, out _));
            Assert.Contains("Use Span<char> in hot loops", wsMem);

            // 2. Weekday schedule command + scheduled run auto-denies write_memory + emits toast notification
            await engine.ProcessUserMessageAsync("/schedule weekdays 09:00 Check repo health");
            var savedRoutine = state.RoutinesService.List(ws).Single();
            Assert.Equal(RoutineScheduleKind.Weekly, savedRoutine.ScheduleKind);

            await engine.ProcessUserMessageAsync("/schedule Mon,Wed,Fri badtime /status");
            Assert.True(state.ActiveSession.Messages.Last().IsError);

            bool ok = await engine.RunRoutineNowAsync(savedRoutine.Id, isManualRunNow: true);
            Assert.True(ok);
            Assert.DoesNotContain("Should be auto-denied", mem.TryReadWorkspaceMemory(out string wsAfter, out _) ? wsAfter : "");
            Assert.NotEmpty(state.Notifications);
            Assert.False(state.Notifications[0].IsError);
            Assert.Equal(savedRoutine.Id, state.Notifications[0].RoutineId);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
            try { Directory.Delete(home, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FirstRealPrompt_RenamesWorkspaceSessionCleanly_And_IgnoresUtilitySlashCommands()
    {
        var (engine, state, _) = CreateTestEngine();
        Assert.Equal("Workspace Session", state.ActiveSession.Title);

        // Bare utility slash commands must not steal the session title
        await engine.ProcessUserMessageAsync("/status");
        Assert.Equal("Workspace Session", state.ActiveSession.Title);

        // First real prompt generates a clean word-boundary title (stripping /plan, filler, and @path prefixes)
        await engine.ProcessUserMessageAsync("/plan Can you please refactor @src/Services/GlacierStudioState.cs so sidebar history groups cleanly by folder and day?");
        Assert.NotEqual("Workspace Session", state.ActiveSession.Title);
        Assert.DoesNotContain("/plan", state.ActiveSession.Title, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Can you please", state.ActiveSession.Title, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("Refactor GlacierStudioState.cs", state.ActiveSession.Title, StringComparison.Ordinal);
        Assert.True(state.ActiveSession.Title.Length <= 42);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildMessagesPayload_PinnedSystemPrompt_PreventsMidTurnCacheBusting_And_ResetsOnSynthesis()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_kv_pin_unit_").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(ws, "AlphaProj"));
            string initialCs = Path.Combine(ws, "AlphaProj", "Core.cs");
            File.WriteAllText(initialCs, "namespace AlphaProj; public class AlphaService { }");

            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            graph.IngestFileContent(initialCs, File.ReadAllText(initialCs));

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                IsAgentMode = true
            };
            using var console = new GlacierConsoleService(ws);
            using var engine = new GlacierAgentEngine(
                new HttpClient(new CapturingMockHttpMessageHandler()),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(),
                graphService: graph);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Review AlphaProj architecture" });
            session.WorkingMemory.RecordFact("Verified KV cache invariant");

            var intent = new AnalyzedDeveloperIntent
            {
                Archetype = DeveloperIntentArchetype.ArchitectureReview,
                Target = "AlphaProj",
                Confidence = 0.95f,
                LatencyMs = 1.0,
                NeedsToolExecution = true,
                NeedsWorkspaceMutation = false,
                ComplexityScore = 0.5f,
                AllowedTools = ["read_file", "write_file", "edit_file", "list_directory"],
                StrategicPlan = "Review AlphaProj",
                NudgeDirective = "",
                SystemInstructionHint = ""
            };

            var turn1Payload = engine.BuildMessagesPayload(session, ws, intent: intent, isSynthesisTurn: false);
            string pinnedSystemPrompt = turn1Payload[0]["content"]?.GetValue<string>() ?? "";
            Assert.Contains("AlphaProj", pinnedSystemPrompt);
            Assert.DoesNotContain("BetaMutatedProj", pinnedSystemPrompt);
            Assert.DoesNotContain("PHASE 4: EXECUTIVE SYNTHESIS", pinnedSystemPrompt);

            // Simulate a mid-turn write_file/edit_file creating a new project subdirectory and updating graph state
            Directory.CreateDirectory(Path.Combine(ws, "BetaMutatedProj"));
            string mutatedCs = Path.Combine(ws, "BetaMutatedProj", "Bridge.cs");
            string mutatedSource = "namespace BetaMutatedProj; public class AlphaServiceBridge { }";
            File.WriteAllText(mutatedCs, mutatedSource);
            graph.IngestFileContent(mutatedCs, mutatedSource);

            // Control check: without pinnedSystemPrompt, the workspace/KG mutation changes messages[0]
            var unpinnedPayload = engine.BuildMessagesPayload(session, ws, intent: intent, isSynthesisTurn: false);
            string unpinnedSystem = unpinnedPayload[0]["content"]?.GetValue<string>() ?? "";
            Assert.NotEqual(pinnedSystemPrompt, unpinnedSystem);
            Assert.Contains("BetaMutatedProj", unpinnedSystem);

            // (a) With pinnedSystemPrompt, messages[0] stays 100% byte-identical across tool turns
            var pinnedPayload = engine.BuildMessagesPayload(
                session,
                ws,
                intent: intent,
                isSynthesisTurn: false,
                pinnedSystemPrompt: pinnedSystemPrompt);
            string pinnedResult = pinnedPayload[0]["content"]?.GetValue<string>() ?? "";
            Assert.Equal("system", pinnedPayload[0]["role"]?.GetValue<string>());
            Assert.Equal(pinnedSystemPrompt, pinnedResult);
            Assert.DoesNotContain("BetaMutatedProj", pinnedResult);

            // (b) Synthesis turn ignores pinnedSystemPrompt and emits fresh WorkingMemory + Phase 4 instructions
            var synthesisPayload = engine.BuildMessagesPayload(
                session,
                ws,
                intent: intent,
                isSynthesisTurn: true,
                pinnedSystemPrompt: pinnedSystemPrompt);
            string synthesisSystem = synthesisPayload[0]["content"]?.GetValue<string>() ?? "";
            Assert.NotEqual(pinnedSystemPrompt, synthesisSystem);
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", synthesisSystem);
            Assert.Contains("HONESTY INVARIANT", synthesisSystem);
            Assert.Contains("Verified KV cache invariant", synthesisSystem);
            Assert.Contains("BetaMutatedProj", synthesisSystem);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExecutePrompt_WriteFileCreatesDirectory_PinsSystemPromptAcrossToolTurns_And_RefreshesOnSynthesis()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_kv_pin_e2e_").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(ws, "ExistingModule"));

            var mockHttp = new CapturingMockHttpMessageHandler();
            // Turn 1: write_file creates a brand-new top-level directory and ingests into graph
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"CreatedByTool/NewFeature.cs\",\"content\":\"namespace CreatedByTool; public class NewFeature { }\"}}</tool_call>");
            // Turn 2: list_directory (still non-synthesis tool turn -> must keep Turn 1 messages[0] byte-identical)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"list_directory\",\"arguments\":{\"path\":\"\"}}</tool_call>");
            // Turn 3 (MaxAgentTurns=3 -> isSynthesisTurn=true -> must rebuild with Phase 4 synthesis)
            mockHttp.QueueResponse("Created NewFeature.cs and verified workspace.");

            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:5055/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = false,
                EnableMemory = false,
                EnableSkills = false,
                MaxAgentTurns = 3
            };
            using var console = new GlacierConsoleService(ws);
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Inspect codebase architecture and add CreatedByTool/NewFeature.cs");

            Assert.Equal(3, mockHttp.CapturedRequests.Count);
            using var req1Doc = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content);
            using var req2Doc = JsonDocument.Parse(mockHttp.CapturedRequests[1].Content);
            using var req3Doc = JsonDocument.Parse(mockHttp.CapturedRequests[2].Content);

            string sys1 = req1Doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            string sys2 = req2Doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            string sys3 = req3Doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";

            Assert.Equal(sys1, sys2);
            string sys1ProjectsLine = sys1.Split('\n').First(l => l.StartsWith("Available Projects in Workspace:", StringComparison.Ordinal));
            string sys3ProjectsLine = sys3.Split('\n').First(l => l.StartsWith("Available Projects in Workspace:", StringComparison.Ordinal));
            Assert.DoesNotContain("CreatedByTool", sys1ProjectsLine);
            Assert.Contains("CreatedByTool", sys3ProjectsLine);
            Assert.NotEqual(sys1, sys3);
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", sys3);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFile_WithStartAndEndLine_ReturnsOneBasedNumberedLines_AndBypassesDedupCache()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_read_range_unit_").FullName;
        try
        {
            string filePath = Path.Combine(ws, "Sample.cs");
            File.WriteAllText(filePath, "line1\r\nline2\r\nline3\r\nline4\r\nline5\r\nline6");

            var state = new GlacierStudioState(ws);
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            var executor = new StudioFileToolExecutor(state, console, new GlacierDocTreePreviewService(ws), graph);
            var session = state.ActiveSession;

            var (fullOk1, fullOut1) = await executor.ExecuteAsync(session, ws, "read_file", "{\"path\":\"Sample.cs\"}", CancellationToken.None);
            Assert.True(fullOk1);
            Assert.Contains("line1", fullOut1);

            var (fullOk2, fullOut2) = await executor.ExecuteAsync(session, ws, "read_file", "{\"path\":\"Sample.cs\"}", CancellationToken.None);
            Assert.True(fullOk2);
            Assert.StartsWith("[Already in context]", fullOut2, StringComparison.Ordinal);

            var (rangeOk, rangeOut) = await executor.ExecuteAsync(
                session,
                ws,
                "read_file",
                "{\"path\":\"Sample.cs\",\"start_line\":2,\"end_line\":4}",
                CancellationToken.None);
            Assert.True(rangeOk);
            Assert.DoesNotContain("[Already in context]", rangeOut, StringComparison.Ordinal);
            Assert.StartsWith("Lines 2-4 of 6:", rangeOut, StringComparison.Ordinal);
            Assert.Contains("2: line2", rangeOut);
            Assert.Contains("3: line3", rangeOut);
            Assert.Contains("4: line4", rangeOut);
            Assert.DoesNotContain("1: line1", rangeOut);
            Assert.DoesNotContain("5: line5", rangeOut);

            var (badStartOk, badStartOut) = await executor.ExecuteAsync(
                session,
                ws,
                "read_file",
                "{\"path\":\"Sample.cs\",\"start_line\":0}",
                CancellationToken.None);
            Assert.False(badStartOk);
            Assert.Contains("start_line", badStartOut, StringComparison.OrdinalIgnoreCase);

            var (badRangeOk, badRangeOut) = await executor.ExecuteAsync(
                session,
                ws,
                "read_file",
                "{\"path\":\"Sample.cs\",\"start_line\":5,\"end_line\":2}",
                CancellationToken.None);
            Assert.False(badRangeOk);
            Assert.Contains("start_line", badRangeOut, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HasRepeatingToolCycle_DetectsPeriod4Cycle()
    {
        Assert.True(GlacierAgentEngine.HasRepeatingToolCycle(["a", "b", "c", "b", "a", "b", "c", "b"]));
        Assert.False(GlacierAgentEngine.HasRepeatingToolCycle(["a", "b", "c", "b", "a", "b", "c", "d"]));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExecutePrompt_ZeroEditFailingRunCommandStallDetector_WarnsResetsAndBreaksToSynthesis()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_stall_detector_unit_").FullName;
        try
        {
            string codeFile = Path.Combine(ws, "Program.cs");
            File.WriteAllText(codeFile, "line1\nline2\nline3\nline4\nline5\n");

            var mockHttp = new CapturingMockHttpMessageHandler();
            string failCmd = "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"cmd /c exit 1\"}}</tool_call>";

            // 1. Fail #1 -> read_file -> Fail #2 (expects [Stall detected])
            mockHttp.QueueResponse(failCmd);
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Program.cs\",\"start_line\":1,\"end_line\":2}}</tool_call>");
            mockHttp.QueueResponse(failCmd);
            // 2. Successful edit_file resets counter -> Fail #1 after edit must NOT trigger [Stall detected]
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"Program.cs\",\"old_text\":\"line2\",\"new_text\":\"line2_fixed\"}}</tool_call>");
            mockHttp.QueueResponse(failCmd);
            // 3. Intervening read_file + Fail #2 (warns), read_file + Fail #3 (warns), read_file + Fail #4 (breaks to synthesis)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Program.cs\",\"start_line\":2,\"end_line\":3}}</tool_call>");
            mockHttp.QueueResponse(failCmd);
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Program.cs\",\"start_line\":3,\"end_line\":4}}</tool_call>");
            mockHttp.QueueResponse(failCmd);
            mockHttp.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Program.cs\",\"start_line\":4,\"end_line\":5}}</tool_call>");
            mockHttp.QueueResponse(failCmd);
            // 4. Synthesis turn response
            mockHttp.QueueResponse("Final synthesis after zero-edit stall break.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:5055/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                MaxAgentTurns = 20
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Fix Program.cs build error");

            var runCmdMessages = state.ActiveSession.Messages
                .Where(m => m.Role == "tool" && string.Equals(m.ToolName, "run_command", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(6, runCmdMessages.Count);
            Assert.DoesNotContain("[Stall detected]", runCmdMessages[0].Content, StringComparison.Ordinal);
            Assert.Contains("[Stall detected]", runCmdMessages[1].Content, StringComparison.Ordinal);
            Assert.DoesNotContain("[Stall detected]", runCmdMessages[2].Content, StringComparison.Ordinal);
            Assert.Contains("[Stall detected]", runCmdMessages[3].Content, StringComparison.Ordinal);
            Assert.Contains("[Stall detected]", runCmdMessages[4].Content, StringComparison.Ordinal);

            // Synthesis turn triggered after repeat #4 without hitting MaxAgentTurns (12 requests total, not 20)
            Assert.Equal(12, mockHttp.CapturedRequests.Count);
            using var synthReqDoc = JsonDocument.Parse(mockHttp.CapturedRequests[^1].Content);
            Assert.False(synthReqDoc.RootElement.TryGetProperty("tools", out _));
            string synthSys = synthReqDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", synthSys, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DefaultRepetitionPenalty_IsOnePointZero_AndOmitsRepetitionPenaltyFromPayload()
    {
        var state = new GlacierStudioState();
        Assert.Equal(1.0f, state.RepetitionPenalty);

        var mockHttp = new CapturingMockHttpMessageHandler();
        mockHttp.SetResponse("Ready.");
        using var console = new GlacierConsoleService();
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockHttp),
            state,
            console,
            new GlacierDocTreePreviewService(),
            new GlacierMcpManager());

        state.Provider = ModelServerProvider.RemoteCustom;
        state.SelectedModel = "qwen-test";
        state.EndpointUrl = "http://127.0.0.1:8080/v1";
        state.IsAgentMode = true;

        await engine.ProcessUserMessageAsync("Hello");

        Assert.Single(mockHttp.CapturedRequests);
        using var reqDoc = JsonDocument.Parse(mockHttp.CapturedRequests[0].Content);
        Assert.False(reqDoc.RootElement.TryGetProperty("repetition_penalty", out _));

        // Also confirm read_file schema advertises optional start_line and end_line
        var tools = reqDoc.RootElement.GetProperty("tools");
        var readFileTool = tools.EnumerateArray()
            .First(t => t.GetProperty("function").GetProperty("name").GetString() == "read_file");
        var readProps = readFileTool.GetProperty("function").GetProperty("parameters").GetProperty("properties");
        Assert.True(readProps.TryGetProperty("start_line", out _));
        Assert.True(readProps.TryGetProperty("end_line", out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExecutePrompt_DuplicateRunCommandLoopNudge_AllowsRecoveryOnTurn4AndSynthesizesOn4thDuplicate()
    {
        static async Task<(CapturingMockHttpMessageHandler MockHttp, GlacierStudioState State, string Workspace)> RunSequenceAsync(string[] responses)
        {
            string ws = Directory.CreateTempSubdirectory("glacier_loop_nudge_unit_").FullName;
            var mockHttp = new CapturingMockHttpMessageHandler();
            foreach (string response in responses)
            {
                mockHttp.QueueResponse(response);
            }

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:5055/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                MaxAgentTurns = 10
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Run probe and write result");
            return (mockHttp, state, ws);
        }

        const string repeatedRunCmd = "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"echo loop_probe\"}}</tool_call>";

        // Scenario A: 3 identical run_command calls -> Turn 4 keeps tools enabled and delivers [Loop detected], allowing write_file recovery.
        string? wsA = null;
        try
        {
            var (mockHttpA, stateA, createdWsA) = await RunSequenceAsync(
            [
                repeatedRunCmd,
                repeatedRunCmd,
                repeatedRunCmd,
                "<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"recovered.txt\",\"content\":\"recovered cleanly\"}}</tool_call>",
                "Recovered cleanly using write_file."
            ]);
            wsA = createdWsA;
            var requestsA = mockHttpA.CapturedRequests;

            Assert.Equal(AgentExecutionStatus.Completed, stateA.ExecutionStatus);
            Assert.Equal(5, requestsA.Count);

            var toolMessagesA = stateA.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Equal(4, toolMessagesA.Count);
            Assert.DoesNotContain("[Loop detected]", toolMessagesA[0].Content, StringComparison.Ordinal);
            Assert.DoesNotContain("[Loop detected]", toolMessagesA[1].Content, StringComparison.Ordinal);
            Assert.Contains("[Loop detected]", toolMessagesA[2].Content, StringComparison.Ordinal);

            using var turn4DocA = JsonDocument.Parse(requestsA[3].Content);
            Assert.True(turn4DocA.RootElement.TryGetProperty("tools", out var turn4ToolsA) && turn4ToolsA.GetArrayLength() > 0);
            Assert.True(turn4DocA.RootElement.GetProperty("temperature").GetDouble() >= 0.6);
            var turn4MessagesA = turn4DocA.RootElement.GetProperty("messages");
            string turn4SysA = turn4MessagesA[0].GetProperty("content").GetString() ?? "";
            Assert.DoesNotContain("PHASE 4: EXECUTIVE SYNTHESIS", turn4SysA, StringComparison.Ordinal);
            bool payloadHasLoopDetected = turn4MessagesA.EnumerateArray().Any(m =>
                m.GetProperty("role").GetString() == "tool" &&
                (m.GetProperty("content").GetString() ?? "").Contains("[Loop detected]", StringComparison.Ordinal));
            Assert.True(payloadHasLoopDetected);

            Assert.True(File.Exists(Path.Combine(wsA, "recovered.txt")));
            Assert.Equal("recovered cleanly", File.ReadAllText(Path.Combine(wsA, "recovered.txt")));
            Assert.Contains("Recovered cleanly using write_file.", stateA.ActiveSession.Messages.Last().Content);
        }
        finally
        {
            if (wsA != null) { try { Directory.Delete(wsA, recursive: true); } catch { } }
        }

        // Scenario B: 4th identical run_command call (consecutiveDuplicateToolCalls >= 3) forces synthesis on Turn 5.
        string? wsB = null;
        try
        {
            var (mockHttpB, stateB, createdWsB) = await RunSequenceAsync(
            [
                repeatedRunCmd,
                repeatedRunCmd,
                repeatedRunCmd,
                repeatedRunCmd,
                "Synthesized blocker summary after 4th identical call."
            ]);
            wsB = createdWsB;
            var requestsB = mockHttpB.CapturedRequests;

            Assert.Equal(AgentExecutionStatus.Completed, stateB.ExecutionStatus);
            Assert.Equal(5, requestsB.Count);

            using var turn4DocB = JsonDocument.Parse(requestsB[3].Content);
            Assert.True(turn4DocB.RootElement.TryGetProperty("tools", out var turn4ToolsB) && turn4ToolsB.GetArrayLength() > 0);

            using var turn5DocB = JsonDocument.Parse(requestsB[4].Content);
            Assert.False(turn5DocB.RootElement.TryGetProperty("tools", out _));
            string turn5SysB = turn5DocB.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", turn5SysB, StringComparison.Ordinal);
            Assert.Contains("Synthesized blocker summary after 4th identical call.", stateB.ActiveSession.Messages.Last().Content);
        }
        finally
        {
            if (wsB != null) { try { Directory.Delete(wsB, recursive: true); } catch { } }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ExecutePrompt_MultiStepToolCycle_AllowsTwoRecoveryNudgesBeforeForcingSynthesis()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_multistep_cycle_unit_").FullName;
        try
        {
            const string stepA = "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"echo step_a\"}}</tool_call>";
            const string stepB = "<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"echo step_b\"}}</tool_call>";

            var mockHttp = new CapturingMockHttpMessageHandler();
            // Turns 1-4: A, B, A, B -> Nudge #1 after Turn 4
            mockHttp.QueueResponse(stepA);
            mockHttp.QueueResponse(stepB);
            mockHttp.QueueResponse(stepA);
            mockHttp.QueueResponse(stepB);
            // Turn 5: A (repeating B,A,B,A) -> Nudge #2 after Turn 5
            mockHttp.QueueResponse(stepA);
            // Turn 6: B (repeating A,B,A,B) -> forceCycleBreakSynthesis = true
            mockHttp.QueueResponse(stepB);
            // Turn 7: forced synthesis
            mockHttp.QueueResponse("Synthesized after two multi-step recovery nudges.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:5055/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                MaxAgentTurns = 12
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(),
                graphService: graph);

            await engine.ProcessUserMessageAsync("Run multi-step cycle test");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            Assert.Equal(7, mockHttp.CapturedRequests.Count);

            var loopNudgedTools = state.ActiveSession.Messages
                .Where(m => m.Role == "tool" && (m.Content ?? "").Contains("[Loop detected]", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, loopNudgedTools.Count);

            // Turn 5 (after Nudge #1) and Turn 6 (after Nudge #2) both keep tools enabled with recovery temperature >= 0.6
            using var turn5Doc = JsonDocument.Parse(mockHttp.CapturedRequests[4].Content);
            Assert.True(turn5Doc.RootElement.TryGetProperty("tools", out var turn5Tools) && turn5Tools.GetArrayLength() > 0);
            Assert.True(turn5Doc.RootElement.GetProperty("temperature").GetDouble() >= 0.6);

            using var turn6Doc = JsonDocument.Parse(mockHttp.CapturedRequests[5].Content);
            Assert.True(turn6Doc.RootElement.TryGetProperty("tools", out var turn6Tools) && turn6Tools.GetArrayLength() > 0);
            Assert.True(turn6Doc.RootElement.GetProperty("temperature").GetDouble() >= 0.6);

            // Turn 7 forces synthesis with tools disabled
            using var turn7Doc = JsonDocument.Parse(mockHttp.CapturedRequests[6].Content);
            Assert.False(turn7Doc.RootElement.TryGetProperty("tools", out _));
            string turn7Sys = turn7Doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", turn7Sys, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(ModelServerProvider.RemoteCustom)]
    [InlineData(ModelServerProvider.LocalCustom)]
    public void BuildMessagesPayload_InterleavedReasoning_PreservesAcrossUserTurnsAndOmitsOnSynthesis(ModelServerProvider provider)
    {
        string ws = Directory.CreateTempSubdirectory("glacier_interleaved_reasoning_").FullName;
        try
        {
            var state = new GlacierStudioState(ws)
            {
                Provider = provider,
                SelectedModel = "qwen-thinking-test",
                EndpointUrl = "http://127.0.0.1:8080/v1",
                IsAgentMode = true
            };
            using var console = new GlacierConsoleService(ws);
            using var engine = new GlacierAgentEngine(
                new HttpClient(new CapturingMockHttpMessageHandler()),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "First prompt" });
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ThinkingContent = "  Earlier turn reasoning  ",
                Content = "First answer"
            });
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Second prompt" });
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ThinkingContent = "  Step 1 reasoning  ",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "call_r1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"a.cs\"}" }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "call_r1",
                ToolName = "read_file",
                Content = "file a contents"
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ThinkingContent = "Step 2 reasoning",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "call_r2", ToolName = "read_file", ArgumentsJson = "{\"path\":\"b.cs\"}" }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "call_r2",
                ToolName = "read_file",
                Content = "file b contents"
            });

            var payload = engine.BuildMessagesPayload(session, ws, isSynthesisTurn: false);
            var assistantMessages = payload
                .Where(m => m["role"]?.GetValue<string>() == "assistant")
                .ToList();

            Assert.Equal(3, assistantMessages.Count);
            Assert.Equal("Earlier turn reasoning", assistantMessages[0]["reasoning_content"]?.GetValue<string>());
            Assert.Equal("Step 1 reasoning", assistantMessages[1]["reasoning_content"]?.GetValue<string>());
            Assert.Equal("Step 2 reasoning", assistantMessages[2]["reasoning_content"]?.GetValue<string>());

            var synthesisPayload = engine.BuildMessagesPayload(session, ws, isSynthesisTurn: true);
            var synthesisAssistants = synthesisPayload
                .Where(m => m["role"]?.GetValue<string>() == "assistant")
                .ToList();
            Assert.All(synthesisAssistants, a => Assert.False(a.ContainsKey("reasoning_content")));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildMessagesPayload_RemoteGemini_DoesNotEmitInterleavedReasoningContent()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_gemini_no_rc_").FullName;
        try
        {
            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteGemini,
                SelectedModel = "gemini-2.5-pro",
                IsAgentMode = true
            };
            using var console = new GlacierConsoleService(ws);
            using var engine = new GlacierAgentEngine(
                new HttpClient(new CapturingMockHttpMessageHandler()),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Check Gemini" });
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ThinkingContent = "Internal Gemini thought",
                Content = "",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "call_g1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"a.cs\"}" }
                ]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "call_g1",
                ToolName = "read_file",
                Content = "ok"
            });

            var payload = engine.BuildMessagesPayload(session, ws, isSynthesisTurn: false);
            var assistantMessages = payload
                .Where(m => m["role"]?.GetValue<string>() == "assistant")
                .ToList();

            Assert.Single(assistantMessages);
            Assert.False(assistantMessages[0].ContainsKey("reasoning_content"));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CompactSessionHistoryAsync_BoundsTailThinkingContent_WhileFreshPostCompactionTurnEmitsReasoningContent()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_compact_bound_rc_").FullName;
        try
        {
            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteCustom,
                SelectedModel = "qwen-thinking-test",
                EndpointUrl = "http://127.0.0.1:8080/v1",
                IsAgentMode = true
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(new CapturingMockHttpMessageHandler()),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Inspect codebase and fix bug" });
            for (int i = 0; i < 5; i++)
            {
                string tcId = $"call_pre_{i}";
                string thinking = i < 4
                    ? $"Pre-compaction head {i} " + new string('R', 4000 - $"Pre-compaction head {i} ".Length - $" tail {i}".Length) + $" tail {i}"
                    : $"Short pre-compaction reasoning {i}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    ThinkingContent = thinking,
                    Content = "",
                    ToolCalls = [new AgentToolCallRecord { Id = tcId, ToolName = "read_file", ArgumentsJson = $"{{\"path\":\"f{i}.cs\"}}" }]
                });
                session.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = tcId,
                    ToolName = "read_file",
                    Content = $"file {i} content"
                });
            }

            await engine.CompactSessionHistoryAsync(session, CancellationToken.None, ws, isAutoCompaction: true);

            // Auto-compaction with assistant-first tail emits the handoff as a user message at index 0
            Assert.Equal("user", session.Messages[0].Role);
            var preservedAssistants = session.Messages.Skip(1).Where(m => m.Role == "assistant").ToList();
            Assert.NotEmpty(preservedAssistants);
            Assert.All(preservedAssistants, a =>
            {
                Assert.False(string.IsNullOrWhiteSpace(a.ThinkingContent));
                Assert.True(a.ThinkingContent!.Length <= 1200, $"Expected <= 1200 chars, got {a.ThinkingContent.Length}");
            });
            // Long 4,000-char thinking turns in preservedTail are head+tail truncated with "\n...\n"; short turns stay intact
            var longPreserved = preservedAssistants.Where(a => a.ThinkingContent!.Contains("Pre-compaction head", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(longPreserved);
            Assert.All(longPreserved, a => Assert.Contains("...", a.ThinkingContent!, StringComparison.Ordinal));
            Assert.Equal("Short pre-compaction reasoning 4", preservedAssistants[^1].ThinkingContent);

            // Add a fresh post-compaction assistant + tool turn (>1,200 chars) after the compacted user handoff
            string freshReasoning = "Fresh post-compaction reasoning " + new string('F', 1968);
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ThinkingContent = freshReasoning,
                Content = "",
                ToolCalls = [new AgentToolCallRecord { Id = "call_post_1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"post.cs\"}" }]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "call_post_1",
                ToolName = "read_file",
                Content = "post content"
            });

            var payload = engine.BuildMessagesPayload(session, ws, isSynthesisTurn: false);
            var payloadAssistants = payload.Where(m => m["role"]?.GetValue<string>() == "assistant").ToList();

            Assert.Equal(preservedAssistants.Count + 1, payloadAssistants.Count);
            for (int i = 0; i < preservedAssistants.Count; i++)
            {
                string emittedRc = payloadAssistants[i]["reasoning_content"]?.GetValue<string>() ?? "";
                Assert.False(string.IsNullOrWhiteSpace(emittedRc));
                Assert.True(emittedRc.Length <= 1200);
                if (i < preservedAssistants.Count - 1)
                {
                    Assert.Contains("...", emittedRc, StringComparison.Ordinal);
                }
            }
            Assert.Equal(freshReasoning, payloadAssistants[^1]["reasoning_content"]?.GetValue<string>());
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildMessagesPayload_SlidingWindowEviction_InjectsWorkingMemoryWhenStartIndexPositive()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_wm_evict_unit_").FullName;
        try
        {
            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                IsAgentMode = true
            };
            using var console = new GlacierConsoleService(ws);
            using var engine = new GlacierAgentEngine(
                new HttpClient(new CapturingMockHttpMessageHandler()),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Pinned task" });
            for (int i = 0; i < 85; i++)
            {
                string tcId = $"call_sw_{i}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "",
                    ToolCalls = [new AgentToolCallRecord { Id = tcId, ToolName = "read_file", ArgumentsJson = "{\"path\":\"a.cs\"}" }]
                });
                session.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = tcId,
                    ToolName = "read_file",
                    Content = $"content_{i}"
                });
            }
            session.WorkingMemory.RecordFact("Critical evicted fact: use ComputeV2");

            var payload = engine.BuildMessagesPayload(session, ws, isSynthesisTurn: false);
            string sysPrompt = payload[0]["content"]?.GetValue<string>() ?? "";
            Assert.Contains("Session Working Memory", sysPrompt);
            Assert.Contains("Critical evicted fact: use ComputeV2", sysPrompt);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AutoCompaction_HardShrinkCheckpoints_ArchiveAndCollapseBetweenStageAndMidTurn()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_autocompact_unit_").FullName;
        try
        {
            // Scenario 1: Turn 1 between-stage checkpoint triggers when >= 160k chars & >= 10 msgs (0 LLM calls when no idle peer!)
            var mockTurn1 = new CapturingMockHttpMessageHandler();
            mockTurn1.QueueResponse("Turn 1 completed cleanly after hard shrink.");

            var state0 = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19510/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false
            };
            using var console0 = new GlacierConsoleService(ws);
            using var graph0 = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine0 = new GlacierAgentEngine(
                new HttpClient(mockTurn1),
                state0,
                console0,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph0,
                enableRoutineRunner: false);

            var s0 = state0.ActiveSession;
            s0.Messages.Add(new ChatMessage { Role = "user", Content = "Initial task" });
            for (int i = 0; i < 7; i++)
            {
                string id = $"t0_{i}";
                s0.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"Step {i}",
                    ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/A.cs\"}" }]
                });
                s0.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = id,
                    ToolName = "read_file",
                    Content = $"PAYLOAD_{i}_" + new string('X', 24_000)
                });
            }

            await engine0.ProcessUserMessageAsync("Continue after between-stage hard shrink");

            Assert.Equal(AgentExecutionStatus.Completed, state0.ExecutionStatus);
            Assert.Single(mockTurn1.CapturedRequests); // Turn 1 only (0-LLM deterministic auto-compaction)
            Assert.Equal("user", s0.Messages[0].Role);
            Assert.Contains("Deterministic Ground-Truth Snapshot", s0.Messages[0].Content);
            Assert.Contains("Continue after between-stage hard shrink", s0.Messages[0].Content);
            Assert.Contains("Continue executing the active task immediately from the preserved tail below.", s0.Messages[0].Content);
            Assert.DoesNotContain("PAYLOAD_0_", mockTurn1.CapturedRequests[0].Content);
            Assert.True(Directory.Exists(Path.Combine(ws, ".glacier", "studio", "archives")));

            // Scenario 2: Mid-turn checkpoint triggers when promptTokens >= 72_000 on Turn 1 -> Turn 2 hard-shrinks with 0 LLM calls and preserves 6-msg tail
            var mockTier1 = new CapturingMockHttpMessageHandler();
            mockTier1.QueueResponse("<tool_call>{\"name\":\"list_directory\",\"arguments\":{\"path\":\".\"}}</tool_call>", promptTokens: 74_000);
            mockTier1.QueueResponse("Tier 1 finished cleanly.");

            var state1 = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19511/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false,
                MaxAgentTurns = 10
            };
            using var console1 = new GlacierConsoleService(ws);
            using var graph1 = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine1 = new GlacierAgentEngine(
                new HttpClient(mockTier1),
                state1,
                console1,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph1,
                enableRoutineRunner: false);

            var s1 = state1.ActiveSession;
            s1.Messages.Add(new ChatMessage { Role = "user", Content = "Multi-turn history" });
            for (int i = 0; i < 7; i++)
            {
                s1.Messages.Add(new ChatMessage { Role = "user", Content = $"User msg {i}" });
                s1.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Assistant msg {i}" });
            }

            await engine1.ProcessUserMessageAsync("Inspect workspace root");

            Assert.Equal(AgentExecutionStatus.Completed, state1.ExecutionStatus);
            Assert.Equal(2, mockTier1.CapturedRequests.Count); // Turn 1, Turn 2 (0-LLM deterministic auto-compaction)
            Assert.Contains("Deterministic Ground-Truth Snapshot", s1.Messages[0].Content);
            Assert.Contains("Tier 1 finished cleanly.", s1.Messages.Last().Content);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task FileOscillationDetector_EditAFailEditBFailRevertA_InjectsWarningBumpsTemperatureAndForcesSynthesisOnRepeat()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_oscillation_unit_").FullName;
        try
        {
            string targetFile = Path.Combine(ws, "Target.txt");
            File.WriteAllText(targetFile, "init");

            var mockHttp = new CapturingMockHttpMessageHandler();
            // Turn 1: write version A
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"Target.txt\",\"content\":\"version_A\"}}</tool_call>");
            // Turn 2: fail command (exit 1)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"exit 1\"}}</tool_call>");
            // Turn 3: write version B
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"Target.txt\",\"content\":\"version_B\"}}</tool_call>");
            // Turn 4: fail command (exit 1)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"exit 1\"}}</tool_call>");
            // Turn 5: revert to version A -> triggers oscillation #1 ([Oscillation detected], bumps Turn 6 temperature >= 0.6)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"Target.txt\",\"content\":\"version_A\"}}</tool_call>");
            // Turn 6: revert to version B -> triggers oscillation #2 ([Oscillation detected], bumps Turn 7 temperature >= 0.6)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"Target.txt\",\"content\":\"version_B\"}}</tool_call>");
            // Turn 7: revert to version A -> triggers oscillation #3 (forces synthesis on Turn 8, bumps Turn 8 temperature >= 0.6)
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"Target.txt\",\"content\":\"version_A\"}}</tool_call>");
            // Turn 8 (forced synthesis): final answer
            mockHttp.QueueResponse("Stopped oscillating and synthesized root cause.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19512/v1",
                Temperature = 0.2f,
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false,
                MaxAgentTurns = 12
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            await engine.ProcessUserMessageAsync("Fix Target.txt until exit 0");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            Assert.Equal(8, mockHttp.CapturedRequests.Count);

            // Verify Turn 5 and Turn 6 tool results received [Oscillation detected] (counts 1 and 2 warn instead of terminating)
            var toolMsgs = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Equal(7, toolMsgs.Count);
            Assert.Contains("[Oscillation detected]", toolMsgs[4].Content);
            Assert.Contains("[Oscillation detected]", toolMsgs[5].Content);

            // Turn 5 (index 4) used base temperature (0.2), Turn 6 (index 5) and Turn 7 (index 6) bumped to >= 0.6 with tools still enabled!
            using var turn5Doc = JsonDocument.Parse(mockHttp.CapturedRequests[4].Content);
            double temp5 = turn5Doc.RootElement.GetProperty("temperature").GetDouble();
            Assert.True(temp5 < 0.3, $"Expected base temperature before oscillation, got {temp5}");

            using var turn6Doc = JsonDocument.Parse(mockHttp.CapturedRequests[5].Content);
            Assert.True(turn6Doc.RootElement.TryGetProperty("tools", out _));
            double temp6 = turn6Doc.RootElement.GetProperty("temperature").GetDouble();
            Assert.True(temp6 >= 0.6, $"Expected recovery temperature >= 0.6 after oscillation #1, got {temp6}");

            using var turn7Doc = JsonDocument.Parse(mockHttp.CapturedRequests[6].Content);
            Assert.True(turn7Doc.RootElement.TryGetProperty("tools", out _));
            double temp7 = turn7Doc.RootElement.GetProperty("temperature").GetDouble();
            Assert.True(temp7 >= 0.6, $"Expected recovery temperature >= 0.6 after oscillation #2, got {temp7}");

            // Turn 8 (index 7) was forced into synthesis mode (no tools property) with bumped temperature >= 0.6
            using var turn8Doc = JsonDocument.Parse(mockHttp.CapturedRequests[7].Content);
            Assert.False(turn8Doc.RootElement.TryGetProperty("tools", out _));
            double temp8 = turn8Doc.RootElement.GetProperty("temperature").GetDouble();
            Assert.True(temp8 >= 0.6, $"Expected recovery temperature >= 0.6 after oscillation #3, got {temp8}");
            string turn8Sys = turn8Doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("PHASE 4: EXECUTIVE SYNTHESIS", turn8Sys);
            Assert.Contains("HONESTY INVARIANT", turn8Sys);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HardShrinkCheckpoint_RespectsThresholdAnd10TurnCooldown_PreventsConsecutiveTurnThrashing()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_tier0_cooldown_unit_").FullName;
        try
        {
            // Part 1: History below 160k chars does NOT trigger Turn 1 hard shrink
            var mockSmall = new CapturingMockHttpMessageHandler();
            mockSmall.QueueResponse("Small history ignored cleanly.");

            var stateSmall = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19512/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false
            };
            using var consoleSmall = new GlacierConsoleService(ws);
            using var graphSmall = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engineSmall = new GlacierAgentEngine(
                new HttpClient(mockSmall),
                stateSmall,
                consoleSmall,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graphSmall,
                enableRoutineRunner: false);

            var sSmall = stateSmall.ActiveSession;
            sSmall.Messages.Add(new ChatMessage { Role = "user", Content = "Context padding " + new string('P', 40_000) });
            sSmall.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Reading A.cs",
                ToolCalls = [new AgentToolCallRecord { Id = "small_1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/A.cs\"}" }]
            });
            sSmall.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "small_1",
                ToolName = "read_file",
                Content = "SMALL_PAYLOAD_" + new string('S', 1_500)
            });
            for (int i = 0; i < 6; i++)
            {
                sSmall.Messages.Add(new ChatMessage { Role = "user", Content = $"Tail user {i}" });
                sSmall.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Tail assistant {i}" });
            }

            await engineSmall.ProcessUserMessageAsync("Proceed");

            Assert.Equal(AgentExecutionStatus.Completed, stateSmall.ExecutionStatus);
            Assert.Single(mockSmall.CapturedRequests);
            Assert.Contains("SMALL_PAYLOAD_", mockSmall.CapturedRequests[0].Content);
            Assert.False(Directory.Exists(Path.Combine(ws, ".glacier", "studio", "archives")));

            // Part 2: 10-turn cooldown prevents Hard-Shrink from firing again on Turn 2/3 after firing on Turn 1
            File.WriteAllText(Path.Combine(ws, "Big1.txt"), new string('1', 62_000));
            File.WriteAllText(Path.Combine(ws, "Big2.txt"), new string('2', 62_000));

            var mockCooldown = new CapturingMockHttpMessageHandler();
            mockCooldown.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Big1.txt\"}}</tool_call>");
            mockCooldown.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"Big2.txt\"}}</tool_call>");
            mockCooldown.QueueResponse("Completed without thrashing.");

            var stateCooldown = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19513/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false,
                MaxAgentTurns = 6
            };
            using var consoleCooldown = new GlacierConsoleService(ws);
            using var graphCooldown = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engineCooldown = new GlacierAgentEngine(
                new HttpClient(mockCooldown),
                stateCooldown,
                consoleCooldown,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graphCooldown,
                enableRoutineRunner: false);

            var sCooldown = stateCooldown.ActiveSession;
            sCooldown.Messages.Add(new ChatMessage { Role = "user", Content = "Initial task" });
            for (int i = 0; i < 7; i++)
            {
                string id = $"cd_{i}";
                sCooldown.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"Step {i}",
                    ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/A.cs\"}" }]
                });
                sCooldown.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = id,
                    ToolName = "read_file",
                    Content = $"PAYLOAD_{i}_" + new string('X', 24_000)
                });
            }

            await engineCooldown.ProcessUserMessageAsync("Continue with cooldown check");

            Assert.Equal(AgentExecutionStatus.Completed, stateCooldown.ExecutionStatus);
            // Turn 1 deterministic hard-shrink (0 LLM calls) + Turn 1 (1) + Turn 2 (1) + Turn 3 (1) = 3 requests; no Turn 3 re-compaction within 10-turn cooldown
            Assert.Equal(3, mockCooldown.CapturedRequests.Count);

            string archivesDir = Path.Combine(ws, ".glacier", "studio", "archives");
            Assert.Single(Directory.GetFiles(archivesDir, "*.md"));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EditFile_NoOpGuard_RejectsIdenticalTextAndDoesNotFalseTripOscillation()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_noop_oscillation_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(ws, "FixMe.cs"), "public class FixMe { public int X => 1; }");

            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"FixMe.cs\",\"content\":\"public class FixMe { public int X => 2; }\"}}</tool_call>");
            mockHttp.QueueResponse("<tool_call>{\"name\":\"run_command\",\"arguments\":{\"command\":\"exit 1\"}}</tool_call>");
            // Agent retries edit_file with identical old_text and new_text (no-op) -> must reject with IsSuccess=false and NOT trip [Oscillation detected]
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"FixMe.cs\",\"old_text\":\"public int X => 2;\",\"new_text\":\"public int X => 2;\"}}</tool_call>");
            // Agent writes identical content via write_file (no-op hash) -> must NOT trip [Oscillation detected]
            mockHttp.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"FixMe.cs\",\"content\":\"public class FixMe { public int X => 2; }\"}}</tool_call>");
            // Real fix
            mockHttp.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"FixMe.cs\",\"old_text\":\"public int X => 2;\",\"new_text\":\"public int X => 3;\"}}</tool_call>");
            mockHttp.QueueResponse("Applied real fix cleanly.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                SelectedModel = "gpt-test",
                EndpointUrl = "http://127.0.0.1:19514/v1",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false,
                MaxAgentTurns = 10
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            await engine.ProcessUserMessageAsync("Fix FixMe.cs");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            var toolMsgs = state.ActiveSession.Messages.Where(m => m.Role == "tool").ToList();
            Assert.Equal(5, toolMsgs.Count);
            Assert.True(toolMsgs[2].IsError);
            Assert.Contains("identical", toolMsgs[2].Content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(toolMsgs, m => m.Content.Contains("[Oscillation detected]", StringComparison.Ordinal));
            Assert.Contains("public int X => 3;", File.ReadAllText(Path.Combine(ws, "FixMe.cs")));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Compactor_RoutesToHealthyPeerWithThinkingOff_AndFallsBackDeterministicallyUnder50Ms()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_peer_compactor_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(ws, "SPEC.md"), "SPEC_TOKEN_99: Zero allocations required.");
            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("1. Goal\n- Peer compacted.\n2. Key Interfaces\n- SPEC.md");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = "http://192.0.2.200:5055/v1",
                SelectedModel = "qwen-lead",
                EnableThinkingMode = true,
                EnableThinkingOverride = true,
                ReasoningEffort = "high",
                StrixTeamEnabled = true,
                StrixTeamEndpoint = "http://192.0.2.200:8085",
                StrixTeamStatus = new Glacier.Agent.Llm.StrixTeamStatus
                {
                    Enabled = true,
                    Ok = true,
                    Members =
                    [
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "lead", Role = "lead", Model = "qwen-lead", Enabled = true, Healthy = true },
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "beast-108", Role = "worker", Model = "qwen-35b", Enabled = true, Healthy = true },
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "worker-101", Role = "worker", Model = "qwen-14b", Enabled = true, Healthy = true },
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "a7-177", Role = "worker", Model = "gpt-oss-20b", Enabled = true, Healthy = true }
                    ]
                },
                RequireDestructiveApproval = false,
                IsAgentMode = true
            };

            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            var target = engine.ResolveFastCompactorTarget();
            Assert.True(target.IsPeerOffload);
            Assert.Equal("http://192.0.2.200:8085", target.EndpointUrl);
            Assert.Equal("a7-177", target.ModelName);

            var s = state.ActiveSession;
            s.Messages.Add(new ChatMessage { Role = "user", Content = "Follow SPEC.md" });
            for (int i = 0; i < 6; i++)
            {
                s.Messages.Add(new ChatMessage { Role = "user", Content = $"Msg {i}" });
                s.Messages.Add(new ChatMessage { Role = "assistant", Content = $"Reply {i}" });
            }

            await engine.CompactSessionHistoryAsync(s, CancellationToken.None, ws, isAutoCompaction: true);

            Assert.Single(mockHttp.CapturedRequests);
            var req = mockHttp.CapturedRequests[0];
            Assert.StartsWith("http://192.0.2.200:8085/v1/chat/completions", req.Url, StringComparison.OrdinalIgnoreCase);

            using var doc = JsonDocument.Parse(req.Content);
            Assert.Equal("a7-177", doc.RootElement.GetProperty("model").GetString());
            Assert.False(doc.RootElement.GetProperty("enable_thinking").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
            Assert.Equal("off", doc.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.Equal(1024, doc.RootElement.GetProperty("max_tokens").GetInt32());

            // Verify fast deterministic fallback (< 50ms) when LLM fails/times out
            using var failHttp = new HttpClient(new FailingCompactorHandler());
            state.StrixTeamStatus = null;
            using var failEngine = new GlacierAgentEngine(
                failHttp,
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            for (int i = 0; i < 4; i++)
            {
                s.Messages.Insert(1, new ChatMessage { Role = "user", Content = $"Extra {i}" });
                s.Messages.Insert(2, new ChatMessage { Role = "assistant", Content = $"ExtraReply {i}" });
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            await failEngine.CompactSessionHistoryAsync(s, CancellationToken.None, ws, isAutoCompaction: true, llmTimeout: TimeSpan.FromMilliseconds(20));
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 50, $"Deterministic fallback took {sw.ElapsedMilliseconds}ms, expected < 50ms");
            Assert.Contains("Deterministic Ground-Truth Snapshot", s.Messages[0].Content);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task HardShrinkCheckpoint_Shrinks120KPlusHistoryUnder25K_Preserving6MessageTailAndSpecInfo()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_hardshrink_120k_").FullName;
        try
        {
            var mockHttp = new CapturingMockHttpMessageHandler();
            mockHttp.QueueResponse("Hard-shrunk successfully.");

            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.RemoteOpenAI,
                EndpointUrl = "http://127.0.0.1:19515/v1",
                SelectedModel = "gpt-test",
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false
            };
            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(mockHttp),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Implement parser strictly per SPEC.md" });
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Reading SPEC.md",
                ToolCalls = [new AgentToolCallRecord { Id = "c_spec", ToolName = "read_file", ArgumentsJson = "{\"path\":\"SPEC.md\"}" }]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = "c_spec",
                ToolName = "read_file",
                Content = "SPEC_CONTRACT_ALPHA: Must keep exact 1-based line numbers."
            });

            // Add > 160K chars across earlier turns plus clean 6-message active tail
            for (int i = 0; i < 8; i++)
            {
                string id = $"big_{i}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"Inspecting file {i}",
                    ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = $"{{\"path\":\"src/File{i}.cs\"}}" }]
                });
                session.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = id,
                    ToolName = "read_file",
                    Content = $"LARGE_FILE_{i}_" + new string('D', 21_000)
                });
            }

            // Last 6 messages form the active tail (3 user + 3 assistant)
            for (int t = 0; t < 3; t++)
            {
                session.Messages.Add(new ChatMessage { Role = "user", Content = $"ActiveTailUser_{t}" });
                session.Messages.Add(new ChatMessage { Role = "assistant", Content = $"ActiveTailAssistant_{t}" });
            }

            Assert.True(StudioContextCompactor.EstimateHistoryChars(session.Messages) > 160_000);

            await engine.ProcessUserMessageAsync("ActiveTailFinalPrompt");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            // Note: ProcessUserMessageAsync appended "ActiveTailFinalPrompt" + final assistant reply, so at Turn 1 checkpoint
            // the tail of 6 messages before Turn 1 had ActiveTailUser_0..ActiveTailFinalPrompt; total history must be < 25K chars!
            int postShrinkChars = StudioContextCompactor.EstimateHistoryChars(session.Messages);
            Assert.True(postShrinkChars < 25_000, $"Expected < 25,000 chars after hard shrink, got {postShrinkChars}");

            string handoff = session.Messages[0].Content;
            Assert.Contains("SPEC_CONTRACT_ALPHA", handoff);
            Assert.Contains("Deterministic Ground-Truth Snapshot", handoff);

            // Verify 6-message active tail at checkpoint was preserved
            Assert.Contains(session.Messages, m => m.Content.Contains("ActiveTailUser_1", StringComparison.Ordinal));
            Assert.Contains(session.Messages, m => m.Content.Contains("ActiveTailAssistant_2", StringComparison.Ordinal));
            Assert.Contains(session.Messages, m => m.Content.Contains("ActiveTailFinalPrompt", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task AsyncPeerPreWarm_OffloadsToPeerAt85K_AndConsumedAtMidTurnHardShrink()
    {
        string ws = Directory.CreateTempSubdirectory("glacier_peer_prewarm_").FullName;
        try
        {
            File.WriteAllText(Path.Combine(ws, "ChunkA.txt"), "CHUNK_A_" + new string('A', 26_000));
            File.WriteAllText(Path.Combine(ws, "ChunkB.txt"), "CHUNK_B_" + new string('B', 32_000));

            var routingHandler = new PreWarmRoutingMockHandler();
            var state = new GlacierStudioState(ws)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = "http://192.0.2.200:5055/v1",
                SelectedModel = "lead-model",
                StrixTeamEnabled = true,
                StrixTeamEndpoint = "http://192.0.2.200:8085",
                StrixTeamStatus = new Glacier.Agent.Llm.StrixTeamStatus
                {
                    Enabled = true,
                    Ok = true,
                    Members =
                    [
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "lead", Role = "lead", Model = "lead-model", Enabled = true, Healthy = true },
                        new Glacier.Agent.Llm.StrixTeamMemberStatus { Id = "a7-177", Role = "worker", Model = "gpt-oss-20b", Enabled = true, Healthy = true }
                    ]
                },
                IsAgentMode = true,
                RequireDestructiveApproval = false,
                BypassIntentRouter = true,
                EnableMemory = false,
                EnableSkills = false,
                PersistSessions = false,
                MaxAgentTurns = 6
            };

            using var console = new GlacierConsoleService(ws);
            using var graph = new GlacierWorkspaceGraphService(ws, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
            using var engine = new GlacierAgentEngine(
                new HttpClient(routingHandler),
                state,
                console,
                new GlacierDocTreePreviewService(ws),
                new GlacierMcpManager(ws),
                graphService: graph,
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            // Start under 160K (~148K) so Turn 1 doesn't trigger between-stage compact; Turn 1 reads ChunkA+ChunkB (~48K -> >=180K)
            // -> Turn 2 pre-warms peer and returns prompt_tokens=74000 -> Turn 3 consumes pre-warm at mid-turn hard-shrink!
            session.Messages.Add(new ChatMessage { Role = "user", Content = "Start prewarm test" });
            for (int i = 0; i < 6; i++)
            {
                string id = $"pw_{i}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"Step {i}",
                    ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/Init.cs\"}" }]
                });
                session.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = id,
                    ToolName = "read_file",
                    Content = $"INIT_{i}_" + new string('I', 24_500)
                });
            }

            await engine.ProcessUserMessageAsync("Read ChunkA then ChunkB");

            Assert.Equal(AgentExecutionStatus.Completed, state.ExecutionStatus);
            Assert.True(routingHandler.PeerCompactorBodies.Count == 1, $"Expected exactly 1 peer pre-warm request, got {routingHandler.PeerCompactorBodies.Count}");
            Assert.Contains("PREWARM_PEER_SUMMARY", state.ActiveSession.Messages[0].Content);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    private sealed class PreWarmRoutingMockHandler : HttpMessageHandler
    {
        private int _leadTurn;
        public List<string> PeerCompactorBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.ToString() ?? "";
            string body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : "";
            using var doc = JsonDocument.Parse(body);
            string model = doc.RootElement.GetProperty("model").GetString() ?? "";

            string replyText;
            int promptTokens = 0;
            if (url.Contains(":8085", StringComparison.Ordinal) && model == "a7-177")
            {
                PeerCompactorBodies.Add(body);
                replyText = "1. Goal\n- PREWARM_PEER_SUMMARY";
            }
            else
            {
                int turn = Interlocked.Increment(ref _leadTurn);
                if (turn == 1)
                {
                    replyText =
                        "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"ChunkA.txt\"}}</tool_call>\n" +
                        "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"ChunkB.txt\"}}</tool_call>";
                }
                else if (turn == 2)
                {
                    promptTokens = 74_000;
                    replyText = "<tool_call>{\"name\":\"list_directory\",\"arguments\":{\"path\":\".\"}}</tool_call>";
                }
                else
                {
                    replyText = "Finished after consuming peer pre-warm.";
                }
            }

            object payloadObj = promptTokens > 0
                ? new
                {
                    choices = new[] { new { delta = new { content = replyText } } },
                    usage = new { prompt_tokens = promptTokens, completion_tokens = 20, total_tokens = promptTokens + 20 }
                }
                : new
                {
                    choices = new[] { new { delta = new { content = replyText } } }
                };
            var chunk = JsonSerializer.Serialize(payloadObj);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class FailingCompactorHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("Simulated fast endpoint failure");
    }
}
