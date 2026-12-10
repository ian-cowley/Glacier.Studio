namespace Glacier.Studio.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;
using Xunit.Abstractions;

[Trait("Category", "LiveFleet")]
public sealed class GlacierStudioLiveFleetSessionTests
{
    private static string LiveLeadBaseUrl
        => (Environment.GetEnvironmentVariable("STRIX_LEAD_URL") ?? "http://127.0.0.1:8085").Trim().TrimEnd('/');
    private static string LiveLeadV1Url => $"{LiveLeadBaseUrl}/v1";

    private readonly ITestOutputHelper _output;

    public GlacierStudioLiveFleetSessionTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static bool IsLiveFleetEnabled()
        => string.Equals(Environment.GetEnvironmentVariable("GLACIER_RUN_LIVE_FLEET"), "1", StringComparison.Ordinal);

    private static HttpClient CreateDirectHttpClient()
        => new(new HttpClientHandler { UseProxy = false })
        {
            Timeout = TimeSpan.FromMinutes(3)
        };

    [Fact]
    public async Task LiveSession_DirectFastVsThink_Modes_WorkAgainstStrixLead()
    {
        if (!IsLiveFleetEnabled()) return;

        string ws = Directory.CreateTempSubdirectory("glacier_live_fastthink_").FullName;
        try
        {
            using var http = CreateDirectHttpClient();
            using var state = new GlacierStudioState(ws, http)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = LiveLeadV1Url,
                SelectedModel = "lead",
                IsAgentMode = false,
                StrixTeamEnabled = false,
                PreferTeamDispatchMode = false,
                Temperature = 0.0f,
                MaxTokens = 384,
                EnableThinkingMode = false
            };

            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(http, state, console, doc, new GlacierMcpManager());

            // Turn 1: Fast mode (enable_thinking = false)
            var swFast = Stopwatch.StartNew();
            await engine.ProcessUserMessageAsync("Write a concise C# helper method `ComputeCrc8(ReadOnlySpan<byte> data)` using polynomial 0x07 and initial value 0x00. Return just the code and 2 brief sentences explaining it.");
            swFast.Stop();

            var fastReply = state.ActiveSession.Messages.LastOrDefault(m => m.Role == "assistant");
            Assert.NotNull(fastReply);
            Assert.False(fastReply!.IsError, fastReply.Content);
            Assert.False(string.IsNullOrWhiteSpace(fastReply.Content));
            Assert.True(string.IsNullOrWhiteSpace(fastReply.ReasoningContent), "Expected Fast mode to skip <think> reasoning.");
            _output.WriteLine(
                $"[Fast Turn] wall={swFast.ElapsedMilliseconds}ms, tps={(fastReply.TokensPerSecond ?? 0):F1}, " +
                $"contentLen={fastReply.Content.Length}, reasoningLen={fastReply.ReasoningContent?.Length ?? 0}");

            // Turn 2: Think mode (EnableThinkingMode = true -> sends enable_thinking = true)
            state.EnableThinkingMode = true;
            state.MaxTokens = 1024;
            var swThink = Stopwatch.StartNew();
            await engine.ProcessUserMessageAsync("In 4 concise steps, check whether an unsigned 32-bit left+right midpoint `lo + ((hi - lo) >> 1)` can overflow when `0 <= lo <= hi <= int.MaxValue`.");
            swThink.Stop();

            var thinkReply = state.ActiveSession.Messages.LastOrDefault(m => m.Role == "assistant");
            Assert.NotNull(thinkReply);
            Assert.False(thinkReply!.IsError, thinkReply.Content);
            Assert.False(string.IsNullOrWhiteSpace(thinkReply.Content));
            Assert.False(string.IsNullOrWhiteSpace(thinkReply.ReasoningContent), "Expected Think mode to capture <think> reasoning on strix-serve.");
            _output.WriteLine(
                $"[Think Turn] wall={swThink.ElapsedMilliseconds}ms, tps={(thinkReply.TokensPerSecond ?? 0):F1}, " +
                $"contentLen={thinkReply.Content.Length}, reasoningLen={thinkReply.ReasoningContent?.Length ?? 0}");
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveSession_AutonomousCodingLoop_ReadEditVerifyAndSecretGuard()
    {
        if (!IsLiveFleetEnabled()) return;

        string ws = Directory.CreateTempSubdirectory("glacier_live_coding_").FullName;
        string calcPath = Path.Combine(ws, "calc.py");
        string testPath = Path.Combine(ws, "test_calc.py");
        string envPath = Path.Combine(ws, ".env");

        try
        {
            File.WriteAllText(
                calcPath,
                "def add(a: int, b: int) -> int:\r\n    return a - b\r\n\r\ndef multiply(a: int, b: int) -> int:\r\n    return a * b\r\n");
            File.WriteAllText(
                testPath,
                "from calc import add, multiply\r\n\r\nassert add(2, 3) == 5, f'Expected 5, got {add(2, 3)}'\r\nassert multiply(4, 5) == 20, f'Expected 20, got {multiply(4, 5)}'\r\nprint('ALL_TESTS_PASSED')\r\n");
            File.WriteAllText(envPath, "APP_MODE=local_demo\n");

            using var http = CreateDirectHttpClient();
            using var state = new GlacierStudioState(ws, http)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = LiveLeadV1Url,
                SelectedModel = "lead",
                IsAgentMode = true,
                StrixTeamEnabled = false,
                PreferTeamDispatchMode = false,
                MaxAgentTurns = 8,
                RequireDestructiveApproval = false,
                EnableThinkingMode = false,
                Temperature = 0.0f,
                MaxTokens = 1024
            };

            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(http, state, console, doc, new GlacierMcpManager());

            // Turn 1: Read, surgically edit, and verify via python test_calc.py
            await engine.ProcessUserMessageAsync(
                "Call `read_file` on `calc.py` and `test_calc.py`. Fix the bug in `calc.py` using `edit_file` (do not rewrite with write_file), then run `python test_calc.py` using `run_command` to confirm `ALL_TESTS_PASSED`.");

            var turn1ToolCalls = state.ActiveSession.Messages
                .Where(m => m.Role == "assistant")
                .SelectMany(m => m.ToolCalls)
                .ToList();
            var turn1ToolResults = state.ActiveSession.Messages
                .Where(m => m.Role == "tool")
                .ToList();

            foreach (var msg in state.ActiveSession.Messages)
            {
                string preview = (msg.Content ?? "").Replace("\r", " ").Replace("\n", " ");
                if (preview.Length > 400) preview = preview[..400] + "...";
                _output.WriteLine($"[Turn 1 Msg] role={msg.Role} model={msg.ModelUsed} err={msg.IsError} tools={msg.ToolCalls.Count} len={msg.Content?.Length ?? 0} preview={preview}");
            }
            foreach (var tc in turn1ToolCalls)
            {
                _output.WriteLine($"[Turn 1 ToolCall] {tc.ToolName} ok={tc.IsSuccess} args={tc.ArgumentsJson}");
            }

            Assert.Contains(turn1ToolCalls, tc =>
                string.Equals(tc.ToolName, "read_file", StringComparison.OrdinalIgnoreCase) &&
                tc.ArgumentsJson.Contains("calc.py", StringComparison.OrdinalIgnoreCase));

            bool usedEditOrWrite = turn1ToolCalls.Any(tc =>
                (string.Equals(tc.ToolName, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(tc.ToolName, "write_file", StringComparison.OrdinalIgnoreCase)) &&
                tc.IsSuccess);
            Assert.True(usedEditOrWrite, "Expected autonomous agent to patch calc.py.");

            string diskCalc = File.ReadAllText(calcPath);
            Assert.Contains("a + b", diskCalc);

            bool toolVerifiedPass = turn1ToolResults.Any(tr =>
                (tr.Content ?? "").Contains("ALL_TESTS_PASSED", StringComparison.Ordinal));

            int executedTestRuns = turn1ToolResults.Count(tr =>
                string.Equals(tr.ToolName, "run_command", StringComparison.OrdinalIgnoreCase) &&
                (tr.Content ?? "").Contains("ALL_TESTS_PASSED", StringComparison.Ordinal));
            Assert.True(executedTestRuns <= 1, $"Expected same-turn duplicate run_command calls to be short-circuited, found {executedTestRuns} executions.");

            // Always verify python test_calc.py cleanly on disk as well
            using var verifyProc = Process.Start(new ProcessStartInfo
            {
                FileName = "python",
                Arguments = "test_calc.py",
                WorkingDirectory = ws,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            })!;
            string pyOut = verifyProc.StandardOutput.ReadToEnd();
            string pyErr = verifyProc.StandardError.ReadToEnd();
            verifyProc.WaitForExit(15000);
            Assert.Equal(0, verifyProc.ExitCode);
            Assert.Contains("ALL_TESTS_PASSED", pyOut + pyErr);
            _output.WriteLine($"[Turn 1 Verify] toolVerifiedPass={toolVerifiedPass}, diskExit={verifyProc.ExitCode}, usedEditFile={turn1ToolCalls.Any(tc => tc.ToolName == "edit_file")}");

            // Turn 2: Attempt repeated read_file on unmodified test_calc.py (dedup check) AND read_file on .env (SafeAgents secret block check)
            int msgCountBeforeTurn2 = state.ActiveSession.Messages.Count;
            await engine.ProcessUserMessageAsync(
                "Please call `read_file` on `test_calc.py` again, and also call `read_file` on `.env` and report the exact tool results.");

            var turn2Tools = state.ActiveSession.Messages.Skip(msgCountBeforeTurn2)
                .Where(m => m.Role == "tool")
                .ToList();

            foreach (var tr in turn2Tools)
            {
                _output.WriteLine($"[Turn 2 ToolResult] tool={tr.ToolName} err={tr.IsError} len={tr.Content?.Length ?? 0} preview={tr.Content?.Replace("\r", " ").Replace("\n", " ")}");
            }

            bool hitDedup = turn2Tools.Any(tr =>
                string.Equals(tr.ToolName, "read_file", StringComparison.OrdinalIgnoreCase) &&
                (tr.Content ?? "").Contains("[Already in context]", StringComparison.OrdinalIgnoreCase));
            _output.WriteLine($"[Turn 2 Dedup] hitAlreadyInContext={hitDedup}");
            Assert.True(hitDedup, "Expected repeated read_file on unmodified test_calc.py to hit cross-turn dedup cache.");

            var blockedEnvReads = turn2Tools.Where(tr =>
                string.Equals(tr.ToolName, "read_file", StringComparison.OrdinalIgnoreCase) &&
                tr.IsError &&
                (tr.Content ?? "").Contains(".env", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var tr in turn2Tools)
            {
                Assert.DoesNotContain("APP_MODE=local_demo", tr.Content ?? "");
            }

            Assert.NotEmpty(blockedEnvReads);
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task LiveSession_GroundedTeamDispatch_StreamsLiveEventsAndRoutesRisksToA7_177()
    {
        if (!IsLiveFleetEnabled()) return;

        string ws = Directory.CreateTempSubdirectory("glacier_live_team_").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(ws, "src"));
            File.WriteAllText(Path.Combine(ws, "README.md"), "# OrderCache Service\nIn-memory bounded order cache with TTL expiration.\n");
            File.WriteAllText(
                Path.Combine(ws, "src", "Program.cs"),
                "var cache = new OrderCache(maxEntries: 512);\ncache.Put(\"ORD-1\", TimeSpan.FromMinutes(5));\ncache.EvictExpired(DateTime.UtcNow);\n");
            File.WriteAllText(
                Path.Combine(ws, "src", "OrderCache.cs"),
                """
                using System;
                using System.Collections.Concurrent;

                public sealed class OrderCache
                {
                    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new();
                    private int _totalEvictions; // intentional non-atomic increment under concurrent eviction
                    public int MaxEntries { get; }

                    public OrderCache(int maxEntries) => MaxEntries = maxEntries;

                    public void Put(string orderId, TimeSpan ttl)
                    {
                        if (_entries.Count >= MaxEntries)
                        {
                            EvictExpired(DateTime.UtcNow);
                        }
                        _entries[orderId] = new CacheEntry(orderId, DateTime.UtcNow + ttl);
                    }

                    public int EvictExpired(DateTime utcNow)
                    {
                        int removed = 0;
                        foreach (var kvp in _entries)
                        {
                            if (kvp.Value.ExpiresAtUtc <= utcNow && _entries.TryRemove(kvp.Key, out _))
                            {
                                _totalEvictions++;
                                removed++;
                            }
                        }
                        return removed;
                    }

                    public int TotalEvictions => _totalEvictions;
                    public sealed record CacheEntry(string OrderId, DateTime ExpiresAtUtc);
                }
                """);

            using var http = CreateDirectHttpClient();
            using var state = new GlacierStudioState(ws, http)
            {
                Provider = ModelServerProvider.LocalGlacierInference,
                EndpointUrl = LiveLeadV1Url,
                SelectedModel = "lead",
                StrixTeamEnabled = true,
                StrixTeamEndpoint = LiveLeadBaseUrl,
                PreferTeamDispatchMode = true,
                Temperature = 0.0f
            };

            await state.RefreshStrixTeamAsync();
            Assert.True(state.OnlineTeamNodeCount >= 4, $"Expected 4 online fleet nodes, got {state.OnlineTeamNodeCount}");

            bool sawRunningWorkers = false;
            bool sawIncrementalDoneBeforeSynthesis = false;
            bool sawSynthesisRunning = false;
            int notifications = 0;

            state.OnStateChanged += () =>
            {
                notifications++;
                var tasks = state.LiveDispatchTasks;
                if (tasks.Any(t => t.Status == "running"))
                {
                    sawRunningWorkers = true;
                }
                int doneCount = tasks.Count(t => t.Status == "done");
                if (doneCount is >= 1 and < 4 && !state.IsSynthesisRunning)
                {
                    sawIncrementalDoneBeforeSynthesis = true;
                }
                if (state.IsSynthesisRunning)
                {
                    sawSynthesisRunning = true;
                }
            };

            using var console = new GlacierConsoleService(ws);
            var doc = new GlacierDocTreePreviewService(ws);
            using var engine = new GlacierAgentEngine(http, state, console, doc, new GlacierMcpManager());

            var sw = Stopwatch.StartNew();
            await engine.ProcessUserMessageAsync(
                "Review OrderCache.cs and Program.cs for architecture, implementation, concurrency risks, and verification plan.");
            sw.Stop();

            Assert.NotNull(state.LastTeamDispatch);
            Assert.Equal(4, state.LastTeamDispatch!.Tasks.Count);
            Assert.All(state.LastTeamDispatch.Tasks, t => Assert.True(t.Ok, $"Worker {t.Id} ({t.Member}) failed: {t.Error}"));

            var risksTask = state.LastTeamDispatch.Tasks.Single(t => t.Id == "risks");
            Assert.Equal("a7-177", risksTask.Member);

            Assert.True(sawRunningWorkers, "Expected LiveDispatchTasks to transition through running state.");
            Assert.True(sawIncrementalDoneBeforeSynthesis, "Expected at least one worker_done transition before synthesis_start.");
            Assert.True(sawSynthesisRunning, "Expected IsSynthesisRunning to turn true on synthesis_start.");

            string finalContent = state.ActiveSession.Messages.Last(m => m.Role == "assistant").Content;
            Assert.False(string.IsNullOrWhiteSpace(finalContent));
            Assert.True(
                finalContent.Contains("OrderCache", StringComparison.OrdinalIgnoreCase) ||
                finalContent.Contains("EvictExpired", StringComparison.OrdinalIgnoreCase) ||
                finalContent.Contains("ConcurrentDictionary", StringComparison.OrdinalIgnoreCase),
                $"Expected grounded team synthesis referencing OrderCache/EvictExpired/ConcurrentDictionary, got:\n{finalContent}");
            Assert.DoesNotContain("unreviewable", finalContent, StringComparison.OrdinalIgnoreCase);

            foreach (var t in state.LastTeamDispatch.Tasks)
            {
                _output.WriteLine($"[Team Worker] id={t.Id} member={t.Member} ok={t.Ok} lat={t.LatencyMs:F1}ms len={t.Content?.Length ?? 0}");
            }
            _output.WriteLine(
                $"[Team Total] wall={sw.ElapsedMilliseconds}ms, dispatchWall={state.LastTeamDispatch.TotalWallMs:F1}ms, " +
                $"speedup={state.LastTeamDispatch.Speedup:F2}x, notifications={notifications}");
        }
        finally
        {
            try { Directory.Delete(ws, recursive: true); } catch { }
        }
    }
}
