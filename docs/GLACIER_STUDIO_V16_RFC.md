# RFC: `Glacier.Studio v1.6` AI Coding Harness Upgrade Architecture

- **Status:** Proposed (Grounded Read-Only Code Audit of `Glacier.Studio v1.5.0`)
- **Target Runtime:** `.NET 10` (`net10.0`, Photino.Blazor, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, NativeAOT-compatible source-generated `System.Text.Json`)
- **Primary Audited Modules:** `GlacierAgentEngine.cs`, `StudioDiffService.cs`, `StudioMemoryService.cs`, `StudioSkillsService.cs`, `GlacierWorkspaceGraphService.cs`, `GlacierIntentRouter.cs`, `GlacierConsoleService.cs`, `GlacierStudioState.cs`, `ChatPanel.razor`, `MessageTurnCard.razor`, `ToolApprovalBanner.razor`, `ChatComposer.razor`, `AgentsTeamTab.razor`
- **Goal:** Close the five highest-leverage reliability, context-retention, verification, delegation, and operator-ergonomics gaps between `v1.5.0` and a frontier-grade local/hybrid coding harness.

---

## 1. Current Harness Baseline Audit (`v1.5.0`)

`Glacier.Studio v1.5.0` already ships a strong pure-C# engineering foundation: canonical symlink-safe workspace confinement, a Zero Secrets boundary, prefix-cache-aware prompt ordering, dual-tier local/remote/NPU routing, in-process `Glacier.Graph` + `Glacier.MemEx` indexing, progressive-disclosure `SKILL.md` loading, and live SSE streaming for Strix Team fan-out. However, inspecting the live code reveals structural bottlenecks that directly limit multi-file coding accuracy, long-session stability, and operator trust.

| Harness Dimension | Observed Strengths (`v1.5.0`) | Observed Bottlenecks & Bugs (`v1.5.0`) | Exact Code Anchors |
| :--- | :--- | :--- | :--- |
| **File Reading & Surgical Edits** | `edit_file` supports surgical replacement, CRLF preservation, 2 MB / binary guards, and pre-approval unified diff previews via `StudioDiffService.BuildUnifiedDiff`. `read_file` deduplicates unchanged reads per session and guards against binaries/PDFs. | `read_file` returns **unnumbered** raw text hard-truncated at `8,000` chars with **no `offset`/`limit` parameters**—models cannot read past line ~200 of large files (e.g., `GlacierAgentEngine.cs` itself). `ApplySurgicalTextEdit` requires **exact `StringComparison.Ordinal` matches** (whitespace/indentation/line-wrap drift fails outright), supports only one hunk per call, and on mismatch only scores line-1 tokens rather than returning an anchorable context window. | `GlacierAgentEngine.cs:3095-3192` (`read_file`), `3193-3275` (`edit_file`), `5650-5729` (`ApplySurgicalTextEdit`), `5902-5948` (`GetToolsSchema`); `StudioDiffService.cs:120-286` |
| **Long-Context & Compaction Discipline** | Static-first system prompt keeps KV prefixes cache-hot across active tool turns (`BuildMessagesPayload_PreservesByteIdenticalPrefixAcrossToolTurns`). Active user prompt is pinned even past history eviction, and orphaned `tool` messages are stripped. | **Spec-vs-code drift:** `Glacier.Studio.csproj:11` claims `32K/24-msg local history compaction`, but `BuildMessagesPayload` hardcodes `maxTotalChars = 240000` (~60K tokens!) and `maxMessageCount = isLocalModel ? 160 : cleanedHistory.Count`, overflowing 16K–32K local GPU KV windows before eviction triggers. When eviction finally fires, quantized 20-message cliff drops discard tool outputs **silently** because `WorkingMemory` is only injected on `isSynthesisTurn`. Manual `/compact` (`CompactSessionHistoryAsync`) **omits all `tool` messages**, drops `WorkingMemory`, and executes `session.Messages.Clear()`. `StudioMemoryService.BuildTurnOneMemoryContextAsync` only runs on Turn 1 (`sessionMessageCount > 2`), and `MemExOptions.FoldDeepSubtrees` is disabled (`false`). | `Glacier.Studio.csproj:11`; `GlacierAgentEngine.cs:2792-2873` (`CompactSessionHistoryAsync`), `4877-4968` & `5147-5155` (`BuildMessagesPayload`); `StudioMemoryService.cs:606-618`, `1133`; `ChatComposer.razor:573-578` (`IsContextWarning`) |
| **Post-Edit & Build/Test Diagnostics** | `edit_file` and `write_file` update `GlacierDocTreePreviewService` and re-ingest AST symbols into `GlacierWorkspaceGraphService`. `GlacierConsoleService` enforces 120s agent timeouts, scrubs secret env vars, and blocks shell injection metacharacters. | `edit_file` / `write_file` return only `"Successfully applied N edit(s)"` with **zero syntax, compiler, or structural feedback**. `CSharpSymbolExtractor.Extract` is a single-pass lexer for declarations only (no syntax diagnostics), and `IngestFileContentCore` never prunes stale graph edges when symbols are renamed/deleted. `GlacierIntentRouter.SuperviseToolExecution` only intercepts missing `read_file` paths—never compiler errors (`CSxxxx`) or test failures. Because `ContainsDisallowedAgentShellConstruct` blocks `|`, `;`, `&&`, and `>`, agents cannot filter verbose build logs, while `TruncateCommandOutput` (`12,000` chars head/tail) silently slices out middle MSBuild error blocks. | `GlacierAgentEngine.cs:3263-3275`, `3313-3325`, `5379-5388`; `GlacierWorkspaceGraphService.cs:1172-1249`; `CSharpLexer.cs:480-500`; `GlacierIntentRouter.cs:281-318`; `GlacierConsoleService.cs:18-74` |
| **Subagent & Strix `Team N×` Delegation** | `StrixTeamClient` SSE streaming updates `AgentsTeamTab.razor` live; `ResolveDiverseRisksMember` routes the `risks` subtask to a different model family; shared workspace prefix maximizes KV cache reuse across workers; Neuralese shorthand compresses wire traffic. | Enabling `PreferTeamDispatchMode` (`Team N×`) short-circuits `ExecutePromptCoreAsync` and **bypasses `RunAgentLoopAsync` completely**: workers have **zero tools**, run a rigid 4-way split (`architecture`/`implementation`/`risks`/`verification`) capped at `MaxTokens = 220` (`SynthesisMaxTokens = 650`), and receive a shallow `BuildWorkspaceContextSnapshot` (`depth <= 3`, `scanned < 600`, max 6 files @ 1.4–2.4 KB, ignoring `WorkingMemory` & semantic search). Autonomous `team_dispatch` bypasses `analyzedIntent.AllowedTools` read-only policy. Legacy `RunHeterogeneousTeamWorkflowAsync` writes regex-scraped code blocks via `TrySaveArtifact` **without** `ContainsSensitiveSecretTarget` checks, **without** `InvalidateReadCacheForPath`, and with `diffPreview: null`. | `GlacierAgentEngine.cs:263-274`, `1483-1485`, `1848-1980`, `2015-2086`, `2088-2325`, `2397-2615`, `2693-2790`, `3680-3690`; `GlacierStudioState.cs:1004-1106`; `AgentsTeamTab.razor:281-393` |
| **Plan/Build Mode & Approval UX** | `ToolApprovalBanner.razor` provides a non-blocking `TaskCompletionSource<bool>` gate; `StudioSkillsService.NarrowAllowedTools` enforces monotonic tool narrowing; `MessageTurnCard.razor` groups consecutive successful steps cleanly into collapsible cards. | `/plan` and `/goal` are **identical aliases** (`GlacierAgentEngine.cs:503-506`) that immediately execute mutating tools—there is no real read-only Plan mode or Plan→Build transition. Read-only enforcement relies on heuristic regex `s_explicitMutationVerbRegex` (`"add"`, `"change"`, `"build"` inside questions accidentally unlock writes). Clicking `Approve All (Auto)` in `ToolApprovalBanner.razor:50-54` permanently mutates `StudioState.RequireDestructiveApproval = false` and persists it to `studio-prefs.json`, disabling gates globally (including `delete_file` and `run_command` in future sessions). `RequestToolApprovalAsync` marks `edit_file` as `IsDestructive = false`, holds only a single `_approvalTcs`, and renders diffs as raw monochrome `<pre>` text with no keyboard shortcuts or scoped session grants. | `GlacierAgentEngine.cs:503-506`, `3033-3050`; `GlacierIntentRouter.cs:101-103`, `534-547`; `GlacierStudioState.cs:41`, `300-310`, `1316-1367`; `ToolApprovalBanner.razor:4-55`; `ChatComposer.razor:151-161`; `MessageTurnCard.razor:379-443`; `ChatPanel.razor:172-201` |

