namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Bunit;
using Glacier.Studio.Components;
using Glacier.Studio.Components.Chat;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioSessionForkTests : IDisposable
{
    private readonly string _tempDir;

    public StudioSessionForkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_fork_tests_" + Guid.NewGuid().ToString("N"));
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

    private sealed class QuietStubHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"enabled":false,"members":[]}""", Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new HttpClient(_handler, disposeHandler: false);
    }

    private (TestContext Ctx, GlacierStudioState State) CreateUiContext()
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

    private static StudioSession SeedMultiTurnSession(GlacierStudioState state, string title = "Refactor Parser")
    {
        var session = state.CreateNewSession(title);
        session.ModelSnapshot = "Glacier.Inference · Qwen3-14B";
        session.Messages.Add(new ChatMessage
        {
            Id = "msg-u1",
            Role = "user",
            Content = "Inspect parser.cs",
            PromptTokens = 12
        });
        session.Messages.Add(new ChatMessage
        {
            Id = "msg-a1",
            Role = "assistant",
            Content = "Found two bugs in parser.cs.",
            ThinkingContent = "Check token loop",
            ExecutionPlan = "1. Read parser.cs",
            ModelUsed = "Qwen3-14B",
            PromptTokens = 20,
            CompletionTokens = 35,
            DurationSeconds = 1.4,
            TokensPerSecond = 25.0,
            ToolCalls = new List<AgentToolCallRecord>
            {
                new AgentToolCallRecord
                {
                    Id = "tc-1",
                    ToolName = "read_file",
                    ArgumentsJson = """{"path":"parser.cs"}""",
                    ResultOutput = "class Parser {}",
                    IsSuccess = true,
                    IsPending = false,
                    Duration = TimeSpan.FromMilliseconds(42),
                    IsExpanded = false
                }
            }
        });
        session.Messages.Add(new ChatMessage
        {
            Id = "msg-u2",
            Role = "user",
            Content = "Now rewrite the lexer too"
        });
        session.Messages.Add(new ChatMessage
        {
            Id = "msg-a2",
            Role = "assistant",
            Content = "Rewrote lexer.cs completely."
        });
        state.SaveSessionToDisk(session);
        return session;
    }

    [Fact]
    public void ForkSessionAtMessage_MidConversation_TruncatesFutureMessagesPreservesOrderAndSetsActive()
    {
        using var state = new GlacierStudioState(_tempDir);
        var source = SeedMultiTurnSession(state, "Refactor Parser");
        int notifyCount = 0;
        state.OnStateChanged += () => notifyCount++;

        var forked = state.ForkSessionAtMessage(source.Id, "msg-a1");

        Assert.NotEqual(source.Id, forked.Id);
        Assert.Equal(source.Id, forked.ParentSessionId);
        Assert.Equal("msg-a1", forked.ForkedFromMessageId);
        Assert.Equal(source.WorkspaceRoot, forked.WorkspaceRoot);
        Assert.Equal(source.ModelSnapshot, forked.ModelSnapshot);
        Assert.Equal("Refactor Parser (Fork)", forked.Title);
        Assert.Equal(forked.Id, state.ActiveSession.Id);
        Assert.Contains(state.Sessions, s => s.Id == forked.Id);
        Assert.True(notifyCount >= 1);

        // Only messages up to and including msg-a1 are kept, in original order
        Assert.Equal(2, forked.Messages.Count);
        Assert.Equal(["msg-u1", "msg-a1"], forked.Messages.Select(m => m.Id).ToArray());
        Assert.Equal("Inspect parser.cs", forked.Messages[0].Content);
        Assert.Equal("Found two bugs in parser.cs.", forked.Messages[1].Content);
        Assert.Equal("Check token loop", forked.Messages[1].ThinkingContent);
        Assert.Equal("1. Read parser.cs", forked.Messages[1].ExecutionPlan);
        Assert.Single(forked.Messages[1].ToolCalls);
        Assert.Equal("read_file", forked.Messages[1].ToolCalls[0].ToolName);

        // Parent remains untouched with all 4 messages
        Assert.Equal(4, source.Messages.Count);

        // Forking an already-forked session avoids compounding "(Fork) (Fork)"
        var secondFork = state.ForkSessionAtMessage(forked.Id, "msg-u1");
        Assert.Equal("Refactor Parser (Fork)", secondFork.Title);
        Assert.Equal(forked.Id, secondFork.ParentSessionId);
        Assert.Equal("msg-u1", secondFork.ForkedFromMessageId);
        Assert.Single(secondFork.Messages);
    }

    [Fact]
    public void ForkSessionAtMessage_DeepClonesMessagesAndToolCalls_IsolatingMutationsFromParent()
    {
        using var state = new GlacierStudioState(_tempDir);
        var source = SeedMultiTurnSession(state, "Isolation Check");

        var forked = state.ForkSessionAtMessage(source.Id, "msg-a1");

        Assert.NotSame(source.Messages, forked.Messages);
        Assert.NotSame(source.Messages[1], forked.Messages[1]);
        Assert.NotSame(source.Messages[1].ToolCalls, forked.Messages[1].ToolCalls);
        Assert.NotSame(source.Messages[1].ToolCalls[0], forked.Messages[1].ToolCalls[0]);

        // Mutate forked session messages and tool calls
        forked.Messages[1].Content = "Forked alternate answer";
        forked.Messages[1].ThinkingContent = "Forked thought";
        forked.Messages[1].ToolCalls[0].ResultOutput = "MUTATED_OUTPUT";
        forked.Messages[1].ToolCalls[0].IsExpanded = true;
        forked.Messages[1].ToolCalls.Add(new AgentToolCallRecord
        {
            Id = "tc-fork-only",
            ToolName = "write_file",
            ArgumentsJson = """{"path":"alt.cs"}"""
        });
        forked.Messages.Add(new ChatMessage
        {
            Id = "msg-fork-next",
            Role = "user",
            Content = "Branch experiment"
        });

        // Verify parent session is completely unaffected
        Assert.Equal(4, source.Messages.Count);
        Assert.Equal("Found two bugs in parser.cs.", source.Messages[1].Content);
        Assert.Equal("Check token loop", source.Messages[1].ThinkingContent);
        Assert.Single(source.Messages[1].ToolCalls);
        Assert.Equal("class Parser {}", source.Messages[1].ToolCalls[0].ResultOutput);
        Assert.False(source.Messages[1].ToolCalls[0].IsExpanded);

        // Mutate parent and confirm fork stays unaffected
        source.Messages[0].Content = "Parent edited";
        Assert.Equal("Inspect parser.cs", forked.Messages[0].Content);
    }

    [Fact]
    public void ForkSessionAtMessage_PersistsAndReloadsThroughStudioJsonContext()
    {
        string forkedId;
        string sourceId;
        using (var state = new GlacierStudioState(_tempDir))
        {
            var source = SeedMultiTurnSession(state, "Persisted Fork");
            sourceId = source.Id;

            var forked = state.ForkSessionAtMessage(source.Id, "msg-a1");
            forkedId = forked.Id;

            // Direct AOT JSON context round-trip check
            string json = JsonSerializer.Serialize(forked, StudioJsonContext.Indented.StudioSession);
            Assert.Contains("\"ParentSessionId\"", json);
            Assert.Contains("\"ForkedFromMessageId\"", json);

            var deserialized = JsonSerializer.Deserialize(json, StudioJsonContext.Default.StudioSession);
            Assert.NotNull(deserialized);
            Assert.Equal(sourceId, deserialized!.ParentSessionId);
            Assert.Equal("msg-a1", deserialized.ForkedFromMessageId);
            Assert.Equal(2, deserialized.Messages.Count);
            Assert.Single(deserialized.Messages[1].ToolCalls);
            Assert.Equal("read_file", deserialized.Messages[1].ToolCalls[0].ToolName);
        }

        // Reload from disk with a brand-new GlacierStudioState instance
        using var reloadedState = new GlacierStudioState(_tempDir);
        var reloadedFork = reloadedState.Sessions.FirstOrDefault(s => s.Id == forkedId);
        Assert.NotNull(reloadedFork);
        Assert.Equal(sourceId, reloadedFork!.ParentSessionId);
        Assert.Equal("msg-a1", reloadedFork.ForkedFromMessageId);
        Assert.Equal("Persisted Fork (Fork)", reloadedFork.Title);
        Assert.Equal(["msg-u1", "msg-a1"], reloadedFork.Messages.Select(m => m.Id).ToArray());
    }

    [Theory]
    [InlineData(null, "msg-a1")]
    [InlineData("", "msg-a1")]
    [InlineData("   ", "msg-a1")]
    [InlineData("missing-session", "msg-a1")]
    public void ForkSessionAtMessage_InvalidOrMissingSession_ThrowsArgumentException(string? sessionId, string messageId)
    {
        using var state = new GlacierStudioState(_tempDir);
        SeedMultiTurnSession(state);

        Assert.Throws<ArgumentException>(() => state.ForkSessionAtMessage(sessionId!, messageId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("non-existent-msg")]
    public void ForkSessionAtMessage_InvalidOrMissingMessage_ThrowsArgumentException(string? messageId)
    {
        using var state = new GlacierStudioState(_tempDir);
        var source = SeedMultiTurnSession(state);

        Assert.Throws<ArgumentException>(() => state.ForkSessionAtMessage(source.Id, messageId!));
    }

    [Fact]
    public void MessageTurnCard_IdleVsExecuting_ControlsForkButtonVisibilityAndCallback()
    {
        using var bunit = new TestContext();
        bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        using var state = new GlacierStudioState(_tempDir);
        state.ExecutionStatus = AgentExecutionStatus.Idle;
        bunit.Services.AddSingleton(state);

        var assistantTurn = new DisplayTurn("assistant", new List<ChatMessage>
        {
            new ChatMessage { Id = "a-step-1", Role = "assistant", Content = "Step 1" },
            new ChatMessage { Id = "a-step-2", Role = "assistant", Content = "Final answer" }
        });

        string? forkedMessageId = null;
        var cut = bunit.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, assistantTurn)
            .Add(p => p.IsLastTurn, true)
            .Add(p => p.OnForkTurn, id => { forkedMessageId = id; }));

        var forkBtn = cut.Find("[data-testid='fork-turn-btn']");
        Assert.Contains("gs-msg-footer-fork-btn", forkBtn.ClassList);
        Assert.False(string.IsNullOrWhiteSpace(forkBtn.GetAttribute("title")));
        Assert.Equal("Fork", forkBtn.TextContent.Trim());

        forkBtn.Click();
        Assert.Equal("a-step-2", forkedMessageId);

        // When executing, Fork button must be hidden
        state.ExecutionStatus = AgentExecutionStatus.StreamingResponse;
        cut.Render();
        Assert.Empty(cut.FindAll("[data-testid='fork-turn-btn']"));

        // Also verify user turn renders Fork when idle and hides when executing
        state.ExecutionStatus = AgentExecutionStatus.Idle;
        string? forkedUserMsgId = null;
        var userTurn = new DisplayTurn("user", new List<ChatMessage>
        {
            new ChatMessage { Id = "u-msg-1", Role = "user", Content = "Hello branch" }
        });
        var userCut = bunit.RenderComponent<MessageTurnCard>(ps => ps
            .Add(p => p.Turn, userTurn)
            .Add(p => p.OnForkTurn, id => { forkedUserMsgId = id; }));

        var userForkBtn = userCut.Find("[data-testid='fork-turn-btn']");
        userForkBtn.Click();
        Assert.Equal("u-msg-1", forkedUserMsgId);

        state.ExecutionStatus = AgentExecutionStatus.Thinking;
        userCut.Render();
        Assert.Empty(userCut.FindAll("[data-testid='fork-turn-btn']"));
    }

    [Fact]
    public async Task GlacierStudioMain_ClickingForkButtonOnEarlierTurn_CreatesLinkedForkSession()
    {
        var (ctx, state) = CreateUiContext();
        using var bunit = ctx;
        var source = SeedMultiTurnSession(state, "Main Thread");

        var cut = await bunit.RenderSettledStudioAsync();

        // Turns: [0]=msg-u1, [1]=msg-a1, [2]=msg-u2, [3]=msg-a2
        var forkButtons = cut.FindAll("[data-testid='fork-turn-btn']");
        Assert.Equal(4, forkButtons.Count);

        // Click Fork on turn [1] (msg-a1)
        forkButtons[1].Click();

        var active = state.ActiveSession;
        Assert.NotEqual(source.Id, active.Id);
        Assert.Equal(source.Id, active.ParentSessionId);
        Assert.Equal("msg-a1", active.ForkedFromMessageId);
        Assert.Equal("Main Thread (Fork)", active.Title);
        Assert.Equal(["msg-u1", "msg-a1"], active.Messages.Select(m => m.Id).ToArray());
        Assert.Equal(4, source.Messages.Count);
    }
}
