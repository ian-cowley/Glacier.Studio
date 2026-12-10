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
public sealed class StudioMemoryAndSkillsTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _workspaceDir;
    private readonly string _homeDir;

    public StudioMemoryAndSkillsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "glacier_memskill_tests_" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_tempRoot, "workspace");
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

    [Fact]
    public async Task MemEx_JsonlPersistence_RoundTrip_Forget_And_Clear_Work()
    {
        string storePath;
        string rememberId;

        using (var svc = new StudioMemoryService(_workspaceDir, _homeDir))
        {
            storePath = svc.MemExStorePath;

            var manual = await svc.RememberAsync(
                "Always build Glacier.Studio with TreatWarningsAsErrors enabled and verify StudioJsonContext.",
                entities: new[] { "Glacier.Studio", "StudioJsonContext", "TreatWarningsAsErrors" },
                breadcrumbs: new[] { "GlobalPreference", "Build" },
                importance: 4.5f);
            rememberId = manual.Id;

            var captured = await svc.CaptureTurnAsync(
                sessionId: "sess_alpha_01",
                userText: "Fix the race condition in ClavierSession when analyzing GlacierIntentRouter prompts",
                assistantText: "Updated GlacierIntentRouter lock scope around ClavierSession and verified tests pass.",
                toolNames: new[] { "read_file", "write_file" },
                recentToolSummary: "Edited GlacierIntentRouter.cs");

            Assert.NotNull(captured);
            Assert.True(File.Exists(storePath));
            Assert.Equal(2, svc.TraceCount);
        }

        // Reload from memex.jsonl into a fresh service instance
        using (var reloaded = new StudioMemoryService(_workspaceDir, _homeDir))
        {
            Assert.Equal(2, reloaded.TraceCount);
            var traces = reloaded.ListTraces("ClavierSession");
            Assert.Single(traces);

            var turn1 = await reloaded.BuildTurnOneMemoryContextAsync(
                "Please inspect GlacierIntentRouter and ClavierSession behavior",
                isLocalModel: false,
                sessionMessageCount: 1);

            Assert.NotEmpty(turn1.FormattedContext);
            Assert.NotEmpty(turn1.RecalledTraceIds);
            Assert.Contains("Glacier.MemEx", turn1.FormattedContext);

            Assert.True(reloaded.ForgetTrace(rememberId));
            Assert.Equal(1, reloaded.TraceCount);
        }

        using (var afterForget = new StudioMemoryService(_workspaceDir, _homeDir))
        {
            Assert.Equal(1, afterForget.TraceCount);
            int cleared = afterForget.ClearWorkspaceTraces();
            Assert.Equal(1, cleared);
            Assert.Equal(0, afterForget.TraceCount);
        }
    }

    [Fact]
    public async Task TurnOneMemoryContext_RespectsLocalBudget_SkipsTurn2_And_SkipsTrivialPings()
    {
        using var svc = new StudioMemoryService(_workspaceDir, _homeDir);

        string longUserPref = string.Join("\n", Enumerable.Range(1, 35).Select(i => $"- Global preference line {i}: always keep diffs minimal and deterministic."));
        string longWsMem = string.Join("\n", Enumerable.Range(1, 45).Select(i => $"- Architecture note {i}: GlacierIntentRouter uses StudioJsonContext for AOT safety."));

        Assert.True(svc.TryWriteUserMemory(longUserPref, out _, out string uErr), uErr);
        Assert.True(svc.TryWriteWorkspaceMemory(longWsMem, out _, out string wErr), wErr);

        await svc.RememberAsync(
            "GlacierWorkspaceGraphService indexes C# AST files with FastHashEmbeddingModel.",
            entities: new[] { "GlacierWorkspaceGraphService", "FastHashEmbeddingModel" },
            breadcrumbs: new[] { "GlobalPreference", "Graph" },
            importance: 4.5f);

        // Trivial pings and slash commands produce empty injection
        var pingRes = await svc.BuildTurnOneMemoryContextAsync("hi", isLocalModel: true, sessionMessageCount: 1);
        Assert.Equal(string.Empty, pingRes.FormattedContext);

        var slashRes = await svc.BuildTurnOneMemoryContextAsync("/status", isLocalModel: false, sessionMessageCount: 1);
        Assert.Equal(string.Empty, slashRes.FormattedContext);

        // Turn 2+ skips Turn-1 injection
        var turn2Res = await svc.BuildTurnOneMemoryContextAsync(
            "Check GlacierWorkspaceGraphService indexing",
            isLocalModel: false,
            sessionMessageCount: 3);
        Assert.Equal(string.Empty, turn2Res.FormattedContext);

        // Local Turn 1 stays tightly bounded
        var localTurn1 = await svc.BuildTurnOneMemoryContextAsync(
            "Inspect GlacierWorkspaceGraphService FastHashEmbeddingModel pipeline",
            isLocalModel: true,
            sessionMessageCount: 1);
        Assert.True(localTurn1.IncludedUserMemory);
        Assert.True(localTurn1.IncludedWorkspaceMemory);
        Assert.True(localTurn1.EstimatedTokens <= 650, $"Local Turn-1 injection too large: {localTurn1.EstimatedTokens} tokens");

        // Remote Turn 1 permits larger curated + MemEx budget than local
        var remoteTurn1 = await svc.BuildTurnOneMemoryContextAsync(
            "Inspect GlacierWorkspaceGraphService FastHashEmbeddingModel pipeline",
            isLocalModel: false,
            sessionMessageCount: 1);
        Assert.True(remoteTurn1.FormattedContext.Length > localTurn1.FormattedContext.Length);
    }

    [Fact]
    public async Task MemoryService_RedactsSecrets_And_EnforcesSymlinkContainment()
    {
        using var svc = new StudioMemoryService(_workspaceDir, _homeDir);

        string secretPayload = "Use OPENAI key sk-proj-ABCDEFGHIJKLMNOPQRSTUVWXYZ123456 and ghp_0123456789abcdefghij123456 and Bearer supersecrettokenvalue123456";
        Assert.True(svc.TryWriteUserMemory(secretPayload, out bool uRedacted, out string uErr), uErr);
        Assert.True(uRedacted);
        Assert.True(svc.TryReadUserMemory(out string userRead, out _));
        Assert.DoesNotContain("sk-proj-", userRead);
        Assert.DoesNotContain("ghp_", userRead);
        Assert.DoesNotContain("supersecrettokenvalue123456", userRead);
        Assert.Contains("[REDACTED_", userRead);

        Assert.True(svc.TryWriteWorkspaceMemory("api_key=my_very_secret_value_123456", out bool wRedacted, out string wErr), wErr);
        Assert.True(wRedacted);
        Assert.True(svc.TryReadWorkspaceMemory(out string wsRead, out _));
        Assert.DoesNotContain("my_very_secret_value_123456", wsRead);

        var rec = await svc.CaptureTurnAsync(
            "sess_secret",
            "Configure AIzaSyDummySecretKey12345678901234567890 in environment",
            "Saved configuration template without embedding the key.",
            toolNames: new[] { "write_file" });
        Assert.NotNull(rec);
        Assert.DoesNotContain("AIzaSyDummySecretKey", rec!.Content);

        // Optional symlink escape check when OS permits symlink creation
        string outsideFile = Path.Combine(_tempRoot, "outside_secret.md");
        File.WriteAllText(outsideFile, "outside");
        string studioDir = Path.Combine(_workspaceDir, ".glacier", "studio");
        Directory.CreateDirectory(studioDir);
        string memoryPath = Path.Combine(studioDir, "MEMORY.md");
        if (File.Exists(memoryPath)) File.Delete(memoryPath);

        bool symlinkCreated = false;
        try
        {
            File.CreateSymbolicLink(memoryPath, outsideFile);
            symlinkCreated = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        if (symlinkCreated)
        {
            Assert.False(svc.TryReadWorkspaceMemory(out _, out string escapeErr));
            Assert.Contains("outside", escapeErr, StringComparison.OrdinalIgnoreCase);

            // Also verify memex.jsonl symlink escape is rejected for both load and write
            string outsideMemex = Path.Combine(_tempRoot, "outside_memex.jsonl");
            File.WriteAllText(outsideMemex, """{"id":"escaped1","kind":"raw","content":"escaped trace","timestamp_us":1,"entities":[],"breadcrumbs":[],"base_importance":1.0,"metadata":{}}""" + "\n");
            string memexLink = Path.Combine(studioDir, "memex.jsonl");
            if (File.Exists(memexLink)) File.Delete(memexLink);

            bool memexLinked = false;
            try
            {
                File.CreateSymbolicLink(memexLink, outsideMemex);
                memexLinked = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            if (memexLinked)
            {
                using var escapedSvc = new StudioMemoryService(_workspaceDir, _homeDir);
                Assert.Equal(0, escapedSvc.TraceCount);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    escapedSvc.RememberAsync("Should not write outside workspace"));
            }
        }
    }

    [Fact]
    public void SearchPastSessions_RanksRelevantTitleFactsAndTools_AndCapsOutput()
    {
        using var svc = new StudioMemoryService(_workspaceDir, _homeDir);
        DateTime now = DateTime.Now;

        var s1 = new StudioSession
        {
            Id = "sess0001",
            Title = "Fix Blazor Zoom CSS",
            UpdatedAt = now.AddHours(-2),
            Messages = new List<ChatMessage>
            {
                new() { Role = "user", Content = "Adjust --gs-zoom CSS scale in app.css" },
                new() { Role = "assistant", Content = "Updated viewport math in app.css." }
            }
        };

        var s2 = new StudioSession
        {
            Id = "sess0002",
            Title = "Diagnose Vulkan Kernel Timeout",
            UpdatedAt = now.AddHours(-5),
            Messages = new List<ChatMessage>
            {
                new()
                {
                    Role = "user",
                    Content = "Investigate GPU shader dispatch timeout in Glacier.Gpu",
                    ToolCalls = new List<AgentToolCallRecord>
                    {
                        new() { ToolName = "run_command", ArgumentsJson = "{\"command\":\"dotnet test\"}", ResultOutput = "Vulkan queue wait timeout resolved by fence reset." }
                    }
                }
            }
        };
        s2.WorkingMemory.RecordFact("Root cause: missing VkFence reset before dispatch");

        var s3 = new StudioSession
        {
            Id = "sess0003",
            Title = "Current Active Session",
            UpdatedAt = now,
            Messages = new List<ChatMessage>
            {
                new() { Role = "user", Content = "Vulkan shader dispatch check" }
            }
        };

        var res = svc.SearchPastSessions(
            new[] { s1, s2, s3 },
            "Vulkan VkFence timeout",
            excludeSessionId: "sess0003",
            maxResults: 5,
            maxOutputChars: 600);

        Assert.Single(res.Hits);
        Assert.Equal("sess0002", res.Hits[0].SessionId);
        Assert.True(res.FormattedReport.Length <= 600);
        Assert.Contains("sess0002", res.FormattedReport);
    }

    [Fact]
    public void SkillsService_Discovers_AppliesWorkspacePrecedence_And_EnforcesProgressiveDisclosure()
    {
        // Global skill
        WriteSkill(
            Path.Combine(_homeDir, ".glacier", "skills", "deploy-check"),
            """
            ---
            name: deploy-check
            description: "Global pre-deploy checklist"
            triggers: [deploy, release]
            allowed-tools: [read_file, search_workspace]
            user-invocable: true
            read-only: true
            ---
            # Global Deploy Check
            Step 1 global.
            """);

        // Workspace override with same name + extra global skill
        WriteSkill(
            Path.Combine(_workspaceDir, ".glacier", "skills", "deploy-check"),
            """
            ---
            name: deploy-check
            description: "Workspace strict pre-deploy gate"
            triggers:
              - pre-deploy
              - release gate
            allowed-tools: [read_file, run_command]
            read-only: true
            ---
            # Workspace Deploy Check
            Run pre_deploy_gate.py before swapping binaries.
            """);

        WriteSkill(
            Path.Combine(_workspaceDir, ".glacier", "skills", "Bad Name!"),
            """
            ---
            name: Bad Name!
            description: Invalid skill name should be skipped
            ---
            Invalid.
            """);

        var svc = new StudioSkillsService(_workspaceDir, _homeDir);
        Assert.Single(svc.Skills);

        var skill = svc.FindSkill("deploy-check");
        Assert.NotNull(skill);
        Assert.Equal(SkillScope.Workspace, skill!.Scope);
        Assert.Equal("Workspace strict pre-deploy gate", skill.Description);
        Assert.Contains("release gate", skill.Triggers);
        Assert.True(skill.ReadOnly);

        // Tier-1 catalog
        string tier1Local = svc.BuildTier1CatalogPrompt(isLocalModel: true);
        Assert.Contains("/skill:deploy-check", tier1Local);

        // Tier-2 body loading
        Assert.True(svc.TryLoadTier2Body("deploy-check", isLocalModel: true, out string tier2, out string err), err);
        Assert.Contains("pre_deploy_gate.py", tier2);

        // Tool narrowing: read-only skill cannot keep run_command when prompt doesn't request mutation
        var narrowed = StudioSkillsService.NarrowAllowedTools(
            new[] { "read_file", "write_file", "run_command", "search_workspace" },
            skill,
            promptExplicitlyRequestsMutation: false);
        Assert.Equal(new[] { "read_file" }, narrowed);

        // Even with mutation requested, skill cannot widen beyond routerAllowedTools
        var cannotWiden = StudioSkillsService.NarrowAllowedTools(
            new[] { "read_file", "search_workspace" },
            skill,
            promptExplicitlyRequestsMutation: true);
        Assert.DoesNotContain("run_command", cannotWiden);
    }

    [Fact]
    public void SkillsService_Tier3Resource_RejectsTraversal_And_LearnDraftSanitizesSecrets()
    {
        string skillDir = Path.Combine(_workspaceDir, ".glacier", "skills", "audit-helper");
        WriteSkill(
            skillDir,
            """
            ---
            name: audit-helper
            description: Audit workspace files
            ---
            Use references/checklist.md.
            """);
        string refDir = Path.Combine(skillDir, "references");
        Directory.CreateDirectory(refDir);
        File.WriteAllText(Path.Combine(refDir, "checklist.md"), "Verify StudioJsonContext.");
        File.WriteAllText(Path.Combine(_tempRoot, "secret.txt"), "top-secret");

        var svc = new StudioSkillsService(_workspaceDir, _homeDir);
        Assert.True(svc.TryReadSkillResource("audit-helper", "references/checklist.md", out string okRes, out string okErr), okErr);
        Assert.Contains("StudioJsonContext", okRes);

        Assert.False(svc.TryReadSkillResource("audit-helper", "../../../../secret.txt", out _, out string travErr));
        Assert.Contains("outside", travErr, StringComparison.OrdinalIgnoreCase);

        // /learn draft & save validation
        var session = new StudioSession
        {
            Id = "learn01",
            Title = "Build AOT Verification",
            Messages = new List<ChatMessage>
            {
                new()
                {
                    Role = "user",
                    Content = "Verify NativeAOT build with token sk-proj-1234567890123456789012345",
                    ToolCalls = new List<AgentToolCallRecord> { new() { ToolName = "read_file" }, new() { ToolName = "run_command" } }
                }
            }
        };
        session.WorkingMemory.RecordFact("Use StudioJsonContext for all DTOs");

        var draft = StudioSkillsService.BuildLearnSkillDraft(session, "aot-verify");
        Assert.Equal("aot-verify", draft.SuggestedName);
        Assert.True(draft.HadRedactedSecrets);
        Assert.DoesNotContain("sk-proj-", draft.MarkdownContent);
        Assert.True(StudioSkillsService.ValidateSkillDraft(draft.MarkdownContent, out string? parsedName, out string valErr), valErr);
        Assert.Equal("aot-verify", parsedName);

        Assert.True(svc.TrySaveSkillDraft("aot-verify", draft.MarkdownContent, SkillScope.Workspace, out string savedPath, out _, out string saveErr), saveErr);
        Assert.True(File.Exists(savedPath));
        Assert.NotNull(svc.FindSkill("aot-verify"));
        Assert.False(svc.TrySaveSkillDraft("../bad-name", draft.MarkdownContent, SkillScope.Workspace, out _, out _, out _));
    }

    [Fact]
    public void MemoryService_RedactsPrefixedEnvSecretVars_And_ConsolidatesTraces()
    {
        string input = "GEMINI_API_KEY=custom_gemini_value_123456\nOPENAI_API_KEY=\"custom_openai_value_abcdef\"\nGLACIER_VAULT_PASSPHRASE=my_long_vault_passphrase_99";
        string redacted = StudioMemoryService.RedactSecrets(input, out bool any);
        Assert.True(any);
        Assert.DoesNotContain("custom_gemini_value_123456", redacted);
        Assert.DoesNotContain("custom_openai_value_abcdef", redacted);
        Assert.DoesNotContain("my_long_vault_passphrase_99", redacted);
        Assert.Contains("GEMINI_API_KEY=[REDACTED_SECRET]", redacted);
        Assert.Contains("OPENAI_API_KEY=[REDACTED_SECRET]", redacted);
        Assert.Contains("GLACIER_VAULT_PASSPHRASE=[REDACTED_SECRET]", redacted);
    }

    [Fact]
    public async Task MemoryService_ConsolidationSuggestion_And_OptInNpuFallback_Work()
    {
        using var svc = new StudioMemoryService(_workspaceDir, _homeDir);
        Assert.True(svc.TryWriteWorkspaceMemory("- Existing note: Keep TreatWarningsAsErrors enabled.", out _, out _));

        await svc.RememberAsync(
            "Existing note: Keep TreatWarningsAsErrors enabled.",
            entities: new[] { "TreatWarningsAsErrors" },
            breadcrumbs: new[] { "Build" });

        await svc.RememberAsync(
            "StudioDiffService runs bounded git diff HEAD fallbacks via ArgumentList with a 2s timeout.",
            entities: new[] { "StudioDiffService" },
            breadcrumbs: new[] { "Architecture", "Diff" },
            importance: 4.2f);

        var suggestion = svc.BuildConsolidationSuggestion(maxCandidates: 8);
        Assert.Equal(1, suggestion.CandidateCount);
        Assert.Contains("## Consolidated Insights", suggestion.MarkdownSnippet);
        Assert.Contains("StudioDiffService", suggestion.MarkdownSnippet);
        Assert.DoesNotContain("Existing note: Keep TreatWarningsAsErrors enabled.", suggestion.MarkdownSnippet);

        // Chat-only NPU server failing /v1/embeddings falls back cleanly to FastHash
        using var chatOnlyHttp = new HttpClient(new StubNpuEmbeddingHandler(supportsEmbeddings: false));
        bool chatOnlyOk = await svc.TryConfigureNpuEmbeddingsAsync("http://127.0.0.1:52625/v1", "qwen3.5-9b", chatOnlyHttp, CancellationToken.None);
        Assert.False(chatOnlyOk);
        Assert.False(svc.IsUsingNpuEmbeddings);
        Assert.Equal("fast-hash", svc.ActiveEmbeddingModelId);

        // NPU server serving an embedding model upgrades cleanly and preserves trace recall
        using var embedHttp = new HttpClient(new StubNpuEmbeddingHandler(supportsEmbeddings: true));
        bool npuOk = await svc.TryConfigureNpuEmbeddingsAsync("http://127.0.0.1:52625/v1", "qwen3.5-9b", embedHttp, CancellationToken.None);
        Assert.True(npuOk);
        Assert.True(svc.IsUsingNpuEmbeddings);
        Assert.Equal("nomic-embed-text", svc.ActiveEmbeddingModelId);

        var recalled = await svc.BuildTurnOneMemoryContextAsync(
            "How does StudioDiffService compute git diff?",
            isLocalModel: false,
            sessionMessageCount: 1);
        Assert.Contains("StudioDiffService", recalled.FormattedContext);

        // Passing null/empty endpoint reverts cleanly to FastHash
        bool disabled = await svc.TryConfigureNpuEmbeddingsAsync(null, null, null, CancellationToken.None);
        Assert.False(disabled);
        Assert.False(svc.IsUsingNpuEmbeddings);
        Assert.Equal("fast-hash", svc.ActiveEmbeddingModelId);
    }

    [Fact]
    public void SkillsService_EnforcesEditFileReadOnly_SecretResources_TogglePersistence_Import_And_Delete()
    {
        string globalSkillDir = Path.Combine(_homeDir, ".glacier", "skills", "global-ro");
        WriteSkill(
            globalSkillDir,
            """
            ---
            name: global-ro
            description: "Read-only global audit"
            allowed-tools: [read_file, edit_file, write_file, delete_file, run_command]
            read-only: true
            ---
            Audit only.
            """);

        string wsSkillDir = Path.Combine(_workspaceDir, ".glacier", "skills", "ws-helper");
        WriteSkill(
            wsSkillDir,
            """
            ---
            name: ws-helper
            description: "Workspace helper"
            triggers: [helper]
            ---
            Run helper checks.
            """);
        File.WriteAllText(Path.Combine(wsSkillDir, ".env.local"), "SECRET=1234567890123456");
        File.WriteAllText(Path.Combine(wsSkillDir, "notes.md"), "Use GEMINI_API_KEY=super_secret_key_value_999");

        var svc = new StudioSkillsService(_workspaceDir, _homeDir);
        var globalRo = svc.FindSkill("global-ro");
        Assert.NotNull(globalRo);

        // P1: read-only skill must strip edit_file in addition to write_file/delete_file/run_command
        var narrowed = StudioSkillsService.NarrowAllowedTools(
            new[] { "read_file", "edit_file", "write_file", "delete_file", "run_command" },
            globalRo,
            promptExplicitlyRequestsMutation: false);
        Assert.Equal(new[] { "read_file" }, narrowed);

        // P1: secret resource target blocked & resource content redacted
        Assert.False(svc.TryReadSkillResource("ws-helper", ".env.local", out _, out string secErr));
        Assert.Contains("Zero Secrets", secErr);
        Assert.True(svc.TryReadSkillResource("ws-helper", "notes.md", out string notesOut, out string notesErr), notesErr);
        Assert.DoesNotContain("super_secret_key_value_999", notesOut);
        Assert.Contains("GEMINI_API_KEY=[REDACTED_SECRET]", notesOut);

        // Per-workspace disable/enable persists across Reload
        Assert.True(svc.IsSkillEnabled("ws-helper"));
        Assert.True(svc.SetSkillEnabled("ws-helper", enabled: false));
        Assert.False(svc.IsSkillEnabled("ws-helper"));
        Assert.Null(svc.FindSkill("ws-helper"));
        Assert.NotNull(svc.FindSkill("ws-helper", includeDisabled: true));
        Assert.DoesNotContain("/skill:ws-helper", svc.BuildTier1CatalogPrompt(isLocalModel: false));

        var reloaded = new StudioSkillsService(_workspaceDir, _homeDir);
        Assert.False(reloaded.IsSkillEnabled("ws-helper"));
        Assert.Equal(2, reloaded.AllSkills.Count);
        Assert.Single(reloaded.Skills);

        // TryReadRawSkillFile works even while disabled
        Assert.True(reloaded.TryReadRawSkillFile("ws-helper", out string rawSkill, out string rawErr), rawErr);
        Assert.Contains("name: ws-helper", rawSkill);

        // Import new skill with secret redaction
        string importedMd = """
            ---
            name: imported-skill
            description: "Imported check"
            ---
            # Imported
            Do not leak OPENAI_API_KEY=very_secret_openai_token_12345.
            """;
        Assert.True(reloaded.TryImportSkillContent(importedMd, SkillScope.Workspace, out string importedPath, out bool redacted, out string impErr), impErr);
        Assert.True(redacted);
        Assert.True(File.Exists(importedPath));
        Assert.NotNull(reloaded.FindSkill("imported-skill"));

        // Delete workspace skill succeeds, global skill refused
        Assert.False(reloaded.TryDeleteWorkspaceSkill("global-ro", out string delGlobalErr));
        Assert.Contains("global", delGlobalErr, StringComparison.OrdinalIgnoreCase);
        Assert.True(reloaded.TryDeleteWorkspaceSkill("imported-skill", out string delOkErr), delOkErr);
        Assert.Null(reloaded.FindSkill("imported-skill", includeDisabled: true));
    }

    private sealed class StubNpuEmbeddingHandler(bool supportsEmbeddings) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                string modelsJson = supportsEmbeddings
                    ? """{"data":[{"id":"qwen3.5-9b"},{"id":"nomic-embed-text"}]}"""
                    : """{"data":[{"id":"qwen3.5-9b"}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(modelsJson, Encoding.UTF8, "application/json")
                });
            }

            if (path.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
            {
                if (!supportsEmbeddings)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("{\"error\":\"embeddings not supported\"}", Encoding.UTF8, "application/json")
                    });
                }

                float[] vec = Enumerable.Range(0, 64).Select(i => (i + 1) / 64.0f).ToArray();
                string payload = JsonSerializer.Serialize(new
                {
                    data = new[] { new { index = 0, embedding = vec } }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static void WriteSkill(string dir, string content)
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), content, new UTF8Encoding(false));
    }
}