---

## 2. Five Prioritized `v1.6` Harness Upgrades

Upgrades are prioritized by expected impact on real-world multi-file coding benchmark pass rate (reliability first, then context longevity, verification velocity, parallel delegation, and operator UX).

---

### Upgrade 1 (P0): Hash- & Line-Anchored Surgical Editing + Windowed `read_file`

#### Grounded Problem Statement
1. **Unnumbered, truncated reads blind the editor:** `ExecuteToolAsync("read_file")` (`GlacierAgentEngine.cs:3095-3192`) and its schema (`GlacierAgentEngine.cs:5902-5922`) accept only `{"path": "..."}`, emit raw unnumbered text, and hard-truncate at `8,000` characters (`GlacierAgentEngine.cs:3189-3191`). Any file over ~200 lines is partially unreadable, and `_readFileDedupCache` (`GlacierAgentEngine.cs:36, 3131-3138`) returns `[Already in context]` only when `!cachedRead.WasTruncated`—causing repeated truncated reads on large files.
2. **Brittle exact-match edits cause multi-turn retry loops:** `ApplySurgicalTextEdit` (`GlacierAgentEngine.cs:5650-5729`) searches solely via `normContent.IndexOf(normOld, scan, StringComparison.Ordinal)` (`GlacierAgentEngine.cs:5670`). Single-space indentation drift, trailing whitespace, or stale line assumptions cause immediate failure. Its recovery diagnostic (`GlacierAgentEngine.cs:5678-5715`) only matches tokens from `needleFirstLine`, returning 3 truncated 100-char snippets without surrounding lines or line hashes, forcing an extra `read_file` round-trip.
3. **No multi-hunk or optimistic-concurrency edit primitive:** Editing 3 non-adjacent methods in one file requires 3 sequential `edit_file` tool turns (and 3 separate approval prompts in `Ask` mode), with no file-revision / line-hash guard against external modification between `read_file` and `edit_file`.

#### Concrete C# Interface & Method Signature Sketch (AOT-Friendly)
Add `src/Glacier.Studio/Services/GlacierStudio/StudioAnchoredEditService.cs` and register DTOs in `StudioJsonContext.cs` (`[JsonSerializable]`):

```csharp
namespace Glacier.Studio.Services;

public enum EditMatchStrategy : byte
{
    ExactOrdinal = 0,
    LineTrimmedWhitespace = 1,
    IndentationNormalized = 2,
    LineHashAnchor = 3
}

public sealed record FileReadWindowRequest(
    string Path,
    int StartLine = 1,
    int MaxLines = 220,
    bool IncludeLineHashes = true);

public sealed record FileReadWindowResult(
    bool Ok,
    string RelativePath,
    string FileSha256Prefix,   // 12-hex-char optimistic concurrency revision tag
    int StartLine,
    int EndLine,
    int TotalLines,
    bool HasMoreLines,
    string FormattedContent,   // e.g. "0042#a9f1|    public void Run()"
    string? Error = null);

public sealed record AnchoredEditHunk(
    string? OldText,           // Optional when StartAnchor + EndAnchor supplied
    string NewText,
    string? StartAnchor = null,// Format: "<line>:<4-hex-hash>", e.g. "42:a9f1"
    string? EndAnchor = null,  // Inclusive end line anchor for range replace/delete
    bool ReplaceAll = false);

public sealed record AnchoredEditRequest(
    string Path,
    IReadOnlyList<AnchoredEditHunk> Hunks,
    string? ExpectedFileRevision = null);

public sealed record EditMismatchContext(
    int HunkIndex,
    string Reason,
    int SuggestedStartLine,
    int SuggestedEndLine,
    string AnchorableSnippet); // Numbered + hashed +/-8 line window around closest match

public sealed record AnchoredEditOutcome(
    bool Ok,
    string UpdatedContent,
    string NewFileRevision,
    int AppliedHunkCount,
    EditMatchStrategy StrongestFallbackUsed,
    UnifiedDiffResult? Diff,
    EditMismatchContext? Mismatch = null);

public interface IStudioAnchoredEditService
{
    ValueTask<FileReadWindowResult> ReadWindowAsync(
        string workspaceRoot,
        FileReadWindowRequest request,
        CancellationToken ct = default);

    AnchoredEditOutcome ApplyEdits(
        string relativePath,
        string originalRaw,
        AnchoredEditRequest request);

    static string ComputeLineHash4(ReadOnlySpan<char> trimmedLine)
        => StudioAnchoredEditService.ComputeXxHashOrShaPrefix4(trimmedLine);
}
```

**Integration hooks:**
- Extend `GetToolsSchema` (`GlacierAgentEngine.cs:5902-5948`) so `read_file` accepts optional `start_line` and `max_lines`, and `edit_file` accepts either legacy `old_text`/`new_text` (100% backward compatible) **or** `edits: [{start_anchor, end_anchor, old_text, new_text}]` + optional `expected_revision`.
- Update `_readFileDedupCache` (`GlacierAgentEngine.cs:36`) key to `"{sessionId}|{canonicalPath}|{startLine}|{maxLines}"` so windowed pagination never collides with dedup hits.
- On mismatch (`!outcome.Ok`), inject `outcome.Mismatch.AnchorableSnippet` directly into the tool result so the model can self-correct on the very next turn **without** spending a full extra `read_file` turn.

#### Failure Modes & Guardrails
- **Stale-anchor corruption:** If a file changed on disk between `read_file` and `edit_file` (external editor or previous edit in the same turn), every `StartAnchor`/`EndAnchor` hash is verified against the current file lines before mutating. Any hash mismatch rejects the entire batch atomically (all-or-nothing) and returns fresh anchored lines around the shifted region.
- **Fuzzy-match ambiguity:** Fallback ladder runs strictly in order (`ExactOrdinal` -> `LineTrimmedWhitespace` -> `IndentationNormalized` -> `LineHashAnchor`), and **never** applies a fuzzy tier if `> 1` location matches without `ReplaceAll = true` or explicit `StartAnchor`.
- **Secret & boundary preservation:** `ReadWindowAsync` and `edit_file` must run `GlacierAgentEngine.TryResolveWorkspacePath` (`GlacierAgentEngine.cs:2989`) and `ContainsSensitiveSecretTarget` (`GlacierAgentEngine.cs:5731`) *before* opening the file or computing hashes.
- **Atomicity & thread safety:** Writes use `StudioMemoryService.AtomicWriteAllText` (`StudioMemoryService.cs:1252-1275`) (temp-file + `File.Move(..., overwrite: true)`) instead of raw `File.WriteAllTextAsync`, eliminating half-written files on cancellation; CRLF vs LF line endings are preserved per-file. Per-path `SemaphoreSlim` stripes prevent concurrent edits to the same file.

