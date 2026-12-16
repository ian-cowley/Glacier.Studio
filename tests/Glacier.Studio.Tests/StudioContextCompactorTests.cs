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
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public sealed class StudioContextCompactorTests : IDisposable
{
    private readonly string _tempRoot;

    public StudioContextCompactorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_compactor_tests_" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public async Task WriteTranscriptArchive_CreatesSequentialFiles_IncludesTools_RedactsSecrets_AndIsReadableViaReadFile()
    {
        string syntheticApiKey = "sk-" + "ant-secretkey1234567890abcdef";
        string syntheticAssignment = "api_key=" + "my_super_secret_value_1234";
        string syntheticBearer = "Bearer " + "abcdefghijklmnopqrstuvwxyz12345";
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = $"Fix auth using {syntheticApiKey} and {syntheticAssignment}" },
            new()
            {
                Role = "assistant",
                Content = "<think>Check auth file first.</think>Let me inspect Auth.cs.",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = "call_1",
                        ToolName = "read_file",
                        ArgumentsJson = "{\"path\":\"src/Auth.cs\"}"
                    }
                ]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "call_1",
                ToolName = "read_file",
                Content = $"public class Auth {{ /* token={syntheticBearer} */ }}"
            }
        };

        string rel1 = StudioContextCompactor.WriteTranscriptArchive(_tempRoot, "sess/alpha:1", messages);
        string rel2 = StudioContextCompactor.WriteTranscriptArchive(_tempRoot, "sess/alpha:1", messages);

        Assert.Equal(".glacier/studio/archives/sess_alpha_1_compact_001.md", rel1);
        Assert.Equal(".glacier/studio/archives/sess_alpha_1_compact_002.md", rel2);

        string abs1 = Path.Combine(_tempRoot, rel1.Replace('/', Path.DirectorySeparatorChar));
        string abs2 = Path.Combine(_tempRoot, rel2.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(abs1));
        Assert.True(File.Exists(abs2));

        string diskText = File.ReadAllText(abs1);
        Assert.Contains("read_file", diskText);
        Assert.Contains("src/Auth.cs", diskText);
        Assert.Contains("call_1", diskText);
        Assert.Contains("Check auth file first.", diskText);
        Assert.DoesNotContain(syntheticApiKey, diskText);
        Assert.DoesNotContain("my_super_secret_value_1234", diskText);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz12345", diskText);
        Assert.Contains("[REDACTED_", diskText);

        // Verify StudioFileToolExecutor can read the archive with start_line / end_line
        var state = new GlacierStudioState(_tempRoot) { RequireDestructiveApproval = false };
        using var console = new GlacierConsoleService(_tempRoot);
        using var graph = new GlacierWorkspaceGraphService(_tempRoot);
        var executor = new StudioFileToolExecutor(state, console, new GlacierDocTreePreviewService(_tempRoot), graph);

        var (ok, output) = await executor.ExecuteAsync(
            state.ActiveSession,
            _tempRoot,
            "read_file",
            JsonSerializer.Serialize(new { path = rel1, start_line = 1, end_line = 15 }),
            CancellationToken.None);

        Assert.True(ok, output);
        Assert.Contains("Lines 1-", output);
        Assert.Contains("Glacier Studio Session Transcript Archive", output);
    }

    [Fact]
    public void PruneStaleToolPayloads_ShrinksOlderPayloads_PreservesSafeTail_AndKeepsValidJson()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Fix the project" },
            new()
            {
                Role = "assistant",
                Content = "Writing FileA.cs",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = "call_old_write",
                        ToolName = "write_file",
                        ArgumentsJson = JsonSerializer.Serialize(new { path = "src/FileA.cs", content = new string('A', 900) })
                    }
                ]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "call_old_write",
                ToolName = "write_file",
                IsError = true,
                Content = "Build output:\n" + new string('X', 700) + "\nsrc/FileA.cs(12,5): error CS0103: The name 'Foo' does not exist\nDone."
            },
            // Tail boundary check: keepTailMessages=4 starts at index 5 (which is a "tool" message!),
            // so FindSafeTailStart must back up to index 4 (the assistant message with call_tail_1).
            new() { Role = "user", Content = "Now check FileB" },
            new()
            {
                Role = "assistant",
                Content = "Calling read_file",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "call_tail_1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/FileB.cs\"}" }
                ]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "call_tail_1",
                ToolName = "read_file",
                Content = "TAIL_PAYLOAD_" + new string('B', 900)
            },
            new()
            {
                Role = "assistant",
                Content = "Editing FileB",
                ToolCalls =
                [
                    new AgentToolCallRecord
                    {
                        Id = "call_tail_2",
                        ToolName = "edit_file",
                        ArgumentsJson = JsonSerializer.Serialize(new { path = "src/FileB.cs", old_text = new string('O', 400), new_text = new string('N', 400) })
                    }
                ]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "call_tail_2",
                ToolName = "edit_file",
                Content = "Successfully applied 1 edit(s) " + new string('Z', 700)
            }
        };

        // 8 messages, keepTailMessages = 4 -> index 4 is assistant, index 5 is tool,
        // wait: index 4 is assistant, index 5 is tool -> 8 - 4 = 4 (assistant). Let's test keepTailMessages = 3 so 8 - 3 = 5 (tool)!
        int safeStart = StudioContextCompactor.FindSafeTailStart(messages, keepTailMessages: 3);
        Assert.Equal(4, safeStart);

        int pruned = StudioContextCompactor.PruneStaleToolPayloads(
            messages,
            keepTailMessages: 3,
            minPayloadChars: 600,
            archiveRelPath: ".glacier/studio/archives/s1_compact_001.md");

        Assert.Equal(2, pruned);

        // Old write_file call args pruned while keeping valid JSON and "path"
        using var prunedArgsDoc = JsonDocument.Parse(messages[1].ToolCalls[0].ArgumentsJson);
        Assert.Equal("src/FileA.cs", prunedArgsDoc.RootElement.GetProperty("path").GetString());
        Assert.StartsWith("<pruned 900 chars;", prunedArgsDoc.RootElement.GetProperty("content").GetString());

        // Old write_file output uses concise disk-pointer stub without archive path
        Assert.StartsWith("[Pruned earlier write_file", messages[2].Content);
        Assert.Contains("current file is on disk; use read_file(path, start_line, end_line) if needed", messages[2].Content);
        Assert.DoesNotContain(".glacier/studio/archives/", messages[2].Content);

        // Tail messages (including index 4 assistant + index 5 tool) remain completely untouched!
        Assert.StartsWith("TAIL_PAYLOAD_", messages[5].Content);
        Assert.Contains(new string('O', 400), messages[6].ToolCalls[0].ArgumentsJson);
        Assert.StartsWith("Successfully applied", messages[7].Content);

        // Idempotent second pass
        int secondPass = StudioContextCompactor.PruneStaleToolPayloads(messages, keepTailMessages: 3, minPayloadChars: 600);
        Assert.Equal(0, secondPass);
    }

    [Fact]
    public async Task CompactSessionHistoryAsync_PreservesTail_IncludesGroundTruth_InvalidatesReadCache_AndFallsBackOnLlmError()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "bin"));
        File.WriteAllText(Path.Combine(_tempRoot, "src", "App.cs"), "public class App { }");
        File.WriteAllText(Path.Combine(_tempRoot, "bin", "Ignored.dll"), "binary");

        // 1. Test successful compaction with tool-aware digest, disk tree, WorkingMemory, build verdict, and cache invalidation
        var mockHandler = new CompactorMockHttpHandler();
        mockHandler.EnqueueSse("1. Goal & Spec Checklist\n- Done: App.cs created\n2. Key Interfaces\n- App");

        using var console = new GlacierConsoleService(_tempRoot);
        using var graph = new GlacierWorkspaceGraphService(_tempRoot, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
        var state = new GlacierStudioState(_tempRoot)
        {
            EndpointUrl = "http://127.0.0.1:19501/v1",
            SelectedModel = "test-model",
            RequireDestructiveApproval = false,
            IsAgentMode = true
        };
        var executor = new StudioFileToolExecutor(state, console, new GlacierDocTreePreviewService(_tempRoot), graph);
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockHandler),
            state,
            console,
            new GlacierDocTreePreviewService(_tempRoot),
            new GlacierMcpManager(_tempRoot),
            graph,
            fileToolExecutor: executor,
            enableRoutineRunner: false);

        var session = state.ActiveSession;
        session.WorkingMemory.RecordFact("App.cs compiles when Foo is defined");

        // Populate read_file dedup cache before compaction
        var (readOk1, _) = await executor.ExecuteAsync(session, _tempRoot, "read_file", "{\"path\":\"src/App.cs\"}", CancellationToken.None);
        Assert.True(readOk1);
        var (readOkDedup, dedupOut) = await executor.ExecuteAsync(session, _tempRoot, "read_file", "{\"path\":\"src/App.cs\"}", CancellationToken.None);
        Assert.True(readOkDedup);
        Assert.Contains("[Already in context]", dedupOut);

        session.Messages.Add(new ChatMessage { Role = "user", Content = "Implement App.cs and pass dotnet test" });
        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = "Running tests",
            ToolCalls = [new AgentToolCallRecord { Id = "c_test", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet test\"}" }]
        });
        session.Messages.Add(new ChatMessage
        {
            Role = "tool",
            ToolCallId = "c_test",
            ToolName = "run_command",
            IsError = true,
            Content = "Exit Code: 1\nOutput:\nsrc/App.cs(1,1): error CS0246: Foo missing\nFailed! - Failed: 1, Passed: 0"
        });
        // Add 8 tail messages (4 assistant + 4 tool) so earlier 3 messages are compacted and tail is preserved
        for (int i = 0; i < 4; i++)
        {
            string id = $"tail_{i}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"Step {i}",
                ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/App.cs\"}" }]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = id,
                ToolName = "read_file",
                Content = $"tail result {i}"
            });
        }

        await engine.CompactSessionHistoryAsync(session, CancellationToken.None, _tempRoot, isAutoCompaction: false);

        // Manual /compact still uses LLM summarizer with tool calls & results from older messages
        Assert.Single(mockHandler.CapturedBodies);
        string compactorReq = mockHandler.CapturedBodies[0];
        Assert.Contains("dotnet test", compactorReq);
        Assert.Contains("error CS0246", compactorReq);

        // Session has [handoffMessage (assistant), ...6 preservedTail messages] = 7 messages
        Assert.Equal(7, session.Messages.Count);
        Assert.Equal("assistant", session.Messages[0].Role);
        string handoff = session.Messages[0].Content;
        Assert.Contains("Deterministic Ground-Truth Snapshot", handoff);
        Assert.Contains("src/App.cs", handoff);
        Assert.DoesNotContain("Ignored.dll", handoff);
        Assert.Contains("App.cs compiles when Foo is defined", handoff);
        Assert.Contains("dotnet test", handoff);
        Assert.Contains("Failed (Exit Code 1)", handoff);
        Assert.Contains("error CS0246", handoff);
        Assert.Contains(".glacier/studio/archives/", handoff);
        Assert.Contains("Goal & Spec Checklist", handoff);
        Assert.Equal("tail result 1", session.Messages[2].Content);

        // Read cache was invalidated
        var (readOkAfter, afterOut) = await executor.ExecuteAsync(session, _tempRoot, "read_file", "{\"path\":\"src/App.cs\"}", CancellationToken.None);
        Assert.True(readOkAfter);
        Assert.DoesNotContain("[Already in context]", afterOut);

        // 2. Test graceful fallback when manual /compact summarizer throws HTTP 500
        mockHandler.EnqueueStatus(HttpStatusCode.InternalServerError, "boom");
        session.Messages.Insert(1, new ChatMessage { Role = "user", Content = "Extra turn 1" });
        session.Messages.Insert(2, new ChatMessage { Role = "assistant", Content = "Extra reply 1" });
        int countBeforeFallback = session.Messages.Count; // 9

        await engine.CompactSessionHistoryAsync(session, CancellationToken.None, _tempRoot, isAutoCompaction: false);

        Assert.Equal(7, session.Messages.Count); // 1 handoff + 6 tail
        Assert.Equal("assistant", session.Messages[0].Role);
        Assert.Contains("Deterministic Ground-Truth Snapshot", session.Messages[0].Content);
        Assert.Contains("LLM summarizer unavailable", session.Messages[0].Content);
        Assert.Contains("_compact_002.md", session.Messages[0].Content);
        Assert.True(countBeforeFallback > session.Messages.Count);
    }

    [Fact]
    public void PruneStaleToolPayloads_And_EstimatePruneSavings_ExemptSpecPromptsAndReadmeReads()
    {
        string specPayload = "SPEC_CONTENT_" + new string('S', 900);
        string lowerSpecPayload = "LOWER_SPEC_CONTENT_" + new string('L', 900);
        string promptsPayload = "PROMPTS_CONTENT_" + new string('P', 900);
        string readmePayload = "README_CONTENT_" + new string('R', 900);
        string codePayload = "CODE_CONTENT_" + new string('C', 900);

        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Follow SPEC.md" },
            new()
            {
                Role = "assistant",
                Content = "Reading docs and code",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "c_spec", ToolName = "read_file", ArgumentsJson = "{\"path\":\"docs/SPEC.md\"}" },
                    new AgentToolCallRecord { Id = "c_spec_lower", ToolName = "read_file", ArgumentsJson = "{\"path\":\"sub\\\\spec.md\"}" },
                    new AgentToolCallRecord { Id = "c_prompts", ToolName = "read_file", ArgumentsJson = "{\"path\":\"PROMPTS.md\"}" },
                    new AgentToolCallRecord { Id = "c_readme", ToolName = "read_file", ArgumentsJson = "{\"path\":\"README.md\"}" },
                    new AgentToolCallRecord { Id = "c_code", ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/Program.cs\"}" }
                ]
            },
            new() { Role = "tool", ToolCallId = "c_spec", ToolName = "read_file", Content = specPayload },
            // Verify ToolCallId fallback matching when ToolName on tool message is null
            new() { Role = "tool", ToolCallId = "c_spec_lower", ToolName = null, Content = lowerSpecPayload },
            new() { Role = "tool", ToolCallId = "c_prompts", ToolName = "read_file", Content = promptsPayload },
            new() { Role = "tool", ToolCallId = "c_readme", ToolName = "read_file", Content = readmePayload },
            new() { Role = "tool", ToolCallId = "c_code", ToolName = "read_file", Content = codePayload },
        };

        // Add 8 tail messages so all 5 tool outputs above are before tailStart
        for (int i = 0; i < 4; i++)
        {
            messages.Add(new ChatMessage { Role = "user", Content = $"Follow-up {i}" });
            messages.Add(new ChatMessage { Role = "assistant", Content = $"Ack {i}" });
        }

        var (pruneableCount, estimatedSaved) = StudioContextCompactor.EstimatePruneSavings(
            messages,
            keepTailMessages: 8,
            minPayloadChars: 600);

        Assert.Equal(1, pruneableCount);
        Assert.True(estimatedSaved > 700, $"Expected > 700 chars saved for src/Program.cs only, got {estimatedSaved}");
        Assert.True(StudioContextCompactor.HasPruneableToolPayloads(messages, keepTailMessages: 8, minPayloadChars: 600));

        int pruned = StudioContextCompactor.PruneStaleToolPayloads(
            messages,
            keepTailMessages: 8,
            minPayloadChars: 600,
            archiveRelPath: ".glacier/studio/archives/spec_exempt_001.md");

        Assert.Equal(1, pruned);
        Assert.Equal(specPayload, messages[2].Content);
        Assert.Equal(lowerSpecPayload, messages[3].Content);
        Assert.Equal(promptsPayload, messages[4].Content);
        Assert.Equal(readmePayload, messages[5].Content);
        Assert.StartsWith("[Pruned earlier read_file", messages[6].Content);

        var (afterCount, afterSaved) = StudioContextCompactor.EstimatePruneSavings(messages, keepTailMessages: 8, minPayloadChars: 600);
        Assert.Equal(0, afterCount);
        Assert.Equal(0, afterSaved);
        Assert.False(StudioContextCompactor.HasPruneableToolPayloads(messages, keepTailMessages: 8, minPayloadChars: 600));
    }

    [Fact]
    public void PruneStaleToolPayloads_OmitsArchivePathOnFileTools_IncludesArchivePathOnRunCommand()
    {
        const string archivePath = ".glacier/studio/archives/stub_test_001.md";
        string readOut = new string('A', 700);
        string writeOut = new string('B', 710);
        string editOut = new string('C', 720);
        string inspectOut = new string('D', 730);
        string cmdOut = "Exit Code: 1\nsrc/App.cs(10,5): error CS0103: Foo missing\n" + new string('E', 700);

        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Run edits and build" },
            new()
            {
                Role = "assistant",
                Content = "Executing tools",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "c_r", ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/App.cs\"}" },
                    new AgentToolCallRecord { Id = "c_w", ToolName = "write_file", ArgumentsJson = "{\"path\":\"src/New.cs\"}" },
                    new AgentToolCallRecord { Id = "c_e", ToolName = "edit_file", ArgumentsJson = "{\"path\":\"src/App.cs\"}" },
                    new AgentToolCallRecord { Id = "c_i", ToolName = "inspect_document", ArgumentsJson = "{\"path\":\"docs/Arch.md\"}" },
                    new AgentToolCallRecord { Id = "c_cmd", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet build\"}" }
                ]
            },
            new() { Role = "tool", ToolCallId = "c_r", ToolName = "read_file", Content = readOut },
            new() { Role = "tool", ToolCallId = "c_w", ToolName = "write_file", Content = writeOut },
            new() { Role = "tool", ToolCallId = "c_e", ToolName = "edit_file", Content = editOut },
            new() { Role = "tool", ToolCallId = "c_i", ToolName = "inspect_document", Content = inspectOut },
            new() { Role = "tool", ToolCallId = "c_cmd", ToolName = "run_command", IsError = true, Content = cmdOut },
        };

        for (int i = 0; i < 4; i++)
        {
            messages.Add(new ChatMessage { Role = "user", Content = $"Tail user {i}" });
            messages.Add(new ChatMessage { Role = "assistant", Content = $"Tail assistant {i}" });
        }

        int pruned = StudioContextCompactor.PruneStaleToolPayloads(
            messages,
            keepTailMessages: 8,
            minPayloadChars: 600,
            archiveRelPath: archivePath);

        Assert.Equal(5, pruned);

        Assert.Equal($"[Pruned earlier read_file ({readOut.Length} chars) — current file is on disk; use read_file(path, start_line, end_line) if needed]", messages[2].Content);
        Assert.Equal($"[Pruned earlier write_file ({writeOut.Length} chars) — current file is on disk; use read_file(path, start_line, end_line) if needed]", messages[3].Content);
        Assert.Equal($"[Pruned earlier edit_file ({editOut.Length} chars) — current file is on disk; use read_file(path, start_line, end_line) if needed]", messages[4].Content);
        Assert.Equal($"[Pruned earlier inspect_document ({inspectOut.Length} chars) — current file is on disk; use read_file(path, start_line, end_line) if needed]", messages[5].Content);

        Assert.DoesNotContain(".glacier/studio/archives/", messages[2].Content);
        Assert.DoesNotContain(".glacier/studio/archives/", messages[3].Content);
        Assert.DoesNotContain(".glacier/studio/archives/", messages[4].Content);
        Assert.DoesNotContain(".glacier/studio/archives/", messages[5].Content);

        Assert.StartsWith("[Pruned earlier tool payload] Tool: `run_command`", messages[6].Content);
        Assert.Contains("Failed", messages[6].Content);
        Assert.Contains("error CS0103", messages[6].Content);
        Assert.Contains(archivePath, messages[6].Content);
    }

    [Fact]
    public void TokenizeCodeAware_SplitsCamelPascalSnakeKebabAndPaths_PreservesErrorCodesAndFiltersStopwords()
    {
        var tokens = StudioContextCompactor.TokenizeCodeAware("CliRunner failed with CS0117 in Services/HttpExecutionService.cs using snake_case and kebab-case");

        Assert.Contains("cli", tokens);
        Assert.Contains("runner", tokens);
        Assert.Contains("cs0117", tokens);
        Assert.Contains("services", tokens);
        Assert.Contains("http", tokens);
        Assert.Contains("execution", tokens);
        Assert.Contains("service", tokens);
        Assert.Contains("cs", tokens);
        Assert.Contains("snake", tokens);
        Assert.Contains("kebab", tokens);
        Assert.DoesNotContain("in", tokens);
        Assert.DoesNotContain("with", tokens);
        Assert.DoesNotContain("and", tokens);
        Assert.DoesNotContain("using", tokens);
    }

    [Fact]
    public void SelectHighInformationDigest_SelectsUniqueErrorAndSpecOverRepeatedBuildSpam_WithinBudgetAndFast()
    {
        var olderMessages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Implement TargetService according to SPEC.md and fix CS0117" },
            new()
            {
                Role = "assistant",
                Content = "Reading SPEC.md",
                ToolCalls = [new AgentToolCallRecord { Id = "c_spec", ToolName = "read_file", ArgumentsJson = "{\"path\":\"SPEC.md\"}" }]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "c_spec",
                ToolName = "read_file",
                Content = "SPEC_INVARIANT: TargetService.ExecuteBatch must return BatchResult<T> with zero heap allocations."
            },
            new()
            {
                Role = "assistant",
                Content = "Checking TargetService build error",
                ToolCalls = [new AgentToolCallRecord { Id = "c_unique_err", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet build\"}" }]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "c_unique_err",
                ToolName = "run_command",
                IsError = true,
                Content = "Exit Code: 1\nsrc/TargetService.cs(42,13): error CS0117: 'BatchResult' does not contain a definition for 'CompletedCount'"
            }
        };

        // Add 10x repeated build spam messages
        for (int i = 0; i < 10; i++)
        {
            string id = $"c_spam_{i}";
            olderMessages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Running build",
                ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet build\"}" }]
            });
            olderMessages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = id,
                ToolName = "run_command",
                IsError = true,
                Content = "Exit Code: 1\nsrc/SpamWidget.cs(10,5): error CS0246: The type or namespace name 'MissingSpamType' could not be found\n" + new string('W', 300)
            });
        }

        const int maxDigestChars = 2200;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        string digest = StudioContextCompactor.SelectHighInformationDigest(
            olderMessages,
            "Fix TargetService CS0117 BatchResult error per SPEC.md",
            maxDigestChars: maxDigestChars);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 250, $"Expected < 250ms, took {sw.ElapsedMilliseconds}ms");
        Assert.True(digest.Length <= maxDigestChars, $"Digest exceeded budget: {digest.Length} > {maxDigestChars}");
        Assert.Contains("SPEC_INVARIANT", digest);
        Assert.Contains("CS0117", digest);
        Assert.Contains("TargetService", digest);

        // Repeated spam should appear at most once (filtered by Cosine MMR >= 0.95 & penalty)
        int spamOccurrences = digest.Split("MissingSpamType", StringSplitOptions.None).Length - 1;
        Assert.True(spamOccurrences <= 1, $"Expected repeated build spam filtered to <= 1 occurrence, found {spamOccurrences}");
    }

    [Fact]
    public async Task WriteTranscriptArchive_EmitsExactOneBasedLineIndexedToc_ReadableDirectlyViaReadFile()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Line 1 of user prompt\nLine 2 of user prompt" },
            new()
            {
                Role = "assistant",
                Content = "Inspecting App.cs now.",
                ToolCalls = [new AgentToolCallRecord { Id = "c1", ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/App.cs\"}" }]
            },
            new()
            {
                Role = "tool",
                ToolCallId = "c1",
                ToolName = "read_file",
                Content = "public class App\n{\n    public int Id => 7;\n}"
            }
        };

        string relPath = StudioContextCompactor.WriteTranscriptArchive(_tempRoot, "indexed_sess", messages);
        string absPath = Path.Combine(_tempRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
        string[] diskLines = File.ReadAllText(absPath).Replace("\r\n", "\n").Split('\n');

        Assert.Contains("## Archive Index", diskLines);

        var tocMatches = System.Text.RegularExpressions.Regex.Matches(
            File.ReadAllText(absPath),
            @"^- \[(\d+)\] L(\d+)-L(\d+) \|",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.Equal(3, tocMatches.Count);

        var state = new GlacierStudioState(_tempRoot) { RequireDestructiveApproval = false };
        using var console = new GlacierConsoleService(_tempRoot);
        using var graph = new GlacierWorkspaceGraphService(_tempRoot);
        var executor = new StudioFileToolExecutor(state, console, new GlacierDocTreePreviewService(_tempRoot), graph);

        foreach (System.Text.RegularExpressions.Match m in tocMatches)
        {
            int msgNum = int.Parse(m.Groups[1].Value);
            int startLine = int.Parse(m.Groups[2].Value);
            int endLine = int.Parse(m.Groups[3].Value);

            var (ok, readOut) = await executor.ExecuteAsync(
                state.ActiveSession,
                _tempRoot,
                "read_file",
                JsonSerializer.Serialize(new { path = relPath, start_line = startLine, end_line = endLine }),
                CancellationToken.None);

            Assert.True(ok, readOut);
            Assert.Contains($"Lines {startLine}-{endLine} of", readOut);
            Assert.Contains($"{startLine}: ## [{msgNum}] ", readOut);
            Assert.StartsWith($"## [{msgNum}] ", diskLines[startLine - 1]);
            Assert.True(endLine <= diskLines.Length);
        }
    }

    [Fact]
    public void BuildDeterministicGroundTruthSnapshot_IncludesGraphSummary_SpecExcerpts_AndDeduplicatedFailedAttempts()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        File.WriteAllText(Path.Combine(_tempRoot, "src", "Core.cs"), "public class Core {}");

        var session = new StudioSession { Id = "snap1" };
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Fix Core.cs" },
            new()
            {
                Role = "assistant",
                Content = "Read spec",
                ToolCalls = [new AgentToolCallRecord { Id = "c_spec", ToolName = "read_file", ArgumentsJson = "{\"path\":\"SPEC.md\"}" }]
            },
            new() { Role = "tool", ToolCallId = "c_spec", ToolName = "read_file", Content = "SPEC_RULE_42: Keep zero allocations." },
            new()
            {
                Role = "assistant",
                Content = "Edit and build twice with same failure",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "e1", ToolName = "edit_file", ArgumentsJson = "{\"path\":\"src/Core.cs\"}" },
                    new AgentToolCallRecord { Id = "b1", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet build\"}" }
                ]
            },
            new() { Role = "tool", ToolCallId = "e1", ToolName = "edit_file", Content = "ok" },
            new() { Role = "tool", ToolCallId = "b1", ToolName = "run_command", IsError = true, Content = "Exit Code: 1\nsrc/Core.cs(5,2): error CS0103: MissingX" },
            new()
            {
                Role = "assistant",
                Content = "Retry same failed build",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "e2", ToolName = "edit_file", ArgumentsJson = "{\"path\":\"src/Core.cs\"}" },
                    new AgentToolCallRecord { Id = "b2", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet build\"}" }
                ]
            },
            new() { Role = "tool", ToolCallId = "e2", ToolName = "edit_file", Content = "ok" },
            new() { Role = "tool", ToolCallId = "b2", ToolName = "run_command", IsError = true, Content = "Exit Code: 1\nsrc/Core.cs(5,2): error CS0103: MissingX" }
        };

        string snapshot = StudioContextCompactor.BuildDeterministicGroundTruthSnapshot(
            _tempRoot,
            session,
            messages,
            ".glacier/studio/archives/snap1_compact_001.md",
            graphSummary: "Core -> DEPENDS_ON -> IStorageEngine");

        Assert.Contains("Workspace Knowledge Graph", snapshot);
        Assert.Contains("Core -> DEPENDS_ON -> IStorageEngine", snapshot);
        Assert.Contains("SPEC_RULE_42", snapshot);
        Assert.Contains("Deduplicated Failed-Attempts Ledger", snapshot);
        Assert.Contains("src/Core.cs", snapshot);
        int cs0103LedgerCount = snapshot.Split("MissingX", StringSplitOptions.None).Length - 1;
        // Appears once in Most Recent Build/Test and once in Deduplicated Failed-Attempts Ledger (not twice in ledger)
        Assert.Equal(2, cs0103LedgerCount);
    }

    [Fact]
    public void BuildDeterministicGroundTruthSnapshot_ExcludesVendorStaticLibs_AndPreservesFullActivePromptUpTo4000Chars()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "CurlTools.Core"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "CurlTools.Web", "wwwroot", "lib", "bootstrap", "dist", "css"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "dist"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "packages"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "TestResults"));
        Directory.CreateDirectory(Path.Combine(_tempRoot, "coverage"));

        File.WriteAllText(Path.Combine(_tempRoot, "CurlTools.slnx"), "<Solution />");
        File.WriteAllText(Path.Combine(_tempRoot, "CurlTools.Core", "CurlTools.Core.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_tempRoot, "CurlTools.Core", "HttpRunner.cs"), "public class HttpRunner {}");
        File.WriteAllText(Path.Combine(_tempRoot, "CurlTools.Web", "wwwroot", "lib", "bootstrap", "dist", "css", "bootstrap.min.css"), "/* vendor */");
        File.WriteAllText(Path.Combine(_tempRoot, "dist", "bundle.js"), "console.log(1);");
        File.WriteAllText(Path.Combine(_tempRoot, "packages", "pkg.nupkg"), "nupkg");
        File.WriteAllText(Path.Combine(_tempRoot, "TestResults", "trx.xml"), "<TestRun />");
        File.WriteAllText(Path.Combine(_tempRoot, "coverage", "cov.xml"), "<Coverage />");

        string longUserPrompt =
            "Stage 1 Implementation Goal: Build CurlTools.Core and CurlTools.Cli cleanly.\n" +
            new string('A', 900) + "\n" +
            "MANDATORY_STOPPING_RULE: Do NOT stop until `dotnet test CurlTools.slnx -c Release` passes 100% with 0 warnings and 0 errors!";

        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Earlier architecture goal" },
            new() { Role = "assistant", Content = "Architecture done." },
            new() { Role = "user", Content = longUserPrompt }
        };

        string snapshot = StudioContextCompactor.BuildDeterministicGroundTruthSnapshot(
            _tempRoot,
            new StudioSession { Id = "vendor_filter" },
            messages,
            ".glacier/studio/archives/vendor_filter_001.md");

        Assert.Contains("CurlTools.slnx", snapshot);
        Assert.Contains("CurlTools.Core/CurlTools.Core.csproj", snapshot);
        Assert.Contains("CurlTools.Core/HttpRunner.cs", snapshot);
        Assert.DoesNotContain("bootstrap.min.css", snapshot);
        Assert.DoesNotContain("bundle.js", snapshot);
        Assert.DoesNotContain("pkg.nupkg", snapshot);
        Assert.DoesNotContain("trx.xml", snapshot);
        Assert.DoesNotContain("cov.xml", snapshot);
        Assert.Contains("Skipped vendor/artifact folders:", snapshot);
        Assert.Contains("CurlTools.Web/wwwroot/lib", snapshot);

        // Full active user prompt (> 600 chars) is preserved verbatim up to 4,000 chars
        Assert.Contains("Earlier architecture goal", snapshot);
        Assert.Contains(longUserPrompt, snapshot);
        Assert.Contains("dotnet test CurlTools.slnx -c Release", snapshot);

        // BuildFastDeterministicHandoff stays crisp <= 12K chars even with large history and spec
        var largeMessages = new List<ChatMessage>(messages);
        for (int i = 0; i < 12; i++)
        {
            string id = $"m_{i}";
            largeMessages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"Step {i}",
                ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"CurlTools.Core/HttpRunner.cs\"}" }]
            });
            largeMessages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = id,
                ToolName = "read_file",
                Content = $"CONTENT_{i}_" + new string('Z', 2_000)
            });
        }

        string handoff = StudioContextCompactor.BuildFastDeterministicHandoff(
            _tempRoot,
            new StudioSession { Id = "vendor_filter" },
            largeMessages,
            tailStart: largeMessages.Count - 4,
            activeQueryText: "HttpRunner dotnet test CurlTools.slnx",
            archiveRelPath: ".glacier/studio/archives/vendor_filter_001.md");

        Assert.True(handoff.Length <= 12_000, $"Expected fast deterministic handoff <= 12,000 chars, got {handoff.Length}");
        Assert.Contains(longUserPrompt, handoff);
    }

    [Fact]
    public async Task AutoCompaction_WithoutPeerOffload_SkipsLlmInUnder100ms_AndEmitsUserRoleWithFullPromptWhenTailStartsWithAssistant()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        File.WriteAllText(Path.Combine(_tempRoot, "src", "Program.cs"), "Console.WriteLine();");

        var mockHandler = new CompactorMockHttpHandler();
        mockHandler.EnqueueStatus(HttpStatusCode.InternalServerError, "Should never be called!");

        using var console = new GlacierConsoleService(_tempRoot);
        using var graph = new GlacierWorkspaceGraphService(_tempRoot, new WorkspaceRagOptions { EnableNpuEmbeddings = false });
        var state = new GlacierStudioState(_tempRoot)
        {
            EndpointUrl = "http://127.0.0.1:19502/v1",
            SelectedModel = "lead-model",
            StrixTeamEnabled = false,
            RequireDestructiveApproval = false,
            IsAgentMode = true
        };
        var executor = new StudioFileToolExecutor(state, console, new GlacierDocTreePreviewService(_tempRoot), graph);
        using var engine = new GlacierAgentEngine(
            new HttpClient(mockHandler),
            state,
            console,
            new GlacierDocTreePreviewService(_tempRoot),
            new GlacierMcpManager(_tempRoot),
            graph,
            fileToolExecutor: executor,
            enableRoutineRunner: false);

        string activePrompt =
            "Implement all features in CurlTools.Core and CurlTools.Tests.\n" +
            new string('P', 700) + "\n" +
            "RUN_AND_VERIFY: dotnet test CurlTools.slnx -c Release";

        var session = state.ActiveSession;
        session.Messages.Add(new ChatMessage { Role = "user", Content = activePrompt });
        for (int i = 0; i < 6; i++)
        {
            string id = $"call_{i}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"Inspecting step {i}",
                ToolCalls = [new AgentToolCallRecord { Id = id, ToolName = "read_file", ArgumentsJson = "{\"path\":\"src/Program.cs\"}" }]
            });
            session.Messages.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = id,
                ToolName = "read_file",
                Content = $"Output {i} " + new string('X', 400)
            });
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await engine.CompactSessionHistoryAsync(session, CancellationToken.None, _tempRoot, isAutoCompaction: true);
        sw.Stop();

        Assert.Empty(mockHandler.CapturedBodies);
        Assert.True(sw.ElapsedMilliseconds < 100, $"Expected < 100ms zero-LLM auto-compaction, took {sw.ElapsedMilliseconds}ms");

        Assert.Equal(7, session.Messages.Count);
        Assert.Equal("user", session.Messages[0].Role);
        Assert.Equal("assistant", session.Messages[1].Role);
        Assert.Contains(activePrompt, session.Messages[0].Content);
        Assert.Contains("Continue executing the active task immediately from the preserved tail below.", session.Messages[0].Content);
        Assert.Contains("Deterministic Ground-Truth Snapshot", session.Messages[0].Content);

        // Verify serialized ChatML payload starts [system, user, assistant, tool, ...] with zero consecutive assistant turns
        var payload = engine.BuildMessagesPayload(session, _tempRoot);
        Assert.Equal("system", payload[0]["role"]?.GetValue<string>());
        Assert.Equal("user", payload[1]["role"]?.GetValue<string>());
        Assert.Equal("assistant", payload[2]["role"]?.GetValue<string>());
        Assert.Equal("tool", payload[3]["role"]?.GetValue<string>());
    }

    [Fact]
    public void GroundTruthSnapshot_RetainsXUnitStackTraces_AndEmitsPinnedDebugStateLedgerOnFailure()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = "Fix CurlArgumentParser.Parse returning empty Options" },
            new()
            {
                Role = "assistant",
                ToolCalls =
                [
                    new AgentToolCallRecord { Id = "c_edit1", ToolName = "edit_file", ArgumentsJson = "{\"path\":\"CurlTools.Cli/Program.cs\"}" },
                    new AgentToolCallRecord { Id = "c_test1", ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet test CurlTools.slnx -c Release\"}" }
                ]
            },
            new() { Role = "tool", ToolCallId = "c_edit1", ToolName = "edit_file", Content = "Applied edit." },
            new()
            {
                Role = "tool",
                ToolCallId = "c_test1",
                ToolName = "run_command",
                IsError = true,
                Content = """
                    Failed CliArgumentParsingTests.ParsesMethodAndHeaders [12 ms]
                    Error Message:
                    Assert.Equal() Failure: Strings differ
                    Expected: POST
                    Actual:   GET
                    Stack Trace:
                       at CurlTools.Tests.CliArgumentParsingTests.ParsesMethodAndHeaders() in C:\repo\CurlTools.Tests\CliArgumentParsingTests.cs:line 48
                    Failed!  - Failed:     1, Passed:    33, Skipped:     0, Total:    34
                    Exit Code: 1
                    """
            }
        };

        Assert.True(StudioContextCompactor.HasUnresolvedBuildOrTestFailure(messages));

        string snapshot = StudioContextCompactor.BuildDeterministicGroundTruthSnapshot(
            _tempRoot,
            new StudioSession { Id = "dbg_ledger" },
            messages,
            archiveRelPath: ".glacier/studio/archives/dbg_001.md");

        Assert.Contains("Expected: POST", snapshot);
        Assert.Contains("Actual:   GET", snapshot);
        Assert.Contains(":line 48", snapshot);
        Assert.Contains("#### Pinned Debug State Ledger", snapshot);
        Assert.Contains("CurlTools.Cli/Program.cs", snapshot);
    }

    private sealed class CompactorMockHttpHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body, string MediaType)> _responses = new();
        public List<string> CapturedBodies { get; } = new();

        public void EnqueueSse(string text)
        {
            var chunk = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = text } } },
                usage = new { prompt_tokens = 100, completion_tokens = 25, total_tokens = 125 }
            });
            string sse = $"data: {chunk}\n\ndata: [DONE]\n\n";
            _responses.Enqueue((HttpStatusCode.OK, sse, "text/event-stream"));
        }

        public void EnqueueStatus(HttpStatusCode status, string body)
        {
            _responses.Enqueue((status, body, "text/plain"));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string reqBody = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : "";
            CapturedBodies.Add(reqBody);

            var (status, body, mediaType) = _responses.Count > 0
                ? _responses.Dequeue()
                : (HttpStatusCode.OK, "data: [DONE]\n\n", "text/event-stream");

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            };
        }
    }
}
