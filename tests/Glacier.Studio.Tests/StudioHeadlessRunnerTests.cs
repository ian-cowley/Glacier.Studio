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
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioHeadlessRunnerTests : IDisposable
{
    private readonly string _tempRoot;

    public StudioHeadlessRunnerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_headless_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private sealed class StubSseHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();
        public List<string> RequestBodies { get; } = new();

        public void QueueResponse(string content) => _responses.Enqueue(content);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            RequestBodies.Add(body);

            string reply = _responses.Count > 0 ? _responses.Dequeue() : "Done.";
            var chunk = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        delta = new { content = reply }
                    }
                }
            });

            string sse = $"data: {chunk}\n\ndata: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static List<JsonDocument> ParseNdjson(string raw)
    {
        var docs = new List<JsonDocument>();
        foreach (string line in raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            docs.Add(JsonDocument.Parse(line));
        }
        return docs;
    }

    [Fact]
    public void IsHeadlessInvocation_And_ParseOptions_BehaveAsDocumented()
    {
        Assert.False(StudioHeadlessRunner.IsHeadlessInvocation([]));
        Assert.False(StudioHeadlessRunner.IsHeadlessInvocation(["--workspace", _tempRoot]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--headless"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--json-events"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["-p", "hi"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--prompt-file=prompt.txt"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--stdin"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--help"]));

        var opts = StudioHeadlessRunner.ParseOptions([
            "--headless",
            "--workspace", _tempRoot,
            "--provider", "LocalOllama",
            "--endpoint", "http://127.0.0.1:11434/v1",
            "--model", "qwen3-4b",
            "--read-only",
            "--auto-approve",
            "--json-events",
            "--timeout", "42",
            "--max-turns", "9",
            "-p", "Inspect project"
        ]);

        Assert.True(opts.Headless);
        Assert.Equal(_tempRoot, opts.Workspace);
        Assert.Equal("LocalOllama", opts.Provider);
        Assert.Equal("http://127.0.0.1:11434/v1", opts.Endpoint);
        Assert.Equal("qwen3-4b", opts.Model);
        Assert.True(opts.ReadOnly);
        Assert.True(opts.AutoApprove);
        Assert.True(opts.JsonEvents);
        Assert.Equal(42, opts.TimeoutSeconds);
        Assert.Equal(9, opts.MaxTurns);
        Assert.Equal("Inspect project", opts.Prompt);

        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--unknown-flag"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["-p", "a", "--prompt-file", "b.txt"]));
    }

    [Fact]
    public async Task RunAsync_HelpAndMissingPrompt_FailOrExitFastWithoutBlockingStdin()
    {
        using var helpOut = new StringWriter();
        using var helpErr = new StringWriter();
        int helpCode = await StudioHeadlessRunner.RunAsync(["--headless", "--help"], helpOut, helpErr);
        Assert.Equal(0, helpCode);
        Assert.Contains("--json-events", helpOut.ToString());
        Assert.Empty(helpErr.ToString());

        using var missOut = new StringWriter();
        using var missErr = new StringWriter();
        int missCode = await StudioHeadlessRunner.RunAsync(["--headless", "--json-events"], missOut, missErr);
        Assert.Equal(1, missCode);
        Assert.Empty(missErr.ToString());

        var docs = ParseNdjson(missOut.ToString());
        try
        {
            Assert.Equal("error", docs[0].RootElement.GetProperty("event").GetString());
            Assert.Equal("run_complete", docs[^1].RootElement.GetProperty("event").GetString());
            Assert.Equal(1, docs[^1].RootElement.GetProperty("exit_code").GetInt32());
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    [Fact]
    public async Task StudioHeadlessEventWriter_IsThreadSafe_AotSingleLineNdjson_AndRedactsSecrets()
    {
        using var sw = new StringWriter();
        var writer = new StudioHeadlessEventWriter(sw);
        string fakeKey = "AIza" + new string('Z', 32);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
        {
            writer.Write(new StudioHeadlessEvent
            {
                Event = "console_log",
                Step = i,
                Message = $"key={fakeKey} line\n{i}"
            });
        })));

        var docs = ParseNdjson(sw.ToString());
        try
        {
            Assert.Equal(16, docs.Count);
            foreach (var d in docs)
            {
                Assert.Equal("1.0", d.RootElement.GetProperty("schema_version").GetString());
                string msg = d.RootElement.GetProperty("message").GetString() ?? "";
                Assert.DoesNotContain(fakeKey, msg, StringComparison.Ordinal);
                Assert.Contains("[REDACTED_API_KEY]", msg, StringComparison.Ordinal);
            }
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    [Fact]
    public async Task RunAsync_WithAutoApprove_ExecutesToolLoop_AndEmitsNdjsonEvents()
    {
        string ws = Path.Combine(_tempRoot, "ws_auto");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "input.txt"), "hello world");

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"input.txt\"}}</tool_call>");
        handler.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"output.txt\",\"content\":\"updated\"}}</tool_call>");
        handler.QueueResponse("Completed cleanly.");
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--endpoint", "http://127.0.0.1:19111/v1",
                "--model", "test-model",
                "--auto-approve",
                "--json-events",
                "-p", "Read input and write output"
            ],
            outWriter,
            errWriter,
            httpClient: client);

        Assert.Equal(0, exit);
        Assert.Equal("updated", File.ReadAllText(Path.Combine(ws, "output.txt")));
        Assert.False(File.Exists(Path.Combine(ws, ".glacier", "studio", "studio-prefs.json")));

        var docs = ParseNdjson(outWriter.ToString());
        try
        {
            Assert.Equal("run_started", docs[0].RootElement.GetProperty("event").GetString());
            Assert.Contains(docs, d => d.RootElement.GetProperty("event").GetString() == "tool_call" && d.RootElement.GetProperty("tool").GetString() == "write_file");
            Assert.Contains(docs, d => d.RootElement.GetProperty("event").GetString() == "assistant_message");
            Assert.Equal("run_complete", docs[^1].RootElement.GetProperty("event").GetString());
            Assert.Equal(0, docs[^1].RootElement.GetProperty("exit_code").GetInt32());
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    [Fact]
    public async Task RunAsync_WithoutAutoApprove_DeniesDestructiveToolsImmediately()
    {
        string ws = Path.Combine(_tempRoot, "ws_no_approve");
        Directory.CreateDirectory(ws);

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("<tool_call>{\"name\":\"write_file\",\"arguments\":{\"path\":\"blocked.txt\",\"content\":\"x\"}}</tool_call>");
        handler.QueueResponse("Write was denied.");
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--endpoint", "http://127.0.0.1:19112/v1",
                "--model", "test-model",
                "--json-events",
                "-p", "Attempt write"
            ],
            outWriter,
            errWriter,
            httpClient: client);

        Assert.Equal(0, exit);
        Assert.False(File.Exists(Path.Combine(ws, "blocked.txt")));
        Assert.Contains(handler.RequestBodies.Skip(1), body => body.Contains("denied", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_WithReadOnlyAndAutoApprove_BlocksMutatingToolsEvenOnXmlAttempt()
    {
        string ws = Path.Combine(_tempRoot, "ws_ro");
        Directory.CreateDirectory(ws);

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("<tool_call>{\"name\":\"edit_file\",\"arguments\":{\"path\":\"a.txt\",\"old_text\":\"1\",\"new_text\":\"2\"}}</tool_call>");
        handler.QueueResponse("Read-only mode active.");
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        using var errWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--endpoint", "http://127.0.0.1:19113/v1",
                "--model", "test-model",
                "--read-only",
                "--auto-approve",
                "--json-events",
                "-p", "Try editing"
            ],
            outWriter,
            errWriter,
            httpClient: client);

        Assert.Equal(0, exit);
        Assert.Contains(handler.RequestBodies.Skip(1), body =>
            body.Contains("blocked", StringComparison.OrdinalIgnoreCase) ||
            body.Contains("read-only", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RunAsync_SupportsPromptFile_And_StdinPromptInputs()
    {
        string ws = Path.Combine(_tempRoot, "ws_inputs");
        Directory.CreateDirectory(ws);
        string promptFile = Path.Combine(_tempRoot, "prompt.txt");
        await File.WriteAllTextAsync(promptFile, "\uFEFFSummarize repository\n");

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("From file ok.");
        handler.QueueResponse("From stdin ok.");
        handler.QueueResponse("From dash ok.");
        using var client = new HttpClient(handler);

        using var out1 = new StringWriter();
        int exit1 = await StudioHeadlessRunner.RunAsync(
            ["--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19114/v1", "--model", "m", "--prompt-file", promptFile],
            out1, new StringWriter(), httpClient: client);
        Assert.Equal(0, exit1);
        Assert.Contains("From file ok.", out1.ToString());

        using var out2 = new StringWriter();
        using var stdin2 = new StringReader("\uFEFFRun stdin task");
        int exit2 = await StudioHeadlessRunner.RunAsync(
            ["--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19114/v1", "--model", "m", "--stdin"],
            out2, new StringWriter(), httpClient: client, stdin: stdin2);
        Assert.Equal(0, exit2);
        Assert.Contains("From stdin ok.", out2.ToString());

        using var out3 = new StringWriter();
        using var stdin3 = new StringReader("Run dash task");
        int exit3 = await StudioHeadlessRunner.RunAsync(
            ["--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19114/v1", "--model", "m", "--prompt-file", "-"],
            out3, new StringWriter(), httpClient: client, stdin: stdin3);
        Assert.Equal(0, exit3);
        Assert.Contains("From dash ok.", out3.ToString());
    }

    [Fact]
    public void BuildWorkspaceContextSnapshot_RedactsSecrets_AndBlocksSensitiveFiles()
    {
        string ws = Path.Combine(_tempRoot, "ws_snapshot");
        Directory.CreateDirectory(ws);
        string fakeKey = "AIza" + new string('Z', 32);
        File.WriteAllText(Path.Combine(ws, "README.md"), $"Token: {fakeKey}");
        File.WriteAllText(Path.Combine(ws, ".env"), "SECRET_KEY=super_secret_env_value_12345");

        string snapshot = GlacierAgentEngine.BuildWorkspaceContextSnapshot(
            ws,
            "README",
            [".env", "../escape.txt", "README.md"],
            graphService: null);

        Assert.Contains("README.md", snapshot, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_API_KEY]", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain(fakeKey, snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("super_secret_env_value", snapshot, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Guards_CompactInvalidatesReadCache_TrySaveArtifactBlocksSecretsAndInvalidatesCache_AndEditFileIsDestructive()
    {
        string ws = Path.Combine(_tempRoot, "ws_guards");
        Directory.CreateDirectory(ws);
        string notePath = Path.Combine(ws, "note.txt");
        File.WriteAllText(notePath, "initial-content");

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"note.txt\"}}</tool_call>");
        handler.QueueResponse("Read ok.");
        handler.QueueResponse("Compact summary text.");
        handler.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"note.txt\"}}</tool_call>");
        handler.QueueResponse("Re-read ok.");
        using var client = new HttpClient(handler);

        using var state = new GlacierStudioState(ws)
        {
            HeadlessNonInteractive = true
        };
        state.EndpointUrl = "http://127.0.0.1:19115/v1";
        state.SelectedModel = "m";

        using var console = new GlacierConsoleService(ws);
        var preview = new GlacierDocTreePreviewService(ws);
        var mcp = new GlacierMcpManager(ws);
        var graph = new GlacierWorkspaceGraphService(ws);
        var executor = new StudioFileToolExecutor(state, console, preview, graph);
        using var engine = new GlacierAgentEngine(client, state, console, preview, mcp, graph, fileToolExecutor: executor);

        // 1. TrySaveArtifact blocks secret targets & traversal, and invalidates read cache on clean write.
        Assert.False(engine.TrySaveArtifact(state.ActiveSession, ws, ".env", "bad=1", out _));
        Assert.False(engine.TrySaveArtifact(state.ActiveSession, ws, "../escape.txt", "bad=2", out _));
        Assert.True(engine.TrySaveArtifact(state.ActiveSession, ws, "note.txt", "artifact-updated", out _));
        Assert.Equal("artifact-updated", File.ReadAllText(notePath));

        // 2. First read populates dedup cache; /compact invalidates it so next read does NOT return "[Already in context]".
        await engine.ProcessUserMessageAsync("Read note.txt");
        await engine.ProcessUserMessageAsync("/compact");
        await engine.ProcessUserMessageAsync("Read note.txt again");

        string lastRequest = handler.RequestBodies[^1];
        Assert.Contains("artifact-updated", lastRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("[Already in context]", lastRequest, StringComparison.Ordinal);

        // 3. RequestToolApprovalAsync marks edit_file as IsDestructive == true.
        bool? observedDestructive = null;
        Task<bool> approvalTask = state.RequestToolApprovalAsync("edit_file", "note.txt", "+new", CancellationToken.None);
        observedDestructive = state.PendingApproval?.IsDestructive;
        state.ResolveToolApproval(false);
        bool approved = await approvalTask;

        Assert.True(observedDestructive);
        Assert.False(approved);
    }

    [Fact]
    public void IsHeadlessInvocation_And_ParseOptions_CoverAllNewFlagsAndValidation()
    {
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--chat-only"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--no-tools"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--ephemeral"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--no-save-session"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--isolated"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--session-id", "run_1"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--read-only"]));
        Assert.True(StudioHeadlessRunner.IsHeadlessInvocation(["--auto-approve"]));

        string help = StudioHeadlessRunner.GetHelpText();
        Assert.Contains("--chat-only", help);
        Assert.Contains("--reasoning-effort", help);
        Assert.Contains("off|low|medium|high|xhigh|draft", help);
        Assert.Contains("--repetition-penalty", help);
        Assert.Contains("--strix-endpoint", help);
        Assert.Contains("--isolated", help);
        Assert.Contains("--no-stream", help);

        var opts = StudioHeadlessRunner.ParseOptions([
            "--workspace", _tempRoot,
            "--provider", "RemoteCustom",
            "--endpoint", "http://192.0.2.200:8080/v1",
            "--model", "qwen3.6-35b-a3b",
            "--max-tokens", "64",
            "--temperature", "0",
            "--repetition-penalty", "1.0",
            "--no-thinking",
            "--reasoning-effort", "LOW",
            "--system-prompt", "",
            "--no-tools",
            "--no-router",
            "--strix-endpoint", "http://192.0.2.200:8085",
            "--no-team",
            "--session-id", "gauntlet_01",
            "--no-save-session",
            "--no-memory",
            "--no-mcp",
            "--isolated",
            "--no-stream",
            "--json-events",
            "-p", "Solve task"
        ]);

        Assert.True(opts.Headless);
        Assert.Equal("RemoteCustom", opts.Provider);
        Assert.Equal(64, opts.MaxTokens);
        Assert.Equal(0f, opts.Temperature);
        Assert.Equal(1.0f, opts.RepetitionPenalty);
        Assert.False(opts.EnableThinking);
        Assert.Equal("low", opts.ReasoningEffort);
        Assert.Equal("", opts.SystemPrompt);
        Assert.True(opts.NoSystemPrompt);
        Assert.True(opts.ChatOnly);
        Assert.True(opts.NoRouter);
        Assert.Equal("http://192.0.2.200:8085", opts.StrixEndpoint);
        Assert.True(opts.NoTeam);
        Assert.Equal("gauntlet_01", opts.SessionId);
        Assert.True(opts.Ephemeral);
        Assert.True(opts.NoMemory);
        Assert.True(opts.NoMcp);
        Assert.True(opts.Isolated);
        Assert.False(opts.Stream);

        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--no-team", "--team"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--no-system-prompt", "--system-prompt", "sys"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--system-prompt", "sys", "--system-prompt-file", "sys.txt"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--session-id", "../escape"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--reasoning-effort", "extreme"]));
        Assert.Throws<ArgumentException>(() => StudioHeadlessRunner.ParseOptions(["--max-tokens", "0"]));

        var xhighOpts = StudioHeadlessRunner.ParseOptions(["--reasoning-effort", "XHIGH", "-p", "Hi"]);
        Assert.Equal("xhigh", xhighOpts.ReasoningEffort);

        var draftOpts = StudioHeadlessRunner.ParseOptions(["--reasoning-effort", "DRAFT", "-p", "Hi"]);
        Assert.Equal("draft", draftOpts.ReasoningEffort);
    }

    [Fact]
    public void HttpClientFactory_BypassesLoopbackMdnsAndLanIps_AndNormalizeOpenAiV1StripsChatCompletions()
    {
        static string Ipv4(int a, int b, int c, int d) => $"{a}.{b}.{c}.{d}";

        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://127.0.0.1:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://[::1]:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://localhost:5055/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://node.localhost:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://beast.local:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri($"http://{Ipv4(10, 0, 0, 5)}:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri($"http://{Ipv4(172, 16, 0, 1)}:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri($"http://{Ipv4(172, 31, 255, 254)}:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri($"http://{Ipv4(192, 168, 1, 20)}:8085/v1/team")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://169.254.1.10:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://[fc00::1]:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://[fe80::1%eth0]:8080/v1")));
        Assert.True(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri($"http://[::ffff:{Ipv4(192, 168, 1, 20)}]:8080/v1")));

        Assert.False(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("https://api.openai.com/v1")));
        Assert.False(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://172.15.255.254:8080/v1")));
        Assert.False(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://172.32.0.1:8080/v1")));
        Assert.False(GlacierStudioHttpClientFactory.IsBypassedUri(new Uri("http://8.8.8.8:8080/v1")));

        Assert.Equal("http://192.0.2.200:8080/v1", GlacierRuntimeLauncherService.NormalizeOpenAiV1Endpoint("http://192.0.2.200:8080/v1/chat/completions"));
        Assert.Equal("http://192.0.2.200:8080/v1", GlacierRuntimeLauncherService.NormalizeOpenAiV1Endpoint("http://192.0.2.200:8080/"));
    }

    [Fact]
    public async Task RunAsync_ChatOnly_PreservesToolCallTags_OmitsSystemPromptAndRepetitionPenalty_AndAppliesSampling()
    {
        string ws = Path.Combine(_tempRoot, "ws_chat_only");
        Directory.CreateDirectory(ws);

        using var handler = new StubSseHttpMessageHandler();
        string rawToolSchemaOutput = "<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"a.cs\"}}</tool_call>";
        handler.QueueResponse(rawToolSchemaOutput);
        handler.QueueResponse("Custom sys response.");
        using var client = new HttpClient(handler);

        using var out1 = new StringWriter();
        int exit1 = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1",
                "--model", "qwen3.6-35b-a3b",
                "--chat-only",
                "--no-system-prompt",
                "--temperature", "0",
                "--repetition-penalty", "1.0",
                "--max-tokens", "64",
                "--no-thinking",
                "--reasoning-effort", "low",
                "--json-events",
                "-p", "Emit tool call schema"
            ],
            out1, new StringWriter(), httpClient: client);

        Assert.Equal(0, exit1);
        Assert.Single(handler.RequestBodies);

        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        var root = reqDoc.RootElement;
        Assert.Equal(0.0, root.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(64, root.GetProperty("max_tokens").GetInt32());
        Assert.False(root.TryGetProperty("repetition_penalty", out _));
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.GetProperty("enable_thinking").GetBoolean());
        Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());

        var msgs = root.GetProperty("messages");
        Assert.Equal(1, msgs.GetArrayLength());
        Assert.Equal("user", msgs[0].GetProperty("role").GetString());

        var docs = ParseNdjson(out1.ToString());
        try
        {
            var assistantEvt = docs.First(d => d.RootElement.GetProperty("event").GetString() == "assistant_message").RootElement;
            Assert.Equal(rawToolSchemaOutput, assistantEvt.GetProperty("message").GetString());
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }

        // Verify custom --system-prompt in --chat-only emits exact prompt without PowerShell header
        using var out2 = new StringWriter();
        int exit2 = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1",
                "--model", "qwen3.6-35b-a3b",
                "--chat-only",
                "--system-prompt", "Exact benchmark prompt",
                "-p", "Hi"
            ],
            out2, new StringWriter(), httpClient: client);

        Assert.Equal(0, exit2);
        using var reqDoc2 = JsonDocument.Parse(handler.RequestBodies[1]);
        var msgs2 = reqDoc2.RootElement.GetProperty("messages");
        Assert.Equal(2, msgs2.GetArrayLength());
        Assert.Equal("system", msgs2[0].GetProperty("role").GetString());
        Assert.Equal("Exact benchmark prompt", msgs2[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task RunAsync_ReasoningEffortXhigh_ParsesCleanly_AndForwardsWirePayload()
    {
        string ws = Path.Combine(_tempRoot, "ws_xhigh");
        Directory.CreateDirectory(ws);

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("Xhigh answer.");
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1",
                "--model", "qwen3.6-35b-a3b",
                "--chat-only",
                "--no-system-prompt",
                "--thinking",
                "--reasoning-effort", "xhigh",
                "-p", "Solve carefully"
            ],
            outWriter, new StringWriter(), httpClient: client);

        Assert.Equal(0, exit);
        Assert.Single(handler.RequestBodies);

        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        var root = reqDoc.RootElement;
        Assert.Equal("xhigh", root.GetProperty("reasoning_effort").GetString());
        Assert.True(root.GetProperty("enable_thinking").GetBoolean());
        Assert.True(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task RunAsync_ReasoningEffortDraft_ParsesCleanly_AndForwardsWirePayload()
    {
        string ws = Path.Combine(_tempRoot, "ws_draft");
        Directory.CreateDirectory(ws);

        using var handler = new StubSseHttpMessageHandler();
        handler.QueueResponse("Draft answer.");
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1",
                "--model", "qwen3.6-35b-a3b",
                "--chat-only",
                "--no-system-prompt",
                "--thinking",
                "--reasoning-effort", "draft",
                "-p", "Solve quickly"
            ],
            outWriter, new StringWriter(), httpClient: client);

        Assert.Equal(0, exit);
        Assert.Single(handler.RequestBodies);

        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        var root = reqDoc.RootElement;
        Assert.Equal("draft", root.GetProperty("reasoning_effort").GetString());
        Assert.True(root.GetProperty("enable_thinking").GetBoolean());
        Assert.True(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    private sealed class CustomHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, Task<HttpResponseMessage>> _responder;
        private int _callCount;
        public List<string> RequestBodies { get; } = new();

        public CustomHttpHandler(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int idx = Interlocked.Increment(ref _callCount);
            string body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            RequestBodies.Add(body);
            return await _responder(request, idx);
        }
    }

    [Fact]
    public async Task RunAsync_NoStream_ExtractsUnclosedThinkOnLengthTruncation_AndEmitsFullTelemetry()
    {
        string ws = Path.Combine(_tempRoot, "ws_telemetry");
        Directory.CreateDirectory(ws);
        string fakeKey = "sk-proj-" + new string('A', 28);

        using var handler = new CustomHttpHandler((_, _) =>
        {
            string json = $$"""
                {
                  "choices": [
                    {
                      "finish_reason": "length",
                      "message": {
                        "role": "assistant",
                        "content": "<think>reasoning cut off with key={{fakeKey}}"
                      }
                    }
                  ],
                  "usage": {
                    "prompt_tokens": 42,
                    "completion_tokens": 128,
                    "total_tokens": 170,
                    "prompt_tokens_details": {
                      "cached_tokens": 16
                    }
                  },
                  "timings": {
                    "prompt_ms": 12.5,
                    "predicted_ms": 800.0,
                    "predicted_per_second": 160.0
                  }
                }
                """;
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            resp.Headers.TryAddWithoutValidation("X-Strix-Member", "beast-108");
            return Task.FromResult(resp);
        });
        using var client = new HttpClient(handler);

        using var outWriter = new StringWriter();
        int exit = await StudioHeadlessRunner.RunAsync(
            [
                "--headless",
                "--workspace", ws,
                "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1",
                "--model", "test-model",
                "--chat-only",
                "--no-stream",
                "--json-events",
                "-p", "Think deeply"
            ],
            outWriter, new StringWriter(), httpClient: client);

        Assert.Equal(0, exit);
        using var reqDoc = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.False(reqDoc.RootElement.GetProperty("stream").GetBoolean());
        Assert.False(reqDoc.RootElement.TryGetProperty("stream_options", out _));

        var docs = ParseNdjson(outWriter.ToString());
        try
        {
            var assistantEvt = docs.First(d => d.RootElement.GetProperty("event").GetString() == "assistant_message").RootElement;
            Assert.Equal("", assistantEvt.GetProperty("message").GetString());
            string thought = assistantEvt.GetProperty("thinking_content").GetString() ?? "";
            Assert.Contains("reasoning cut off", thought);
            Assert.DoesNotContain(fakeKey, thought);
            Assert.Contains("[REDACTED_API_KEY]", thought);
            Assert.Equal("length", assistantEvt.GetProperty("finish_reason").GetString());
            Assert.True(assistantEvt.GetProperty("truncated").GetBoolean());
            Assert.Equal(42, assistantEvt.GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(128, assistantEvt.GetProperty("completion_tokens").GetInt32());
            Assert.Equal(170, assistantEvt.GetProperty("total_tokens").GetInt32());
            Assert.Equal(16, assistantEvt.GetProperty("cached_tokens").GetInt32());
            Assert.Equal("beast-108", assistantEvt.GetProperty("strix_member").GetString());
            Assert.Equal(160.0, assistantEvt.GetProperty("tokens_per_second").GetDouble(), 1);
            Assert.True(assistantEvt.GetProperty("elapsed_ms").GetDouble() >= 0.0);

            var completeEvt = docs.First(d => d.RootElement.GetProperty("event").GetString() == "run_complete").RootElement;
            Assert.Equal(1, completeEvt.GetProperty("turns_used").GetInt32());
            Assert.Equal(0, completeEvt.GetProperty("tool_call_count").GetInt32());
            Assert.Equal("length", completeEvt.GetProperty("finish_reason").GetString());
            Assert.True(completeEvt.GetProperty("truncated").GetBoolean());
            Assert.Equal(42, completeEvt.GetProperty("prompt_tokens").GetInt32());
            Assert.Equal(128, completeEvt.GetProperty("completion_tokens").GetInt32());
            Assert.Equal("beast-108", completeEvt.GetProperty("strix_member").GetString());
        }
        finally
        {
            foreach (var d in docs) d.Dispose();
        }
    }

    [Fact]
    public async Task RunAsync_Retries429_AndDisablesSilentLocalFallbackOn500()
    {
        string ws = Path.Combine(_tempRoot, "ws_retry");
        Directory.CreateDirectory(ws);

        using var retryHandler = new CustomHttpHandler((_, count) =>
        {
            if (count == 1)
            {
                var r429 = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("{\"error\":\"rate limited\"}", Encoding.UTF8, "application/json")
                };
                r429.Headers.TryAddWithoutValidation("Retry-After", "0");
                return Task.FromResult(r429);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"content\":\"Recovered after 429\"}}]}", Encoding.UTF8, "application/json")
            });
        });
        using var retryClient = new HttpClient(retryHandler);
        using var outOk = new StringWriter();
        int exitOk = await StudioHeadlessRunner.RunAsync(
            [
                "--headless", "--workspace", ws, "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1", "--model", "m",
                "--chat-only", "--no-stream", "-p", "Retry test"
            ],
            outOk, new StringWriter(), httpClient: retryClient);
        Assert.Equal(0, exitOk);
        Assert.Equal(2, retryHandler.RequestBodies.Count);
        Assert.Contains("Recovered after 429", outOk.ToString());

        using var failHandler = new CustomHttpHandler((req, _) =>
        {
            Assert.DoesNotContain("127.0.0.1:5055", req.RequestUri?.ToString() ?? "");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("backend exploded", Encoding.UTF8, "text/plain")
            });
        });
        using var failClient = new HttpClient(failHandler);
        using var errFail = new StringWriter();
        int exitFail = await StudioHeadlessRunner.RunAsync(
            [
                "--headless", "--workspace", ws, "--provider", "RemoteCustom",
                "--endpoint", "http://192.0.2.200:8080/v1", "--model", "m",
                "--chat-only", "--no-stream", "-p", "Error test"
            ],
            new StringWriter(), errFail, httpClient: failClient);
        Assert.Equal(1, exitFail);
        Assert.Single(failHandler.RequestBodies);
        Assert.Contains("500", errFail.ToString());
    }

    [Fact]
    public async Task RunAsync_SessionIdMultiTurn_And_IsolatedZeroLeak_And_StructuredToolTelemetry()
    {
        string ws = Path.Combine(_tempRoot, "ws_session_iso");
        Directory.CreateDirectory(ws);
        File.WriteAllText(Path.Combine(ws, "sample.txt"), "alpha");
        string studioDir = Path.Combine(ws, ".glacier", "studio");
        Directory.CreateDirectory(studioDir);
        File.WriteAllText(Path.Combine(studioDir, "MEMORY.md"), "LEAK_MEMORY_MARKER");

        // 1. Multi-turn persistence with --session-id
        using var sessionHandler = new StubSseHttpMessageHandler();
        sessionHandler.QueueResponse("First answer.");
        sessionHandler.QueueResponse("Second answer.");
        using var sessionClient = new HttpClient(sessionHandler);

        int e1 = await StudioHeadlessRunner.RunAsync(
            ["--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19121/v1", "--model", "m", "--chat-only", "--session-id", "bench_s1", "-p", "First turn prompt"],
            new StringWriter(), new StringWriter(), httpClient: sessionClient);
        int e2 = await StudioHeadlessRunner.RunAsync(
            ["--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19121/v1", "--model", "m", "--chat-only", "--session-id", "bench_s1", "-p", "Second turn prompt"],
            new StringWriter(), new StringWriter(), httpClient: sessionClient);

        Assert.Equal(0, e1);
        Assert.Equal(0, e2);
        Assert.True(File.Exists(Path.Combine(studioDir, "sessions", "bench_s1.json")));
        Assert.False(File.Exists(Path.Combine(studioDir, "studio-prefs.json")));
        Assert.Contains("First turn prompt", sessionHandler.RequestBodies[1]);
        Assert.Contains("First answer.", sessionHandler.RequestBodies[1]);

        // 2. --isolated --ephemeral: zero disk writes and ignores MEMORY.md
        using var isoHandler = new StubSseHttpMessageHandler();
        isoHandler.QueueResponse("<tool_call>{\"name\":\"read_file\",\"arguments\":{\"path\":\"sample.txt\"}}</tool_call>");
        isoHandler.QueueResponse("Isolated ok.");
        using var isoClient = new HttpClient(isoHandler);
        using var isoOut = new StringWriter();

        int eIso = await StudioHeadlessRunner.RunAsync(
            [
                "--headless", "--workspace", ws, "--endpoint", "http://127.0.0.1:19122/v1", "--model", "m",
                "--isolated", "--ephemeral", "--auto-approve", "--json-events", "-p", "Read sample.txt"
            ],
            isoOut, new StringWriter(), httpClient: isoClient);

        Assert.Equal(0, eIso);
        Assert.Single(Directory.GetFiles(Path.Combine(studioDir, "sessions"), "*.json"));
        Assert.DoesNotContain("LEAK_MEMORY_MARKER", isoHandler.RequestBodies[0]);

        var isoDocs = ParseNdjson(isoOut.ToString());
        try
        {
            var toolCallEvt = isoDocs.First(d => d.RootElement.GetProperty("event").GetString() == "tool_call").RootElement;
            Assert.Equal("read_file", toolCallEvt.GetProperty("tool").GetString());
            Assert.Contains("sample.txt", toolCallEvt.GetProperty("arguments").GetString() ?? "");

            var toolResultEvt = isoDocs.First(d => d.RootElement.GetProperty("event").GetString() == "tool_result").RootElement;
            Assert.Equal("read_file", toolResultEvt.GetProperty("tool").GetString());
            Assert.True(toolResultEvt.GetProperty("success").GetBoolean());
            Assert.True(toolResultEvt.GetProperty("duration_ms").GetDouble() >= 0.0);

            var completeEvt = isoDocs.First(d => d.RootElement.GetProperty("event").GetString() == "run_complete").RootElement;
            Assert.Equal(2, completeEvt.GetProperty("turns_used").GetInt32());
            Assert.Equal(1, completeEvt.GetProperty("tool_call_count").GetInt32());
        }
        finally
        {
            foreach (var d in isoDocs) d.Dispose();
        }
    }
}