#### Measurable Benchmark Hypothesis (100-pt Rubric)
- **Metric Suite:** 25-task multi-file C# refactoring & bug-fix benchmark (files ranging 250–3,000 LOC, mixed CRLF/LF, similar helper methods across classes) scored on a 100-pt rubric: 40 pts task correctness (`dotnet test`), 25 pts first-attempt edit success rate, 20 pts total tool turns to green, 15 pts zero unintended diff churn.
- **Hypothesis vs `v1.5.0`:** First-attempt `edit_file` success rate rises from ~68% to **>= 94%**, median turns spent on read/edit retries drops by **>= 35%**, and total rubric score improves by **+14 to +18 points** (particularly on files > 8,000 chars where `v1.5.0` cannot inspect lines past offset 8,000).

---

### Upgrade 2 (P0): Prefix-Stable Semantic Turn Folding & Tiered Context Compaction

#### Grounded Problem Statement
1. **Hardcoded 240 KB window contradicts `v1.5.0` claims and overflows local KV budgets:** `Glacier.Studio.csproj:11` advertises `32K/24-msg local history compaction`, yet `GlacierAgentEngine.BuildMessagesPayload` (`GlacierAgentEngine.cs:4921-4922`) sets `maxTotalChars = 240000` (~60K tokens) and `maxMessageCount = isLocalModel ? 160 : cleanedHistory.Count`. Local 8B–32B runtimes (`Glacier.Inference`, Ollama, LM Studio) configured with 16K–32K context silently truncate from the front on the server, destroying the system prompt and pinned user specification, or return empty completions (`GlacierAgentEngine.cs:1645-1677`).
2. **Quantized eviction loses state without folding:** When `BuildMessagesPayload` finally evicts at 20-message boundaries (`GlacierAgentEngine.cs:4943-4950`), `WorkingMemory` is **not** injected unless `isSynthesisTurn == true` (`GlacierAgentEngine.cs:5147-5155`). Worse, `StudioWorkingMemory` (`GlacierStudioModels.cs:122-213`) caps `EstablishedFacts` at 20 and `EpisodicTrace` at 25 FIFO items—silently dropping early architectural invariants and edited-file paths.
3. **Destructive `/compact` wipes tool provenance:** `CompactSessionHistoryAsync` (`GlacierAgentEngine.cs:2792-2873`) builds `textToSummarize` from only `user` and `assistant` prose (`GlacierAgentEngine.cs:2812-2823`), **completely skipping all `role == "tool"` messages** (compiler errors, diffs, read excerpts), then executes `session.Messages.Clear()` (`GlacierAgentEngine.cs:2842`), erasing recent turns and destroying KV prefix stability.
4. **Under-utilized `StudioMemoryService` / `Glacier.MemEx`:** `BuildTurnOneMemoryContextAsync` (`StudioMemoryService.cs:606-618`) aborts whenever `sessionMessageCount > 2`, and `MemExOptions.FoldDeepSubtrees` is explicitly disabled (`false`, `StudioMemoryService.cs:1133`), meaning mid-session topic shifts or post-compaction recalls cannot pull evicted tool evidence back from `Glacier.MemEx`.

#### Concrete C# Interface & Method Signature Sketch (AOT-Friendly)
Add `src/Glacier.Studio/Services/GlacierStudio/StudioContextCompactor.cs` and wire into `GlacierAgentEngine.BuildMessagesPayload` and `CompactSessionHistoryAsync`:

```csharp
namespace Glacier.Studio.Services;

public sealed record ContextBudgetProfile(
    int SoftTokenLimit,        // Triggers background folding (e.g. 12_000 local / 48_000 cloud)
    int HardTokenLimit,        // Must fit before HTTP dispatch (e.g. 24_000 local / 96_000 cloud)
    int PreserveRecentTurns,   // Tail turns kept verbatim (e.g. 6 turns)
    int ToolOutputSoftChars,   // Per-tool verbatim cap in hot tail (e.g. 4_000 local / 8_000 cloud)
    int FoldedToolSummaryChars // Per-tool folded stub in cold prefix (e.g. 240 chars)
);

public sealed record FoldedTurnSpan(
    string SpanId,
    int FromMessageIndex,
    int ToMessageIndex,
    string LedgerMarkdown,     // Deterministic facts: files read/edited, symbol hashes, build/test outcomes
    string? SemanticSummary,   // Optional LLM-compressed narrative (or deterministic fallback)
    IReadOnlyList<string> EvictedMemExTraceIds,
    int EstimatedTokensBefore,
    int EstimatedTokensAfter,
    DateTimeOffset CreatedUtc);

public sealed record CompactionPlanResult(
    bool DidCompact,
    int EstimatedPromptTokens,
    string? PinnedCompactionDigest, // Inserted once at stable boundary message[1] to preserve KV prefix
    int ActiveWindowStartIndex,
    FoldedTurnSpan? NewFoldedSpan);

public interface IStudioContextCompactor
{
    ContextBudgetProfile ResolveBudget(ModelServerProvider provider, string? modelName, int? reportedContextLength);

    /// <summary>
    /// Stage 1 (Zero-LLM, deterministic, prefix-stable): folds aged tool outputs older than
    /// PreserveRecentTurns into compact artifact stubs + persists full evicted snippets into StudioMemoryService
    /// with retrieval IDs so the agent can pull details on demand.
    /// </summary>
    ValueTask<CompactionPlanResult> PrepareWindowAsync(
        StudioSession session,
        ContextBudgetProfile budget,
        StudioMemoryService memoryService,
        CancellationToken ct = default);

    /// <summary>
    /// Stage 2 (Semantic compaction for /compact or hard-limit breach): preserves verbatim tail turns,
    /// includes tool outcomes & WorkingMemory in summarization input, and appends a FoldedTurnSpan
    /// checkpoint to session instead of clearing session.Messages.
    /// </summary>
    Task<FoldedTurnSpan> CompactOlderTurnsAsync(
        StudioSession session,
        ContextBudgetProfile budget,
        Func<IReadOnlyList<ChatRequestMessageDto>, CancellationToken, Task<string>> summarizeCallback,
        StudioMemoryService memoryService,
        CancellationToken ct = default);
}
```

**Prefix-cache discipline & on-demand recall:**
- Persist `List<FoldedTurnSpan> CompactionCheckpoints` on `StudioSession` (`GlacierStudioModels.cs:109`, registered in `StudioJsonContext.cs`).
- Only advance `ActiveWindowStartIndex` when `EstimatedPromptTokens >= budget.SoftTokenLimit` (never mutating older messages mid-turn), preserving byte-identical KV prefixes across active ReAct tool cycles (keeping the invariant enforced by `BuildMessagesPayload_PreservesByteIdenticalPrefixAcrossToolTurns` in `StudioHarnessHardeningTests.cs:245-305`).
- Add a lightweight read-only tool `recall_evicted_context(trace_id | query)` backed by `StudioMemoryService` (with `FoldDeepSubtrees = true` enabled in `StudioMemoryService.CreateEngine` at line `1133`) so evicted compiler outputs or file reads remain retrievable on demand.
- Replace hardcoded `12_000` / `32_000` thresholds in `ChatComposer.IsContextWarning` (`ChatComposer.razor:573-578`) with `IStudioContextCompactor.ResolveBudget(...)`.

#### Failure Modes & Guardrails
- **KV cache thrashing:** Never mutate `messages[0]` (system prompt) on every turn; freeze each `FoldedTurnSpan` checkpoint as an immutable message block and only roll forward on checkpoint creation (every ~8–12 turns or on explicit `/compact`).
- **Secret leakage into checkpoints or MemEx:** Every `FoldedTurnSpan.LedgerMarkdown`, `SemanticSummary`, and evicted tool trace **must** pass through `StudioMemoryService.RedactSecrets` (`StudioMemoryService.cs:498-515`) prior to persisting to session JSON or `memex.jsonl`.
- **Orphaned `tool_calls` / `tool` pairs:** `ActiveWindowStartIndex` must snap backward/forward to a clean `user` turn boundary (preserving the exact pairing check in `BuildMessagesPayload`, `GlacierAgentEngine.cs:4952-4959, 5199-5206`).
- **Summarizer failure or cancellation:** If `summarizeCallback` times out, throws, or is cancelled (`ct`), Stage 2 deterministically falls back to `LedgerMarkdown` (files touched, symbols discovered, last build/test exit codes, pinned user goal) without clearing `session.Messages`.
- **Thread safety:** Compaction runs strictly inside `_turnLock` (`GlacierAgentEngine.cs:33`) and snapshots `session.Messages` before calling async MemEx storage.

#### Measurable Benchmark Hypothesis (100-pt Rubric)
- **Metric Suite:** 10 long-horizon (30–50 turn) multi-stage coding sessions on a 32K-context local model (`Qwen2.5-Coder` / `Glacier-Grandmaster`) requiring recall of an invariant from Turn 2 while fixing a test failure at Turn 35. Rubric (100 pts): 35 pts final test pass rate, 25 pts Turn-2 invariant recall accuracy, 20 pts KV prefix cache hit ratio (`cached_tokens / prompt_tokens`), 20 pts zero context-overflow / empty-completion errors.
- **Hypothesis vs `v1.5.0`:** Zero server-side context-window truncations on 32K local endpoints (down from ~60% failure rate past turn 25 in `v1.5.0`), Turn-2 invariant retention rises from ~30% to **>= 90%**, KV prefix hit rate stays **>= 80%** between checkpoints, yielding **+20 to +26 points** on the long-horizon rubric.

---

### Upgrade 3 (P1): Automated Post-Edit & Build/Test Diagnostic Feedback Loop

#### Grounded Problem Statement
1. **Blind file writes:** After `edit_file` (`GlacierAgentEngine.cs:3263-3275`) or `write_file` (`GlacierAgentEngine.cs:3313-3325`) saves a `.cs`, `.razor`, `.json`, or `.csproj` file, the engine immediately returns `"Successfully applied N edit(s)"`. Even a missing brace, malformed JSON, or undefined symbol goes unnoticed until the model manually remembers to call `run_command("dotnet build")`, wasting 2–4 extra turns per typo.
2. **Stale Knowledge Graph edges & lexer-only parsing:** `GlacierWorkspaceGraphService.IngestFileContentCore` (`GlacierWorkspaceGraphService.cs:1172-1249`) calls `CSharpSymbolExtractor.Extract` (`CSharpLexer.cs:480`), which only emits declarations—it reports zero syntax errors (unclosed braces/strings/brackets) and never removes obsolete nodes/edges when types or methods are deleted/renamed.
3. **Unstructured command output & shell-filtering lockout:** `GlacierConsoleService.ContainsDisallowedAgentShellConstruct` (`GlacierConsoleService.cs:18-74`) blocks pipes (`|`), redirections (`>`), and chaining (`;`, `&&`). When an agent runs `dotnet build` or `dotnet test`, verbose restore/MSBuild output exceeds `TruncateCommandOutput`'s `12,000`-char cap (`GlacierAgentEngine.cs:5379-5388`), truncating the middle 4,000+ characters where primary `CSxxxx` errors or xUnit assertion failures live. Meanwhile, `GlacierIntentRouter.SuperviseToolExecution` (`GlacierIntentRouter.cs:281-318`) ignores `edit_file`, `write_file`, and `run_command` errors completely.

#### Concrete C# Interface & Method Signature Sketch (AOT-Friendly)
Add `src/Glacier.Studio/Services/GlacierStudio/StudioDiagnosticsService.cs` and wire it into `GlacierAgentEngine.ExecuteToolAsync` (post-`edit_file`/`write_file`/`run_command`) and `GlacierIntentRouter.SuperviseToolExecution`:

```csharp
namespace Glacier.Studio.Services;

public enum DiagnosticSeverity : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}

public enum DiagnosticSource : byte
{
    StructuralFastCheck = 0, // <5ms in-process CSharpLexer / JsonDocument / XmlReader check
    DotnetCompiler = 1,      // Incremental dotnet build --no-restore -v:q -nologo
    TestRunner = 2,          // Parsed xUnit/VSTest failure summary
    McpAnalyzer = 3          // Optional SharpTools / Roslyn LSP MCP diagnostics
}

public sealed record StudioDiagnosticItem(
    string Code,             // e.g. "CS1002", "JSON001", "LEX_UNCLOSED_BRACE", "XUNIT_FAIL"
    DiagnosticSeverity Severity,
    DiagnosticSource Source,
    string RelativePath,
    int Line,
    int Column,
    string Message,
    bool IsNewSinceBaseline = true);

public sealed record DiagnosticReport(
    bool Passed,
    DiagnosticSource HighestTierRun,
    double ElapsedMs,
    IReadOnlyList<StudioDiagnosticItem> Diagnostics,
    string CompactPromptSummary); // Bounded <= 1,800 chars, prioritized errors-first

public interface IStudioDiagnosticsService
{
    /// <summary>
    /// Tier-0 (<5ms, zero process spawn): runs CSharpLexer delimiter/literal balance check,
    /// JsonDocument.Parse for .json, XmlReader well-formedness for .csproj/.razor-xml.
    /// Runs synchronously/immediately after every edit_file/write_file.
    /// </summary>
    DiagnosticReport RunFastStructuralCheck(string relativePath, string content);

    /// <summary>
    /// Tier-1 (debounced/opt-in per project): resolves nearest owning .csproj via GlacierWorkspaceGraphService,
    /// executes bounded `dotnet build <proj> --no-restore --verbosity quiet -nologo` (or queries connected
    /// Roslyn/SharpTools MCP server if online), parses MSBuild/CSC errors, and diffs against pre-edit baseline.
    /// </summary>
    Task<DiagnosticReport> RunIncrementalBuildCheckAsync(
        string workspaceRoot,
        IReadOnlyList<string> modifiedRelativePaths,
        CancellationToken ct = default);

    /// <summary>
    /// Structured parser for `run_command` output: extracts compiler diagnostics (`file(line,col): error CSxxxx`),
    /// failed test names + stack locations, and build summary BEFORE TruncateCommandOutput discards the middle.
    /// </summary>
    DiagnosticReport ParseCommandDiagnostics(string command, int exitCode, string rawOutput, string workspaceRoot);
}
```

**Integration hooks:**
- **Post-edit Tier-0 injection:** In `ExecuteToolAsync("edit_file")` (`GlacierAgentEngine.cs:3274`) and `write_file` (`GlacierAgentEngine.cs:3324`), invoke `RunFastStructuralCheck` and append any Tier-0 errors directly to the tool output (with exact `L{line}:C{col}` pointers).
- **Batched Tier-1 verification:** When a single assistant turn contains multiple `edit_file`/`write_file` calls (`GlacierAgentEngine.cs:1472`), run Tier-1 `RunIncrementalBuildCheckAsync` **once after the last mutating tool call in that turn** (not per-file mid-refactor!) so multi-file edits (e.g., interface + implementation) don't trigger false-positive intermediate compile errors.
- **Diagnostic-preserving command truncation:** In `ExecuteToolAsync("run_command")` (`GlacierAgentEngine.cs:3093`), when `exitCode != 0`, prepend `ParseCommandDiagnostics(...).CompactPromptSummary` (deduplicated top 15 errors + exact file:line anchors) ahead of the truncated raw tail.
- **Graph cleanup on edit:** Extend `GlacierWorkspaceGraphService.IngestFileContentCore` (`GlacierWorkspaceGraphService.cs:1172`) to track per-file declared symbols and mark removed symbols stale when re-ingesting an edited file.

#### Failure Modes & Guardrails
- **Runaway build processes & cancellation:** `RunIncrementalBuildCheckAsync` spawns `dotnet` directly via `ProcessStartInfo.ArgumentList` (no shell interpolation, zero injection risk), enforces a strict 25s timeout linked to turn `ct`, kills the entire process tree on cancellation (`process.Kill(entireProcessTree: true)`), and scrubs secrets via `GlacierMcpClient.ScrubSensitiveEnvironmentVariables` (`GlacierConsoleService.cs:396`).
- **False-positive noise from pre-existing repo errors:** Baseline diagnostics captured on first edit in a session are diffed (`IsNewSinceBaseline`) so only newly introduced errors/warnings are flagged prominently.
- **Single-flight serialization:** A per-project `SemaphoreSlim` coalesces concurrent build checks; if a newer edit arrives while a build is running, the older build CTS is cancelled.
- **Non-.NET workspaces:** Auto-detects project ecosystem from workspace topology (`.csproj`/`.slnx` -> `dotnet`, `tsconfig.json` -> `tsc --noEmit`, `pyproject.toml` -> `py_compile`/`ruff` if installed) and degrades cleanly to Tier-0 structural checks when toolchains are absent.

#### Measurable Benchmark Hypothesis (100-pt Rubric)
- **Metric Suite:** 20 bug-fix and feature-implementation tasks across multi-project `.NET 10` solutions with strict `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`. Rubric (100 pts): 45 pts final green `dotnet build` + `dotnet test`, 25 pts mean turns-to-compile-green, 15 pts recovery from intentional multi-file signature changes, 15 pts diagnostic token efficiency.
- **Hypothesis vs `v1.5.0`:** Mean turns from first edit to green build drops by **>= 40%**, "claimed done while broken" false-completion rate drops from ~22% to **< 3%**, and overall benchmark score increases by **+15 to +20 points**.

---

### Upgrade 4 (P1): Scoped Subagent & Strix `Team N×` Context Handoff Architecture

#### Grounded Problem Statement
1. **`Team N×` mode severs tool access and agentic verification:** When `PreferTeamDispatchMode` is active, `ExecutePromptCoreAsync` (`GlacierAgentEngine.cs:263-274`) routes prompts straight to `RunStrixTeamSlashCommandAsync` (`GlacierAgentEngine.cs:1848-1980`), bypassing `RunAgentLoopAsync`. Workers execute a static 4-way split (`architecture`, `implementation`, `risks`, `verification` at `GlacierAgentEngine.cs:2050-2085`) capped at `MaxTokens = 220` (`GlacierStudioState.cs:1063`), with `SynthesisMaxTokens = 650` (`GlacierStudioState.cs:1064`) and **no ability to inspect files, run searches, or verify code**.
2. **Shallow, synchronous context snapshot drops session state:** `BuildWorkspaceContextSnapshot` (`GlacierAgentEngine.cs:2088-2325`) walks the disk synchronously (`depth >= 3`, `scanned < 600`), picks up to 6 files truncated to `1,400–2,400` chars (`totalBudget = 12000`), and never incorporates `session.WorkingMemory`, `StudioMemoryService` traces, or `GlacierWorkspaceGraphService.SearchSemanticAsync` (`GlacierWorkspaceGraphService.cs:722`).
3. **Security & policy bypasses in team workflows:**
   - `GlacierAgentEngine.cs:1484` explicitly exempts `team_dispatch` from `analyzedIntent.AllowedTools` policy checks.
   - Legacy `RunHeterogeneousTeamWorkflowAsync` (`GlacierAgentEngine.cs:2397-2615`) auto-writes regex-scraped markdown code blocks via `PersistExtractedCodeArtifacts` -> `TrySaveArtifact` (`GlacierAgentEngine.cs:2693-2790`), which **omits `ContainsSensitiveSecretTarget`**, omits `InvalidateReadCacheForPath`, and requests approval with `diffPreview: null` (`GlacierAgentEngine.cs:2521`).
4. **No structured handoff back to the lead coding loop:** When the lead agent invokes `team_dispatch` (`GlacierAgentEngine.cs:3680-3690`), results return as a flat string (`FormatTeamDispatchToolResult`, `GlacierAgentEngine.cs:2364-2395`) that is neither parsed into typed artifacts/risks/file-targets nor recorded in `WorkingMemory` beyond a 1-line trace.

#### Concrete C# Interface & Method Signature Sketch (AOT-Friendly)
Add `src/Glacier.Studio/Services/GlacierStudio/StudioSubagentOrchestrator.cs`, unify `team_dispatch` + `PreferTeamDispatchMode`, and deprecate unsafe regex auto-writing in `TrySaveArtifact`:

```csharp
namespace Glacier.Studio.Services;

public enum SubagentRole : byte
{
    Explorer = 0,       // Read-only bounded local ReAct loop (read_file, search_workspace, query_knowledge_graph)
    Reviewer = 1,       // Read-only security/concurrency/edge-case reviewer (routes to diverse model family)
    Architect = 2,      // Read-only design & interface planner
    Verifier = 3        // Read-only + scoped build/test runner (`dotnet test`/`dotnet build` only)
}

public sealed record SubagentContextBundle(
    string WorkspaceRoot,
    string Objective,
    string SharedPrefixContext,            // KV-cacheable: Graph + Semantic top-K + WorkingMemory facts
    IReadOnlyList<string> SeedFiles,       // Already vetted against ContainsSensitiveSecretTarget
    int MaxContextChars,
    int MaxToolSteps);                     // 0 for pure Strix LLM worker, 1..6 for tool-enabled local subagent

public sealed record SubagentTaskSpec(
    string TaskId,
    SubagentRole Role,
    string Prompt,
    string? PreferredMember = null,        // Supports ResolveDiverseRisksMember
    int MaxTokens = 768,                   // Raised from 220; configurable per role
    bool AllowReadOnlyTools = true);

public sealed record SubagentHandoffArtifact(
    string TaskId,
    SubagentRole Role,
    string ExecutedByMember,
    bool Ok,
    double LatencyMs,
    string ConciseSummary,                 // Injected into lead agent context (bounded <= 1,200 chars)
    IReadOnlyList<string> CitedFiles,      // Validated relative workspace paths
    IReadOnlyList<string> RisksOrBlockers,
    string? ProposedPatchSpec = null,      // Advisory only — lead agent applies via anchored edit_file!
    string? Error = null);

public sealed record TeamHandoffEnvelope(
    bool Ok,
    double TotalWallMs,
    double Speedup,
    string SynthesizedGuidance,
    IReadOnlyList<SubagentHandoffArtifact> Artifacts);

public interface IStudioSubagentOrchestrator
{
    Task<SubagentContextBundle> BuildGroundedContextAsync(
        StudioSession session,
        string workspaceRoot,
        string objective,
        CancellationToken ct = default);

    /// <summary>
    /// Fans out parallel read-only subagents across Strix Team workers (and/or local bounded tool-enabled
    /// subagent loops) and returns a structured TeamHandoffEnvelope to feed back into the lead RunAgentLoopAsync.
    /// </summary>
    Task<TeamHandoffEnvelope> DispatchAsync(
        SubagentContextBundle bundle,
        IReadOnlyList<SubagentTaskSpec> tasks,
        Action<LiveTeamTaskStatus>? onProgress = null,
        CancellationToken ct = default);
}
```

**Integration hooks:**
- **Lead-agent-first `Team N×` execution:** When `PreferTeamDispatchMode` is ON and the intent requires code mutation (`CodeModification` / `FeatureCreation`), `RunAgentLoopAsync` runs Phase 1 via `IStudioSubagentOrchestrator.DispatchAsync` (parallel Explorer + Diverse-Model Reviewer + Verifier with `MaxTokens = 768`, `SynthesisMaxTokens = 1600`), injects the `TeamHandoffEnvelope` into `WorkingMemory`, and then lets the lead ReAct loop execute real anchored `edit_file` + `run_command` verification!
- **Graph + Semantic + WorkingMemory context builder:** `BuildGroundedContextAsync` combines `GlacierWorkspaceGraphService.SearchSemanticAsync` (`GlacierWorkspaceGraphService.cs:722`), `QueryNeighborhoodSummaryAsync`, `session.WorkingMemory`, and `StudioState.TouchedFiles` asynchronously (never blocking the thread pool with unguarded recursive walks).
- **Harden `TrySaveArtifact` (`GlacierAgentEngine.cs:2751-2790`):** Immediately enforce `ContainsSensitiveSecretTarget`, `InvalidateReadCacheForPath`, and per-file unified diff previews—or route all team mutations exclusively through the lead agent's `edit_file`/`write_file` approval gate.

#### Failure Modes & Guardrails
- **Write-write races between parallel workers:** Subagents are **strictly read-only** (`SubagentRole` never includes `edit_file`, `write_file`, `delete_file`, or mutating `run_command`). Only the single-writer lead loop inside `_turnLock` mutates the workspace.
- **Secret exfiltration to LAN Strix workers:** `BuildGroundedContextAsync` filters every path via `TryResolveWorkspacePath` + `ContainsSensitiveSecretTarget` AND scrubs every excerpt via `StudioMemoryService.RedactSecrets` before transmitting over `StrixTeamEndpoint` (even with `StrixLink-PQ`).
- **Straggler / dead-node stalls:** Per-task timeout linked to parent `ct` + Strix hedge (`_strixHedgeMs`) + partial-success tolerance (if 3/4 workers succeed, return partial `TeamHandoffEnvelope` with explicit `RisksOrBlockers` note rather than failing the whole turn).
- **Policy enforcement:** Remove the `team_dispatch` exemption at `GlacierAgentEngine.cs:1484`; gate `team_dispatch` explicitly inside `GlacierIntentRouter.s_readOnlyTools` / `s_allCoreTools` and respect scheduled-run guards.

#### Measurable Benchmark Hypothesis (100-pt Rubric)
- **Metric Suite:** 15 multi-module architecture + implementation tasks comparing `v1.5.0` `Team 4×` mode vs `v1.6` Lead-Orchestrated Subagent Handoff. Rubric (100 pts): 40 pts compiled & passing implementation, 25 pts architectural/edge-case coverage (diverse-model reviewer catches), 20 pts wall-clock speedup vs single-node serial loop, 15 pts zero hallucinated file paths.
- **Hypothesis vs `v1.5.0`:** Because `v1.5.0` `Team 4×` cannot invoke tools or verify builds, implementation pass rate jumps from ~15% to **>= 82%**, hallucinated symbol citations drop by **>= 65%**, and parallel exploration retains a **>= 1.8× wall-clock speedup** on 4-node Strix clusters (+28 to +35 points vs `v1.5.0` `Team 4×`).

---

### Upgrade 5 (P2): First-Class Plan/Build Mode & Scoped Risk-Tiered Approval UX

#### Grounded Problem Statement
1. **No genuine Plan vs Build mode:** `/plan` and `/goal` execute the exact same code path (`GlacierAgentEngine.cs:503-506`), immediately unlocking `write_file`, `edit_file`, `delete_file`, and `run_command`. Meanwhile, `GlacierIntentRouter.GetDynamicSkillsForArchetype` (`GlacierIntentRouter.cs:534-547`) guesses read-only vs mutating via `s_explicitMutationVerbRegex` (`GlacierIntentRouter.cs:101-103`), which contains broad words like `add`, `change`, `build`, `update`—so a read-only question like `"Should we add caching or change the lock?"` silently enables mutating tools.
2. **Dangerous global `Approve All (Auto)` persistence:** Clicking `Approve All (Auto)` in `ToolApprovalBanner.razor:31-37, 50-54` executes `StudioState.RequireDestructiveApproval = false`, which invokes `SavePreferencesToDisk()` (`GlacierStudioState.cs:307`). One click to avoid approving 5 `edit_file` calls permanently disables approval gates for `delete_file` and `run_command` across **all future sessions and workspaces**.
3. **Inconsistent risk classification & single-slot approval race:** `GlacierStudioState.RequestToolApprovalAsync` (`GlacierStudioState.cs:1316-1354`) sets `IsDestructive = false` for `edit_file` (`GlacierStudioState.cs:1329-1334`) despite gating it via `ConfirmDestructiveToolIfNeededAsync`. Calling `RequestToolApprovalAsync` while another approval is pending forcibly cancels the first (`_approvalTcs?.TrySetResult(false)` at line `1321`).
4. **Low-ergonomics diff & plan review UI:** `ToolApprovalBanner.razor:20-23` dumps `DiffPreview` into an unstyled monochrome `<pre>`, `MessageTurnCard.razor:379-402` renders `ExecutionPlan` as passive text with no "Approve Plan & Switch to Build" button, and `MessageTurnCard.razor:430-441` renders `edit_file` tool outputs as raw text instead of structured colored diff lines (even though `StudioDiffService.BuildUnifiedDiff` already produces typed `IReadOnlyList<DiffLine>` with `DiffLineKind.Added`/`Removed`/`Hunk` at `StudioDiffService.cs:12-25`!).

#### Concrete C# Interface & Method Signature Sketch (AOT-Friendly)
Add `src/Glacier.Studio/Services/GlacierStudio/StudioApprovalPolicyService.cs`, add `HarnessExecutionMode` to `GlacierStudioState.cs` / `StudioPreferencesPayload` (`StudioJsonContext.cs`), and upgrade `ChatComposer.razor`, `ToolApprovalBanner.razor`, and `MessageTurnCard.razor`:

```csharp
namespace Glacier.Studio.Services;

public enum HarnessExecutionMode : byte
{
    Plan = 0,   // Strictly read-only tools + structured plan artifact; zero file/shell mutations
    Build = 1,  // Full coding tools governed by StudioApprovalPolicyService
    Review = 2  // Read-only + read-only verification commands (git diff/status, dotnet test --no-build)
}

public enum ToolRiskTier : byte
{
    ReadOnly = 0,       // Auto-allowed in Plan, Build, Review
    WorkspaceEdit = 1,  // edit_file, write_file (diff-previewed; eligible for session grant)
    BuildAndTest = 2,   // Whitelisted safe run_command prefixes (dotnet build/test, git status/diff)
    Destructive = 3     // delete_file, arbitrary run_command, write_memory(user), save_skill
}

public enum ApprovalGrantScope : byte
{
    Once = 0,
    SessionToolTier = 1,  // e.g. "Allow WorkspaceEdit for this session" (never persisted globally!)
    SessionPathPrefix = 2,// e.g. "Allow edits under src/Glacier.Studio/ for this session"
    Deny = 3
}

public sealed record ToolApprovalRequest(
    string RequestId,
    string SessionId,
    string ToolName,
    ToolRiskTier RiskTier,
    string TargetSummary,
    UnifiedDiffResult? StructuredDiff, // Drives colored +/- hunk rendering in ToolApprovalBanner
    string? CommandPreview = null);

public sealed record ToolApprovalDecision(
    bool Approved,
    ApprovalGrantScope GrantScope,
    string? ScopePattern = null,
    string? OperatorNote = null);      // Optional denial/redirect hint fed back to the model!

public interface IStudioApprovalPolicyService
{
    ToolRiskTier ClassifyTool(string toolName, string targetOrCommand, HarnessExecutionMode mode);

    bool IsAllowedInMode(string toolName, string targetOrCommand, HarnessExecutionMode mode, out string blockReason);

    bool HasActiveSessionGrant(string sessionId, ToolRiskTier tier, string? relativePath);

    void RecordSessionGrant(string sessionId, ToolRiskTier tier, ApprovalGrantScope scope, string? scopePattern);

    void ClearSessionGrants(string sessionId);
}
```

**UI & interaction upgrades:**
- **`ChatComposer.razor` (`lines 151-161`):** Add a crisp 3-state segmented mode pill: `Plan` | `Build` | `Review` (shortcut `Ctrl+Shift+M`), keeping `Plan` strictly read-only at the engine policy layer (`GlacierAgentEngine.cs:1483`) regardless of prompt phrasing. Typing `/plan <objective>` switches the active turn into `HarnessExecutionMode.Plan` and produces a structured plan artifact.
- **`MessageTurnCard.razor` (`RenderPlanCard`, lines `379-402`):** Add a single-click **"Approve Plan & Run in Build"** button (plus **"Revise Plan"**) on Plan-mode turns, and render colored `DiffLine` hunks inside `RenderToolCard` (`lines 404-443`) for `edit_file` / `write_file`.
- **`ToolApprovalBanner.razor` (`lines 4-55`):**
  - Render `StructuredDiff.Lines` with semantic classes (`gs-diff-add`, `gs-diff-del`, `gs-diff-hunk`) and `+added / -removed` badges.
  - Replace global `Approve All (Auto)` with tiered session-scoped actions: **`Approve Once (Y)`**, **`Allow Edits This Session (S)`** (never auto-approves `Destructive` tier and never writes `RequireDestructiveApproval = false` to `studio-prefs.json`), **`Deny + Feedback (N)`** (feeds an optional 1-line correction straight into the tool result so the agent pivots instead of stalling).
  - Queue pending requests in a thread-safe FIFO channel inside `GlacierStudioState` so concurrent approvals never silently cancel each other.

#### Failure Modes & Guardrails
- **Mode confusion / privilege escalation:** `HarnessExecutionMode.Plan` is enforced **server-side inside `GlacierAgentEngine.ExecuteToolAsync`** (not just via prompt instructions or `GetToolsSchema` omission), so even if a model emits XML `<tool_call>` markup for `write_file` or `run_command`, the engine rejects it deterministically.
- **Scheduled routine isolation:** Scheduled runs (`isScheduled == true` in `GlacierAgentEngine.cs:3040-3044`) remain unconditionally denied for `WorkspaceEdit` and `Destructive` tiers regardless of any active session grants.
- **Session grant leakage:** Grants live in an in-memory `ConcurrentDictionary<string, ...>` keyed by `session.Id`, cleared on `/clear`, `/reset`, workspace switch (`SwitchProject`), and app restart—never serialized to `studio-prefs.json`.
- **Keyboard focus traps:** Approval shortcuts (`Y`/`S`/`N`/`Esc`) only fire when `PendingApproval != null` and focus is not inside an editable `<textarea>`/`<input>`.

#### Measurable Benchmark Hypothesis (100-pt Rubric)
- **Metric Suite:** 15-scenario operator-in-the-loop & automated bUnit/Playwright harness evaluation covering read-only planning prompts containing mutation words, multi-file refactorings requiring approval, and destructive command gating. Rubric (100 pts): 30 pts zero unintended mutations in `Plan`/`Review` mode, 25 pts approval clicks required per 5-file edit task, 25 pts destructive-gate retention after allowing session edits, 20 pts diff-review accuracy & latency (including keyboard-only flow).
- **Hypothesis vs `v1.5.0`:** Unintended mutation attempts in `/plan` drop from 100% possible to **0%**, approval friction on a 5-file edit drops from 5 clicks (or unsafe global `Auto`) to **1 session-scoped click** while preserving **100%** gating on `delete_file` and arbitrary `run_command`, improving the UX/safety rubric by **+25 to +32 points**.

---

## 3. Cross-Cutting Invariants & AOT / Codebase Conventions

All five upgrades must uphold `Glacier.Studio`'s existing architecture guarantees:
1. **NativeAOT / Source-Generated JSON:** Every new persisted or wire DTO (`FileReadWindowRequest`, `AnchoredEditRequest`, `FoldedTurnSpan`, `StudioDiagnosticItem`, `TeamHandoffEnvelope`, `ToolApprovalRequest`, updated `StudioPreferencesPayload`) must be annotated with `[JsonSerializable(typeof(...))]` in `src/Glacier.Studio/Serialization/StudioJsonContext.cs`—zero reflection-based `JsonSerializer.Serialize<T>()` calls.
2. **Zero Warnings (`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`):** Verified against `src/Glacier.Studio/Glacier.Studio.csproj:9` with nullable reference types enabled.
3. **Zero Secrets Policy:** Every new file-read, compaction ledger, diagnostic output, and Strix context handoff path must pass both `GlacierAgentEngine.TryResolveWorkspacePath` + `ContainsSensitiveSecretTarget` (`GlacierAgentEngine.cs:2989, 5731`) and `StudioMemoryService.RedactSecrets` (`StudioMemoryService.cs:498`).
4. **Cancellation & Lock Hygiene:** No synchronous blocking I/O on the Blazor UI thread; all turn mutations serialize under `_turnLock`; every child process (`dotnet`, `git`) links to turn `CancellationToken` and terminates its entire process tree on timeout/cancel.

---

## 4. Sequenced Implementation Roadmap (`PR-1` through `PR-5`)

The PR sequence is ordered to de-risk foundational primitives first so later PRs compose cleanly without rework:

| PR | Scope & Upgrade | Dependencies | Risk Rating | Primary Files Touched | Automated Test Plan (`tests/Glacier.Studio.Tests/`) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **PR-1** | **Upgrade 1:** `StudioAnchoredEditService` + windowed `read_file` (`start_line`/`max_lines`/4-hex line hashes) + multi-hunk `edit_file` + atomic writes | None | **Low–Medium** (backward-compatible tool schemas; strict atomic fallback) | `Services/GlacierStudio/StudioAnchoredEditService.cs` *(new)*, `Services/GlacierAgentEngine.cs`, `Serialization/StudioJsonContext.cs` | Add `StudioAnchoredEditServiceTests.cs`: exact/whitespace/indent/anchor-hash matching, stale-revision atomic rejection, CRLF preservation, mismatch anchor snippet generation, secret-target blocking, windowed `read_file` pagination + dedup cache keying. |
| **PR-2** | **Upgrade 2:** `StudioContextCompactor` + reconciled local/cloud token budgets + prefix-stable `FoldedTurnSpan` checkpoints + non-destructive `/compact` + `recall_evicted_context` | PR-1 (smaller read windows reduce pressure) | **Medium** (must preserve KV prefix stability & `tool_calls`/`tool` pairing) | `Services/GlacierStudio/StudioContextCompactor.cs` *(new)*, `Services/GlacierAgentEngine.cs`, `Services/GlacierStudio/StudioMemoryService.cs`, `Services/GlacierStudioModels.cs`, `Components/Chat/ChatComposer.razor`, `Serialization/StudioJsonContext.cs` | Add `StudioContextCompactorTests.cs` + extend `StudioHarnessHardeningTests.cs`: verify local 32K hard cap never overflows, byte-identical KV prefix between checkpoints, tool outcomes preserved in `/compact`, secret redaction in `FoldedTurnSpan`, summarizer fallback on timeout/cancel, and MemEx `FoldDeepSubtrees` recall. |
| **PR-3** | **Upgrade 5:** `HarnessExecutionMode` (`Plan`/`Build`/`Review`) + `StudioApprovalPolicyService` + FIFO approval queue + colored `ToolApprovalBanner` & interactive `Plan→Build` card | PR-1 (`StructuredDiff` from anchored edits) | **Low–Medium** (UI + policy gate; zero impact on LLM wire format) | `Services/GlacierStudio/StudioApprovalPolicyService.cs` *(new)*, `Services/GlacierStudioState.cs`, `Services/GlacierAgentEngine.cs`, `Services/GlacierStudio/GlacierIntentRouter.cs`, `Components/Chat/ToolApprovalBanner.razor`, `Components/Chat/ChatComposer.razor`, `Components/Chat/MessageTurnCard.razor`, `Serialization/StudioJsonContext.cs` | Add `StudioApprovalPolicyTests.cs` + extend `GlacierStudioUiComponentTests.cs` & `StudioHarnessHardeningTests.cs`: bUnit tests for `Plan`/`Build`/`Review` mode pill, server-side tool rejection in `Plan` mode (including XML `<tool_call>` attempts), session-scoped edit grant NOT disabling `delete_file`/`run_command` and NOT persisting to `studio-prefs.json`, FIFO concurrent approvals, colored diff hunks, and `Plan→Build` transition button. |
| **PR-4** | **Upgrade 3:** `StudioDiagnosticsService` (Tier-0 `CSharpLexer`/JSON/XML fast checks, batched Tier-1 incremental `dotnet build`, structured `run_command` error extraction, graph stale-symbol pruning) | PR-1, PR-3 (safe build-tier classification) | **Medium** (process lifecycle, build latency & baseline diffing) | `Services/GlacierStudio/StudioDiagnosticsService.cs` *(new)*, `Services/GlacierAgentEngine.cs`, `Services/GlacierStudio/GlacierWorkspaceGraphService.cs`, `Services/GlacierStudio/GlacierIntentRouter.cs`, `Services/GlacierStudio/CSharpLexer.cs` | Add `StudioDiagnosticsServiceTests.cs`: Tier-0 unclosed-brace/invalid-JSON/XML detection (<5ms), batched post-turn Tier-1 build against a temp `.csproj` fixture verifying `CSxxxx` line:col extraction & baseline diff filtering, `ParseCommandDiagnostics` retaining middle errors despite 12K truncation, process-tree kill on cancellation, and graph stale-symbol removal. |
| **PR-5** | **Upgrade 4:** `StudioSubagentOrchestrator` + `TeamHandoffEnvelope` + async Graph/Semantic/WorkingMemory context bundler + lead-loop `Team N×` integration + `TrySaveArtifact` security hardening | PR-1, PR-2, PR-3, PR-4 | **Medium–High** (multi-node Strix SSE orchestration & concurrency) | `Services/GlacierStudio/StudioSubagentOrchestrator.cs` *(new)*, `Services/GlacierAgentEngine.cs`, `Services/GlacierStudioState.cs`, `Components/Drawer/AgentsTeamTab.razor`, `Serialization/StudioJsonContext.cs` | Add `StudioSubagentOrchestratorTests.cs` + extend `GlacierStudioLiveFleetSessionTests.cs`: mocked Strix SSE coordinator verifying parallel read-only subagents + `TeamHandoffEnvelope` injection into lead ReAct loop, diverse-model reviewer routing, secret redaction before wire transit, partial worker failure resilience, `team_dispatch` policy gating, and `TrySaveArtifact` secret-target rejection. |

---

## 5. Verification Gate for `v1.6.0` Release Sign-Off

Before bumping `<Version>` from `1.5.0` to `1.6.0` in `src/Glacier.Studio/Glacier.Studio.csproj`:
1. All existing unit, bUnit, and WebView E2E suites in `tests/Glacier.Studio.Tests/` pass with zero warnings (`dotnet test --verbosity minimal`).
2. All five new test fixtures (`PR-1` through `PR-5`) exercise real production code paths (real temp workspaces, real `StudioDiffService`/`StudioMemoryService`/`GlacierWorkspaceGraphService`, real loopback HTTP/SSE mocks, and real `dotnet build` diagnostics).
3. Run the unified 100-point `Glacier.Studio` Coding Harness Benchmark Suite (comparing `v1.5.0` tag vs `v1.6.0-rc1` across identical local 32K and 4-node Strix cluster configs) and verify net gain **>= +18 points** with **zero security or KV-prefix-cache regressions**.


---

## 6. Post-Benchmark Cross-Harness Synthesis Addendum (Shipped Architecture)

Following the comparative harness benchmark across `opencode`, `pi`, `omp`, and `hermes`, three cross-harness refinements were harvested directly alongside this RFC:

1. **TOCTOU Drift Prevention & Session Read-Cache Invalidation (`pi` synthesis + `Glacier.Studio` hardening):**
   - `StudioFileToolExecutor` and `GlacierAgentEngine` bind `read_file` deduplication keys to both session identity and canonical file state, invalidating entries cleanly on `/compact` (`InvalidateSessionReadCache`) and mutating paths (`write_file`, `edit_file`, `delete_file`, `TrySaveArtifact` via `InvalidateReadCacheForPath`).
   - File baseline comparisons (`StudioDiffService`) normalize leading UTF-8 BOM (`\uFEFF`) and CRLF/LF differences before cap truncation, preventing false-positive line-1 diff hunks and preserving original line endings under `ApplySurgicalTextEdit(..., replaceAll: true)`.
2. **Disjoint Ownership Contract for Parallel Subagent Edits (`omp` synthesis):**
   - Future PR-5 (`StudioSubagentOrchestrator`) complements `TeamHandoffEnvelope` with a strict `SubagentPatchProposal` contract declaring disjoint `OwnedPaths` per worker. Overlapping write claims are rejected before applying patches or merged deterministically via `ApplySurgicalTextEdit` under single-flight `_turnLock` serialization.
3. **First-Class Headless Non-Interactive Execution (`--headless` & `--json-events`):**
   - `Glacier.Cli` (`AgentCommandHandler` + `AgentJsonEventWriter`) and `Glacier.Studio` (`StudioHeadlessRunner` + `StudioHeadlessEventWriter` short-circuiting before `PhotinoBlazorAppBuilder` in `Program.Main`) expose native, zero-TTY, NativeAOT-compatible single-line NDJSON automation pipelines supporting `-p`/`--prompt`, `--prompt-file <path|->`, explicit `--stdin` (never implicitly blocking on redirected stdin), `--read-only`, `--auto-approve`, and `--timeout`.

---

## 7. Shipped Implementation Summary (Headless, Compaction & Reasoning Hardening)

The following capabilities from this RFC and follow-on harness diagnostics are implemented and verified (`406/406` unit tests, `0` warnings, `0` errors):

- **Headless Automation & Session Continuity:** `StudioHeadlessRunner` (`--headless`, `--json-events`, `--session-id`, `--team`, `--prefer-team`, `--no-team`, `--timeout`, `--max-turns` up to `250`, `--repetition-penalty` defaulting to `1.0`).
- **KV-Pinned Information-Theoretic Context Compactor (`StudioContextCompactor`):** Code-aware tokenization (`TokenizeCodeAware`), Okapi BM25 + `0.92^age` decay + Cosine MMR (`alpha = 0.75`) selection, `L{start}-L{end}` line-indexed archives in `.glacier/studio/archives/`, vendor directory exclusion, full active user prompt preservation, `131K`-tuned triggers (`48K` between-stage / `72K` mid-turn / `56K` prewarm), async `thinking=off` peer summary offload (`ResolveFastCompactorTarget`), and deterministic `<5ms` zero-wait handoffs.
- **Interleaved Multi-Stage Reasoning Preservation:** `GlacierAgentEngine.BuildMessagesPayload` pins the system prompt per turn and serializes `"reasoning_content"` across user turns for local/`RemoteCustom` models (`!isSynthesisTurn`), while `CompactSessionHistoryAsync` (`BoundPreservedTailThinking`) caps compacted tail thinking at `1,200` chars (`head 550 + tail 550`) to prevent both post-compaction bloat and `<think></think>` in-context collapse.
- **Windowed File Reads & Safety Guards (`StudioFileToolExecutor` / `GlacierAgentEngine`):** `read_file` supports 1-based `start_line`/`end_line` ranges bypassing whole-file dedup, raises `MaxReadPreviewChars` to `24,000` (with char/line count and range hints on truncation), raises `toolMaxChars` to `12,000` local / `24,000` remote, rejects no-op edits (`old_text == new_text`), enforces `HasRepeatingToolCycle` (`maxPeriod = 6`, `toolCycleNudgeCount < 2`) + `fileOscillationCount >= 3` + Phase-4 `HONESTY INVARIANT`, and steers shell metacharacter rejections toward `search_workspace` / `read_file`.
