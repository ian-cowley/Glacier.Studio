using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Glacier.Studio.Services;

/// <summary>
/// 2-tier lossless-archive context compactor for Glacier.Studio:
/// - Tier 0: Zero-LLM observation masking (<see cref="PruneStaleToolPayloads"/>) after archiving full transcript.
/// - Tier 1: Deterministic workspace/build/memory snapshot + tool-aware LLM engineering handoff.
/// </summary>
internal static class StudioContextCompactor
{
    public const string StrictHandoffSystemPrompt =
        """
        You are an expert engineering session compactor. Distill the provided conversation and tool-execution digest into a concise, high-signal technical handoff using ONLY facts directly observed in the digest. Never invent file paths, symbols, or test results.

        Use these exact 5 sections:
        1. Goal & Spec Checklist (Done vs Remaining)
        2. Key Interfaces, File Paths & Architectural Decisions
        3. Verified Passing Builds/Tests
        4. Failed Attempts & Blockers (DO NOT Repeat)
        5. Immediate Next Step
        """;

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", ".git", "node_modules", ".vs", ".glacier"
    };

    private static readonly HashSet<string> VendorExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "lib", "dist", "packages", "TestResults", "coverage"
    };

    private static readonly string[] BuildTestCommandMarkers =
    [
        "dotnet build", "dotnet test", "pytest", "npm test", "cmake"
    ];

    private static readonly string[] PayloadArgumentKeys =
    [
        "content", "old_text", "old_string", "new_text", "new_string"
    ];

    private static readonly HashSet<string> ExemptReadFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SPEC.md", "PROMPTS.md", "README.md"
    };

    private static readonly HashSet<string> FileToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "read_file", "write_file", "edit_file", "inspect_document"
    };

    private static readonly HashSet<string> CodeAndEnglishStopWords = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "but", "not", "you", "all", "can", "had", "her", "was", "one", "our", "out",
        "has", "his", "how", "its", "may", "new", "now", "old", "see", "way", "who", "did", "let", "put", "say",
        "she", "too", "use", "with", "from", "that", "this", "they", "have", "been", "will", "more", "when", "some",
        "them", "than", "then", "into", "only", "over", "such", "your", "also", "just", "like", "make", "very",
        "what", "were", "which", "there", "their", "would", "could", "should", "about", "after", "before", "where",
        "while", "public", "private", "internal", "protected", "static", "readonly", "sealed", "class", "struct",
        "record", "enum", "interface", "void", "var", "return", "using", "namespace", "async", "await", "true",
        "false", "null", "string", "int", "bool", "double", "float", "object", "else", "if", "foreach", "switch",
        "case", "break", "continue", "try", "catch", "finally", "throw", "override", "virtual", "abstract", "const",
        "in", "is", "as", "or", "to", "of", "on", "at", "by", "an", "be", "do", "go", "it", "no", "so", "up", "we",
        "he", "me", "my", "get", "set"
    };

    public static List<string> TokenizeCodeAware(string? text)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
            return tokens;

        var buf = new StringBuilder(32);
        int len = text.Length;

        void FlushToken()
        {
            if (buf.Length >= 2)
            {
                string tok = buf.ToString();
                if (!CodeAndEnglishStopWords.Contains(tok))
                {
                    tokens.Add(tok);
                }
            }
            buf.Clear();
        }

        for (int i = 0; i < len; i++)
        {
            char c = text[i];
            if (!char.IsAsciiLetterOrDigit(c))
            {
                FlushToken();
                continue;
            }

            if (buf.Length > 0 && char.IsAsciiLetterUpper(c))
            {
                char prev = text[i - 1];
                bool prevIsLowerOrDigit = char.IsAsciiLetterLower(prev) || char.IsAsciiDigit(prev);
                bool nextIsLower = i + 1 < len && char.IsAsciiLetterLower(text[i + 1]);
                if (prevIsLowerOrDigit || (char.IsAsciiLetterUpper(prev) && nextIsLower))
                {
                    FlushToken();
                }
            }

            buf.Append(char.ToLowerInvariant(c));
        }

        FlushToken();
        return tokens;
    }

    public static int EstimateHistoryChars(IReadOnlyList<ChatMessage>? messages)
    {
        if (messages == null || messages.Count == 0)
            return 0;

        long total = 0;
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            total += (m.Content?.Length ?? 0) + 64L;
            if (m.ToolCalls != null)
            {
                for (int j = 0; j < m.ToolCalls.Count; j++)
                {
                    total += m.ToolCalls[j].ArgumentsJson?.Length ?? 0;
                }
            }
        }

        return total > int.MaxValue ? int.MaxValue : (int)total;
    }

    public static int FindSafeTailStart(IReadOnlyList<ChatMessage>? messages, int keepTailMessages = 8)
    {
        if (messages == null || messages.Count == 0)
            return 0;
        if (keepTailMessages <= 0)
            return messages.Count;
        if (messages.Count <= keepTailMessages)
            return 0;

        int tailStart = messages.Count - keepTailMessages;
        while (tailStart > 0 && string.Equals(messages[tailStart].Role, "tool", StringComparison.OrdinalIgnoreCase))
        {
            tailStart--;
        }

        return tailStart;
    }

    public static string WriteTranscriptArchive(
        string workspaceRoot,
        string sessionId,
        IReadOnlyList<ChatMessage>? messages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        string safeSessionId = SanitizeSessionId(sessionId);
        string archivesDir = Path.Combine(workspaceRoot, ".glacier", "studio", "archives");
        Directory.CreateDirectory(archivesDir);

        int nextSeq = DetermineNextArchiveSequence(archivesDir, safeSessionId);
        string fileName = $"{safeSessionId}_compact_{nextSeq:D3}.md";
        string fullPath = Path.Combine(archivesDir, fileName);
        while (File.Exists(fullPath))
        {
            nextSeq++;
            fileName = $"{safeSessionId}_compact_{nextSeq:D3}.md";
            fullPath = Path.Combine(archivesDir, fileName);
        }

        var headerLines = new List<string>
        {
            "# Glacier Studio Session Transcript Archive",
            $"- **Session**: `{safeSessionId}`",
            $"- **Archived (UTC)**: `{DateTime.UtcNow:O}`",
            $"- **Messages**: {messages?.Count ?? 0}",
            ""
        };

        var messageBlocks = new List<(string TocSummary, List<string> Lines)>();
        if (messages != null)
        {
            for (int i = 0; i < messages.Count; i++)
            {
                var msg = messages[i];
                string role = string.IsNullOrWhiteSpace(msg.Role) ? "unknown" : msg.Role.Trim();
                var blockLines = new List<string>
                {
                    $"## [{i + 1}] {role.ToUpperInvariant()} ({msg.Timestamp:yyyy-MM-dd HH:mm:ss})"
                };

                string tocSummary;
                if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    var (cleanContent, inlineThought) = ExtractThinkingFromText(msg.Content ?? "");
                    string combinedThought = MergeThoughts(msg.ThinkingContent, inlineThought);
                    string redactedClean = !string.IsNullOrWhiteSpace(cleanContent)
                        ? StudioMemoryService.RedactSecrets(cleanContent, out _)
                        : "";

                    if (!string.IsNullOrWhiteSpace(redactedClean))
                    {
                        AppendNormalizedLines(blockLines, redactedClean);
                        blockLines.Add("");
                    }

                    if (!string.IsNullOrWhiteSpace(combinedThought))
                    {
                        blockLines.Add("<details><summary>Thinking</summary>");
                        blockLines.Add("");
                        AppendNormalizedLines(blockLines, StudioMemoryService.RedactSecrets(combinedThought, out _));
                        blockLines.Add("");
                        blockLines.Add("</details>");
                        blockLines.Add("");
                    }

                    var toolParts = new List<string>();
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        blockLines.Add("**Tool Calls:**");
                        foreach (var tc in msg.ToolCalls)
                        {
                            string safeArgs = StudioMemoryService.RedactSecrets(tc.ArgumentsJson ?? "{}", out _);
                            AppendNormalizedLines(blockLines, $"- `{tc.ToolName}` (id: `{tc.Id}`): `{safeArgs}`");
                            toolParts.Add($"{tc.ToolName}({CondenseToolCallTarget(tc)})");
                        }
                        blockLines.Add("");
                    }

                    string textPreview = CondenseSingleLine(redactedClean, 70);
                    string toolsPreview = toolParts.Count > 0 ? "tools: " + string.Join(", ", toolParts) : "";
                    tocSummary = !string.IsNullOrEmpty(textPreview) && !string.IsNullOrEmpty(toolsPreview)
                        ? $"{textPreview} | {toolsPreview}"
                        : (!string.IsNullOrEmpty(toolsPreview) ? toolsPreview : (string.IsNullOrEmpty(textPreview) ? "(empty)" : textPreview));
                }
                else if (string.Equals(role, "tool", StringComparison.OrdinalIgnoreCase))
                {
                    string status = msg.IsError ? "Error" : "Success";
                    string toolName = msg.ToolName ?? "tool";
                    string rawToolContent = msg.Content ?? "";
                    string redactedToolContent = StudioMemoryService.RedactSecrets(rawToolContent, out _);
                    blockLines.Add($"- **Tool**: `{toolName}` | **CallId**: `{msg.ToolCallId ?? ""}` | **Status**: {status}");
                    blockLines.Add("");
                    blockLines.Add("```text");
                    AppendNormalizedLines(blockLines, redactedToolContent);
                    blockLines.Add("```");
                    blockLines.Add("");

                    tocSummary = $"{toolName} ({status}, {rawToolContent.Length} chars)";
                }
                else
                {
                    string redactedBody = !string.IsNullOrWhiteSpace(msg.Content)
                        ? StudioMemoryService.RedactSecrets(msg.Content, out _)
                        : "";
                    if (!string.IsNullOrWhiteSpace(redactedBody))
                    {
                        AppendNormalizedLines(blockLines, redactedBody);
                        blockLines.Add("");
                    }
                    tocSummary = string.IsNullOrWhiteSpace(redactedBody) ? "(empty)" : CondenseSingleLine(redactedBody, 90);
                }

                tocSummary = CondenseSingleLine(StudioMemoryService.RedactSecrets(tocSummary, out _), 120);
                messageBlocks.Add(($"{role.ToUpperInvariant()} | {tocSummary}", blockLines));
            }
        }

        int tocLineCount = messageBlocks.Count > 0 ? messageBlocks.Count : 1;
        int baseOffset = headerLines.Count + 1 /* "## Archive Index" */ + tocLineCount + 1 /* blank line */;

        var allLines = new List<string>(baseOffset + messageBlocks.Sum(b => b.Lines.Count));
        allLines.AddRange(headerLines);
        allLines.Add("## Archive Index");

        if (messageBlocks.Count == 0)
        {
            allLines.Add("- *(no messages)*");
        }
        else
        {
            int runningLineOffset = 0;
            for (int i = 0; i < messageBlocks.Count; i++)
            {
                var (tocSummary, blockLines) = messageBlocks[i];
                int startLine = baseOffset + runningLineOffset + 1;
                int endLine = startLine + blockLines.Count - 1;
                allLines.Add($"- [{i + 1}] L{startLine}-L{endLine} | {tocSummary}");
                runningLineOffset += blockLines.Count;
            }
        }

        allLines.Add("");
        foreach (var (_, blockLines) in messageBlocks)
        {
            allLines.AddRange(blockLines);
        }

        File.WriteAllText(fullPath, string.Join('\n', allLines) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return $".glacier/studio/archives/{fileName}";
    }

    private static void AppendNormalizedLines(List<string> target, string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);
        string[] split = normalized.Split('\n');
        for (int i = 0; i < split.Length; i++)
        {
            target.Add(split[i]);
        }
    }

    private static string CondenseSingleLine(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";
        string single = Regex.Replace(text.Replace('\r', ' ').Replace('\n', ' ').Trim(), @"\s+", " ");
        return single.Length > maxChars ? single[..maxChars] + "..." : single;
    }

    public static bool HasPruneableToolPayloads(
        IReadOnlyList<ChatMessage>? messages,
        int keepTailMessages = 8,
        int minPayloadChars = 600)
        => EstimatePruneSavings(messages, keepTailMessages, minPayloadChars).PruneableCount > 0;

    internal static (int PruneableCount, int EstimatedCharsSaved) EstimatePruneSavings(
        IReadOnlyList<ChatMessage>? messages,
        int keepTailMessages = 8,
        int minPayloadChars = 600)
    {
        if (messages == null || messages.Count == 0)
            return (0, 0);

        return PruneOrEstimatePayloads(
            messages,
            mutableMessages: null,
            keepTailMessages,
            minPayloadChars,
            archiveRelPath: null);
    }

    public static int PruneStaleToolPayloads(
        IList<ChatMessage>? messages,
        int keepTailMessages = 8,
        int minPayloadChars = 600,
        string? archiveRelPath = null)
    {
        if (messages == null || messages.Count == 0)
            return 0;

        IReadOnlyList<ChatMessage> readOnlyView = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        return PruneOrEstimatePayloads(
            readOnlyView,
            mutableMessages: messages,
            keepTailMessages,
            minPayloadChars,
            archiveRelPath).PruneableCount;
    }

    private static (int PruneableCount, int EstimatedCharsSaved) PruneOrEstimatePayloads(
        IReadOnlyList<ChatMessage> readOnlyView,
        IList<ChatMessage>? mutableMessages,
        int keepTailMessages,
        int minPayloadChars,
        string? archiveRelPath)
    {
        int tailStart = FindSafeTailStart(readOnlyView, keepTailMessages);
        if (tailStart <= 0)
            return (0, 0);

        var toolCallsById = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);
        int pruneableCount = 0;
        int estimatedCharsSaved = 0;

        for (int i = 0; i < tailStart; i++)
        {
            var msg = mutableMessages != null ? mutableMessages[i] : readOnlyView[i];
            if (string.Equals(msg.Role, "tool", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(msg.Content) ||
                    msg.Content.Length < minPayloadChars ||
                    msg.Content.StartsWith("[Pruned earlier", StringComparison.Ordinal))
                {
                    continue;
                }

                AgentToolCallRecord? matchedToolCall = null;
                if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
                {
                    toolCallsById.TryGetValue(msg.ToolCallId, out matchedToolCall);
                }

                string effectiveToolName = !string.IsNullOrWhiteSpace(msg.ToolName)
                    ? msg.ToolName
                    : (matchedToolCall?.ToolName ?? "tool");

                if (IsExemptDocRead(effectiveToolName, matchedToolCall))
                {
                    continue;
                }

                string original = msg.Content;
                string stub = BuildPrunedToolPayloadStub(msg, effectiveToolName, original, archiveRelPath);
                pruneableCount++;
                estimatedCharsSaved += Math.Max(0, original.Length - stub.Length);
                if (mutableMessages != null)
                {
                    msg.Content = stub;
                }
            }
            else if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase) && msg.ToolCalls is { Count: > 0 })
            {
                for (int j = 0; j < msg.ToolCalls.Count; j++)
                {
                    var tc = msg.ToolCalls[j];
                    if (!string.IsNullOrWhiteSpace(tc.Id))
                    {
                        toolCallsById[tc.Id] = tc;
                    }

                    if (!IsPruneableFileMutationCall(tc, minPayloadChars))
                        continue;

                    string? prunedArgs = TryPruneMutationArgumentsJson(tc.ArgumentsJson);
                    if (prunedArgs != null)
                    {
                        pruneableCount++;
                        estimatedCharsSaved += Math.Max(0, tc.ArgumentsJson.Length - prunedArgs.Length);
                        if (mutableMessages != null)
                        {
                            tc.ArgumentsJson = prunedArgs;
                        }
                    }
                }
            }
        }

        return (pruneableCount, estimatedCharsSaved);
    }

    private static bool IsExemptDocRead(string effectiveToolName, AgentToolCallRecord? matchedToolCall)
    {
        if (!string.Equals(effectiveToolName, "read_file", StringComparison.OrdinalIgnoreCase) || matchedToolCall == null)
            return false;

        string? path = TryExtractToolCallPath(matchedToolCall.ArgumentsJson);
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string normalized = path.Trim().TrimEnd('/', '\\').Replace('\\', '/');
        string fileName = Path.GetFileName(normalized);
        return !string.IsNullOrEmpty(fileName) && ExemptReadFileNames.Contains(fileName);
    }

    private static string? TryExtractToolCallPath(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return null;

        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("path", out var pathProp) &&
                pathProp.ValueKind == JsonValueKind.String)
            {
                return pathProp.GetString();
            }
        }
        catch
        {
        }

        return null;
    }

    private static string BuildPrunedToolPayloadStub(
        ChatMessage msg,
        string effectiveToolName,
        string original,
        string? archiveRelPath)
    {
        if (FileToolNames.Contains(effectiveToolName))
        {
            return $"[Pruned earlier {effectiveToolName} ({original.Length} chars) — current file is on disk; use read_file(path, start_line, end_line) if needed]";
        }

        bool isFailure = msg.IsError ||
            original.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
            HasNonZeroExitCode(original);
        string status = isFailure ? "Failed" : "Success";
        string? firstErrorLine = ExtractFirstErrorLine(original);
        int lineCount = CountLines(original);

        var stub = new StringBuilder(256);
        stub.Append($"[Pruned earlier tool payload] Tool: `{effectiveToolName}` | Status: {status} | Original: {original.Length} chars, {lineCount} lines");
        if (!string.IsNullOrEmpty(firstErrorLine))
        {
            stub.AppendLine();
            stub.Append($"First error: {firstErrorLine}");
        }
        stub.AppendLine();
        stub.Append("File is on disk — use read_file(path, start_line, end_line)");
        if (!string.IsNullOrWhiteSpace(archiveRelPath))
        {
            stub.Append($" or inspect archive '{archiveRelPath}'");
        }
        stub.Append('.');
        return stub.ToString();
    }

    public static string ExtractActiveUserPrompt(IReadOnlyList<ChatMessage>? messages, int maxChars = 4_000)
    {
        if (messages == null || messages.Count == 0 || maxChars <= 0)
            return "";

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            if (!string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(m.Content))
                continue;

            string unwrapped = UnwrapCompactionUserMessage(m.Content);
            if (string.IsNullOrWhiteSpace(unwrapped))
                continue;

            string clean = StudioMemoryService.RedactSecrets(unwrapped.Trim(), out _);
            return clean.Length > maxChars ? clean[..maxChars] + "\n... [active prompt truncated at 4000 chars]" : clean;
        }

        return "";
    }

    private static string ExtractFirstUserPrompt(IReadOnlyList<ChatMessage>? messages)
    {
        if (messages == null || messages.Count == 0)
            return "";

        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (!string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(m.Content))
                continue;

            string unwrapped = UnwrapCompactionUserMessage(m.Content);
            if (!string.IsNullOrWhiteSpace(unwrapped))
                return StudioMemoryService.RedactSecrets(unwrapped.Trim(), out _);
        }

        return "";
    }

    private static string UnwrapCompactionUserMessage(string content)
    {
        string trimmed = content.Trim();
        const string header = "## Active User Request";
        if (trimmed.StartsWith(header, StringComparison.Ordinal))
        {
            string afterHeader = trimmed[header.Length..].TrimStart('\r', '\n');
            int markerIdx = afterHeader.IndexOf("\n### 🗜️ Conversation History Compacted", StringComparison.Ordinal);
            if (markerIdx < 0)
            {
                markerIdx = afterHeader.IndexOf("\r\n### 🗜️ Conversation History Compacted", StringComparison.Ordinal);
            }
            return markerIdx >= 0 ? afterHeader[..markerIdx].Trim() : afterHeader.Trim();
        }

        if (trimmed.StartsWith("### 🗜️ Conversation History Compacted", StringComparison.Ordinal))
            return "";

        return trimmed;
    }

    public static string BuildDeterministicGroundTruthSnapshot(
        string workspaceRoot,
        StudioSession session,
        IReadOnlyList<ChatMessage> messages,
        string? archiveRelPath,
        string? graphSummary = null,
        bool includeActiveUserPrompt = true)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine("### 📌 Deterministic Ground-Truth Snapshot");

        string firstGoal = ExtractFirstUserPrompt(messages);
        string latestGoal = ExtractActiveUserPrompt(messages, maxChars: 4_000);
        if (!string.IsNullOrWhiteSpace(latestGoal))
        {
            bool hasDistinctOriginal = !string.IsNullOrWhiteSpace(firstGoal) &&
                !string.Equals(firstGoal, latestGoal, StringComparison.Ordinal);
            if (hasDistinctOriginal)
            {
                string origSummary = firstGoal.Length > 360 ? firstGoal[..360] + "..." : firstGoal;
                sb.AppendLine($"- **Original Goal**: {origSummary.Replace("\r", " ").Replace("\n", " ")}");
            }

            if (includeActiveUserPrompt)
            {
                sb.AppendLine(hasDistinctOriginal
                    ? "- **Active User Prompt**:"
                    : "- **Original Goal (Active User Prompt)**:");
                sb.AppendLine(latestGoal);
            }
        }

        if (!string.IsNullOrWhiteSpace(archiveRelPath))
        {
            sb.AppendLine($"- **Lossless Transcript Archive**: `{archiveRelPath}`");
        }

        sb.AppendLine("- **Ground-Truth Rule**: Treat current files on disk as authoritative using `read_file(path, start_line, end_line)`." +
            (!string.IsNullOrWhiteSpace(archiveRelPath)
                ? $" Consult `{archiveRelPath}` via `read_file(path, start_line, end_line)` (see `## Archive Index` for exact `L{{start}}-L{{end}}` line ranges) if an earlier conversation detail is needed."
                : ""));

        var (diskFiles, totalFound, skippedVendorDirs) = CollectWorkspaceFilesBounded(workspaceRoot, maxFiles: 80);
        if (diskFiles.Count > 0 || skippedVendorDirs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"#### Workspace Files on Disk ({(totalFound > diskFiles.Count ? $"first {diskFiles.Count} of {totalFound}" : diskFiles.Count.ToString())} paths)");
            if (diskFiles.Count > 0)
            {
                sb.AppendLine("```text");
                foreach (string rel in diskFiles)
                {
                    sb.AppendLine(rel);
                }
                sb.AppendLine("```");
            }
            if (skippedVendorDirs.Count > 0)
            {
                skippedVendorDirs.Sort(StringComparer.OrdinalIgnoreCase);
                const int maxShown = 6;
                string shown = string.Join(", ", skippedVendorDirs.Take(maxShown).Select(static d => $"`{d}`"));
                string more = skippedVendorDirs.Count > maxShown ? $" (+{skippedVendorDirs.Count - maxShown} more)" : "";
                sb.AppendLine($"- *Skipped vendor/artifact folders: {shown}{more}.*");
            }
        }

        if (!string.IsNullOrWhiteSpace(graphSummary))
        {
            string safeGraph = StudioMemoryService.RedactSecrets(graphSummary.Trim(), out _);
            if (safeGraph.Length > 1200)
            {
                safeGraph = safeGraph[..1200] + "\n... [graph truncated] ...";
            }
            sb.AppendLine();
            sb.AppendLine("#### Workspace Knowledge Graph");
            sb.AppendLine(safeGraph);
        }

        string memorySummary = session?.WorkingMemory.FormatPromptSummary() ?? "";
        if (!string.IsNullOrWhiteSpace(memorySummary))
        {
            sb.AppendLine();
            sb.AppendLine(memorySummary);
        }

        var protectedSpecs = CollectProtectedSpecExcerpts(messages);
        if (protectedSpecs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("#### Protected Specification & Reference Excerpts");
            int specCharsRemaining = 1400;
            foreach (var (specPath, specContent) in protectedSpecs)
            {
                if (specCharsRemaining <= 120)
                    break;
                string trimmed = specContent.Length > specCharsRemaining
                    ? specContent[..specCharsRemaining] + "\n... [spec excerpt truncated; read file on disk for full text]"
                    : specContent;
                specCharsRemaining -= trimmed.Length;
                sb.AppendLine($"- **`{specPath}`**:");
                sb.AppendLine("```markdown");
                sb.AppendLine(trimmed);
                sb.AppendLine("```");
            }
        }

        var latestBuildTest = FindLatestBuildOrTestSummary(messages);
        if (latestBuildTest != null)
        {
            sb.AppendLine();
            sb.AppendLine("#### Most Recent Build/Test Command");
            sb.AppendLine($"- **Command**: `{latestBuildTest.Value.Command}`");
            sb.AppendLine($"- **Exit Status**: {latestBuildTest.Value.ExitStatus}");
            if (!string.IsNullOrWhiteSpace(latestBuildTest.Value.SummaryLine) &&
                !latestBuildTest.Value.ErrorLines.Contains(latestBuildTest.Value.SummaryLine, StringComparer.Ordinal))
            {
                sb.AppendLine($"- **Summary**: `{latestBuildTest.Value.SummaryLine}`");
            }
            if (latestBuildTest.Value.ErrorLines.Count > 0)
            {
                sb.AppendLine("- **Compiler/Test Errors**:");
                sb.AppendLine("```text");
                foreach (string errLine in latestBuildTest.Value.ErrorLines)
                {
                    sb.AppendLine(errLine);
                }
                sb.AppendLine("```");
            }

            if (latestBuildTest.Value.ExitStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase))
            {
                var recentMutated = ExtractRecentMutatedPaths(messages, maxPaths: 6);
                sb.AppendLine();
                sb.AppendLine("#### Pinned Debug State Ledger");
                if (recentMutated.Count > 0)
                {
                    sb.AppendLine($"- **Recently Modified Files**: `{string.Join("`, `", recentMutated)}`");
                }
                else
                {
                    sb.AppendLine("- **Recently Modified Files**: `(none recorded in active window)`");
                }
                sb.AppendLine("- **Recovery Directive**: Read full method bodies and return/initializer statements in the failing/modified files using `read_file(path, start_line, end_line)` BEFORE running further test commands.");
            }
        }

        var failedAttempts = ExtractFailedAttemptsLedger(messages);
        if (failedAttempts.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("#### Deduplicated Failed-Attempts Ledger (DO NOT Repeat)");
            foreach (var attempt in failedAttempts)
            {
                string filesPart = attempt.EditedPaths.Count > 0
                    ? $" | Edited: `{string.Join("`, `", attempt.EditedPaths)}`"
                    : "";
                string errPart = attempt.ErrorLines.Count > 0
                    ? $" | Error: `{string.Join(" ; ", attempt.ErrorLines)}`"
                    : "";
                sb.AppendLine($"- `{attempt.Command}` -> {attempt.ExitStatus}{filesPart}{errPart}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    public static string BuildActiveQueryText(IReadOnlyList<ChatMessage>? messages, int tailStart)
    {
        if (messages == null || messages.Count == 0)
            return "";

        var sb = new StringBuilder(512);
        string latestUser = ExtractActiveUserPrompt(messages, maxChars: 600);
        if (!string.IsNullOrWhiteSpace(latestUser))
        {
            sb.AppendLine(latestUser);
        }

        int safeTail = Math.Clamp(tailStart, 0, messages.Count);
        for (int i = safeTail; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in m.ToolCalls)
                {
                    sb.Append(' ').Append(CondenseToolCallTarget(tc));
                }
            }
            if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.Content))
            {
                string? errLine = ExtractFirstErrorLine(m.Content);
                if (!string.IsNullOrEmpty(errLine))
                {
                    sb.Append(' ').Append(StudioMemoryService.RedactSecrets(errLine, out _));
                }
            }
        }

        var latestBuild = FindLatestBuildOrTestSummary(messages);
        if (latestBuild != null)
        {
            sb.Append(' ').Append(latestBuild.Value.Command);
            foreach (string err in latestBuild.Value.ErrorLines)
            {
                sb.Append(' ').Append(err);
            }
        }

        return sb.ToString().Trim();
    }

    public static string SelectHighInformationDigest(
        IReadOnlyList<ChatMessage>? olderMessages,
        string? activeQueryText,
        int maxDigestChars = 14_000)
    {
        if (olderMessages == null || olderMessages.Count == 0 || maxDigestChars <= 0)
            return "";

        int totalCount = olderMessages.Count;
        var toolCallsById = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);
        for (int i = 0; i < totalCount; i++)
        {
            var msg = olderMessages[i];
            if (msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(tc.Id))
                    {
                        toolCallsById[tc.Id] = tc;
                    }
                }
            }
        }

        // Detect file paths whose earlier read_file / write_file dumps were superseded by later reads/writes/edits
        var latestFileMutationIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < totalCount; i++)
        {
            var msg = olderMessages[i];
            if (msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    if (FileToolNames.Contains(tc.ToolName))
                    {
                        string? p = TryExtractToolCallPath(tc.ArgumentsJson);
                        if (!string.IsNullOrWhiteSpace(p))
                        {
                            latestFileMutationIndex[p.Trim().Replace('\\', '/')] = i;
                        }
                    }
                }
            }
        }

        var candidates = new List<DigestCandidate>(totalCount);
        var docFreq = new Dictionary<string, int>(StringComparer.Ordinal);
        long totalDocLen = 0;

        for (int i = 0; i < totalCount; i++)
        {
            var msg = olderMessages[i];
            AgentToolCallRecord? matchedCall = null;
            if (!string.IsNullOrWhiteSpace(msg.ToolCallId))
            {
                toolCallsById.TryGetValue(msg.ToolCallId, out matchedCall);
            }

            string effectiveToolName = !string.IsNullOrWhiteSpace(msg.ToolName)
                ? msg.ToolName
                : (matchedCall?.ToolName ?? "");
            bool isExemptDoc = IsExemptDocRead(effectiveToolName, matchedCall);

            string snippet = FormatDigestEntryForKnapsack(msg, effectiveToolName, matchedCall, isExemptDoc);
            if (string.IsNullOrWhiteSpace(snippet))
                continue;

            var tokens = TokenizeCodeAware(snippet);
            var tf = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string tok in tokens)
            {
                tf[tok] = tf.TryGetValue(tok, out int count) ? count + 1 : 1;
            }
            foreach (string distinctTok in tf.Keys)
            {
                docFreq[distinctTok] = docFreq.TryGetValue(distinctTok, out int df) ? df + 1 : 1;
            }

            double utility = ComputeStructuralUtility(msg, effectiveToolName, matchedCall, isExemptDoc, i, latestFileMutationIndex);
            double decay = Math.Pow(0.92, (totalCount - 1) - i);
            totalDocLen += Math.Max(1, tokens.Count);

            candidates.Add(new DigestCandidate
            {
                MessageIndex = i,
                Snippet = snippet,
                TermFreq = tf,
                DocLength = Math.Max(1, tokens.Count),
                Utility = utility,
                Decay = decay
            });
        }

        if (candidates.Count == 0)
            return "";

        int docCount = candidates.Count;
        double avgDocLen = Math.Max(1.0, (double)totalDocLen / docCount);
        var queryTokens = TokenizeCodeAware(activeQueryText).Distinct(StringComparer.Ordinal).ToList();

        const double k1 = 1.5;
        const double b = 0.75;
        const double alpha = 0.75;

        double ComputeIdf(string term)
        {
            int df = docFreq.TryGetValue(term, out int count) ? count : 0;
            return Math.Max(0.0, Math.Log(((docCount - df + 0.5) / (df + 0.5)) + 1.0));
        }

        double maxBm25 = 0.0;
        double maxUtilDecay = 0.0;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            double bm25 = 0.0;
            foreach (string q in queryTokens)
            {
                if (c.TermFreq.TryGetValue(q, out int qtf) && qtf > 0)
                {
                    double idf = ComputeIdf(q);
                    double denom = qtf + k1 * (1.0 - b + b * (c.DocLength / avgDocLen));
                    bm25 += idf * ((qtf * (k1 + 1.0)) / denom);
                }
            }
            c.Bm25 = bm25;
            if (bm25 > maxBm25) maxBm25 = bm25;

            double utilDecay = c.Utility * c.Decay;
            if (utilDecay > maxUtilDecay) maxUtilDecay = utilDecay;

            // Build L2-normalized sparse TF-IDF vector for cosine MMR similarity
            var vec = new Dictionary<string, double>(c.TermFreq.Count, StringComparer.Ordinal);
            double normSq = 0.0;
            foreach (var kvp in c.TermFreq)
            {
                double idf = ComputeIdf(kvp.Key);
                double w = (1.0 + Math.Log(kvp.Value)) * idf;
                if (w > 0.0)
                {
                    vec[kvp.Key] = w;
                    normSq += w * w;
                }
            }
            if (normSq > 0.0)
            {
                double invNorm = 1.0 / Math.Sqrt(normSq);
                foreach (string key in vec.Keys.ToArray())
                {
                    vec[key] *= invNorm;
                }
            }
            c.TfIdfVector = vec;
        }

        double maxRawCombined = 0.0;
        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            double bm25Norm = maxBm25 > 0.0 ? c.Bm25 / maxBm25 : 0.0;
            double utilNorm = maxUtilDecay > 0.0 ? (c.Utility * c.Decay) / maxUtilDecay : 0.0;
            double rawCombined = (queryTokens.Count > 0 && maxBm25 > 0.0)
                ? (0.45 * bm25Norm) + (0.55 * utilNorm)
                : utilNorm;
            c.NormRelevance = rawCombined;
            if (rawCombined > maxRawCombined) maxRawCombined = rawCombined;
        }
        if (maxRawCombined > 0.0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                candidates[i].NormRelevance /= maxRawCombined;
            }
        }

        var selected = new List<DigestCandidate>();
        var isSelected = new bool[candidates.Count];
        var maxSimToSelected = new double[candidates.Count];
        int usedChars = 0;

        while (true)
        {
            int bestIdx = -1;
            double bestDensity = double.NegativeInfinity;

            for (int i = 0; i < candidates.Count; i++)
            {
                if (isSelected[i])
                    continue;

                var c = candidates[i];
                int needed = c.Snippet.Length + (selected.Count > 0 ? 1 : 0);
                if (usedChars + needed > maxDigestChars)
                    continue;

                // Filter near-exact duplicate spam once one representative is already selected
                if (selected.Count > 0 && maxSimToSelected[i] >= 0.95)
                    continue;

                double mmr = alpha * c.NormRelevance - (1.0 - alpha) * (selected.Count > 0 ? maxSimToSelected[i] : 0.0);
                double density = mmr / Math.Max(80.0, Math.Pow(c.Snippet.Length, 0.6));

                if (density > bestDensity)
                {
                    bestDensity = density;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0)
            {
                if (selected.Count == 0 && maxDigestChars > 64)
                {
                    var top = candidates.OrderByDescending(static c => c.NormRelevance).First();
                    int limit = Math.Min(top.Snippet.Length, maxDigestChars);
                    selected.Add(new DigestCandidate
                    {
                        MessageIndex = top.MessageIndex,
                        Snippet = top.Snippet[..limit]
                    });
                }
                break;
            }

            isSelected[bestIdx] = true;
            var picked = candidates[bestIdx];
            selected.Add(picked);
            usedChars += picked.Snippet.Length + (selected.Count > 1 ? 1 : 0);

            for (int i = 0; i < candidates.Count; i++)
            {
                if (isSelected[i])
                    continue;
                double sim = ComputeCosineSimilarity(candidates[i].TfIdfVector, picked.TfIdfVector);
                if (sim > maxSimToSelected[i])
                {
                    maxSimToSelected[i] = sim;
                }
            }
        }

        selected.Sort(static (a, b) => a.MessageIndex.CompareTo(b.MessageIndex));
        return string.Join('\n', selected.Select(static c => c.Snippet));
    }

    public static string BuildFastDeterministicHandoff(
        string workspaceRoot,
        StudioSession session,
        IReadOnlyList<ChatMessage> allMessages,
        int tailStart,
        string activeQueryText,
        string? archiveRelPath,
        string? graphSummary = null,
        bool includeActiveUserPrompt = true,
        int reservedPrefixChars = 0)
    {
        var messages = allMessages ?? Array.Empty<ChatMessage>();
        int safeTailStart = Math.Clamp(tailStart, 0, messages.Count);
        var olderMessages = safeTailStart > 0
            ? messages.Take(safeTailStart).ToList()
            : new List<ChatMessage>();

        string groundTruth = BuildDeterministicGroundTruthSnapshot(
            workspaceRoot,
            session,
            messages,
            archiveRelPath,
            graphSummary,
            includeActiveUserPrompt);

        int remainingTarget = Math.Max(0, 10_500 - Math.Max(0, reservedPrefixChars) - groundTruth.Length);
        int digestBudget = Math.Clamp(remainingTarget, 1_500, 6_000);
        string digest = SelectHighInformationDigest(
            olderMessages.Count > 0 ? olderMessages : messages,
            activeQueryText,
            digestBudget);

        var sb = new StringBuilder(12_000);
        sb.AppendLine("### 🗜️ Conversation History Compacted");
        sb.AppendLine("*Older context was archived losslessly to disk and compressed while preserving the active tail.*");
        sb.AppendLine();
        sb.AppendLine(groundTruth);

        if (!string.IsNullOrWhiteSpace(digest))
        {
            sb.AppendLine();
            sb.AppendLine("#### High-Information Context Digest (BM25 + MMR)");
            sb.AppendLine(digest);
        }

        sb.AppendLine();
        sb.AppendLine("*(LLM summarizer unavailable — deterministic ground-truth snapshot and full archive above are authoritative.)*");
        return sb.ToString().TrimEnd();
    }

    public static string BuildToolAwareDigestForSummarizer(
        IReadOnlyList<ChatMessage>? olderMessages,
        int maxDigestChars = 32_000)
    {
        if (olderMessages == null || olderMessages.Count == 0 || maxDigestChars <= 0)
            return "";

        var sb = new StringBuilder(Math.Min(maxDigestChars, 8192));
        for (int i = 0; i < olderMessages.Count; i++)
        {
            var msg = olderMessages[i];
            string entry = FormatDigestEntry(msg);
            if (string.IsNullOrWhiteSpace(entry))
                continue;

            if (sb.Length + entry.Length + 2 > maxDigestChars)
            {
                int remaining = maxDigestChars - sb.Length - 64;
                if (remaining > 120)
                {
                    sb.AppendLine(entry[..remaining]);
                }
                sb.AppendLine("... [digest truncated to fit summarizer budget] ...");
                break;
            }

            sb.AppendLine(entry);
        }

        return sb.ToString().TrimEnd();
    }

    private sealed class DigestCandidate
    {
        public int MessageIndex { get; init; }
        public string Snippet { get; init; } = "";
        public Dictionary<string, int> TermFreq { get; init; } = new(StringComparer.Ordinal);
        public int DocLength { get; init; }
        public double Utility { get; init; }
        public double Decay { get; init; }
        public double Bm25 { get; set; }
        public double NormRelevance { get; set; }
        public Dictionary<string, double> TfIdfVector { get; set; } = new(StringComparer.Ordinal);
    }

    private static double ComputeCosineSimilarity(
        Dictionary<string, double> a,
        Dictionary<string, double> b)
    {
        if (a.Count == 0 || b.Count == 0)
            return 0.0;

        if (a.Count > b.Count)
            (a, b) = (b, a);

        double dot = 0.0;
        foreach (var kvp in a)
        {
            if (b.TryGetValue(kvp.Key, out double bv))
            {
                dot += kvp.Value * bv;
            }
        }
        return dot;
    }

    private static string FormatDigestEntryForKnapsack(
        ChatMessage msg,
        string effectiveToolName,
        AgentToolCallRecord? matchedCall,
        bool isExemptDoc)
    {
        string role = (msg.Role ?? "").Trim().ToLowerInvariant();
        if (role == "tool")
        {
            string raw = StudioMemoryService.RedactSecrets((msg.Content ?? "").Trim(), out _);
            bool failed = msg.IsError || raw.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || HasNonZeroExitCode(raw);
            string status = failed ? "FAIL" : "OK";
            string? pathArg = matchedCall != null ? TryExtractToolCallPath(matchedCall.ArgumentsJson) : null;
            string label = !string.IsNullOrWhiteSpace(pathArg)
                ? $"{(string.IsNullOrWhiteSpace(effectiveToolName) ? "tool" : effectiveToolName)}|{pathArg}|{status}"
                : $"{(string.IsNullOrWhiteSpace(effectiveToolName) ? "tool" : effectiveToolName)}|{status}";

            if (isExemptDoc)
            {
                string docBody = raw.Length > 2000 ? raw[..2000] + "\n... [spec truncated]" : raw;
                return $"ToolResult[{label}]: {docBody}";
            }

            if (failed)
            {
                if (raw.Length <= 550)
                {
                    return $"ToolResult[{label}]: {raw}";
                }
                var (summaryLine, errLines) = ExtractBuildTestDetails(raw);
                if (errLines.Count > 0)
                {
                    var parts = new List<string>(1 + errLines.Count);
                    if (!string.IsNullOrWhiteSpace(summaryLine) && !errLines.Contains(summaryLine, StringComparer.Ordinal))
                    {
                        parts.Add(summaryLine);
                    }
                    parts.AddRange(errLines);
                    string combined = string.Join('\n', parts);
                    return $"ToolResult[{label}]: {(combined.Length > 1000 ? combined[..1000] : combined)}";
                }
            }

            string condensed = CondenseHeadTail(raw, headChars: 360, tailChars: 240);
            return $"ToolResult[{label}]: {condensed}";
        }

        return FormatDigestEntry(msg);
    }

    private static double ComputeStructuralUtility(
        ChatMessage msg,
        string effectiveToolName,
        AgentToolCallRecord? matchedCall,
        bool isExemptDoc,
        int msgIndex,
        Dictionary<string, int> latestFileMutationIndex)
    {
        string role = (msg.Role ?? "").Trim().ToLowerInvariant();
        if (role == "user")
            return 10.0;

        if (isExemptDoc && role == "tool")
            return 10.0;

        string content = msg.Content ?? "";
        if (role == "tool")
        {
            bool isFailure = msg.IsError ||
                content.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                HasNonZeroExitCode(content) ||
                content.Contains("error CS", StringComparison.OrdinalIgnoreCase) ||
                content.Contains("Failed!", StringComparison.OrdinalIgnoreCase);
            if (isFailure)
                return 4.0;

            if (string.Equals(effectiveToolName, "run_command", StringComparison.OrdinalIgnoreCase) &&
                (content.Contains("Build succeeded.", StringComparison.OrdinalIgnoreCase) ||
                 content.Contains("Passed!", StringComparison.OrdinalIgnoreCase) ||
                 content.Contains("Exit Code: 0", StringComparison.OrdinalIgnoreCase)))
            {
                return 3.5;
            }

            if (string.Equals(effectiveToolName, "read_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(effectiveToolName, "write_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(effectiveToolName, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(effectiveToolName, "inspect_document", StringComparison.OrdinalIgnoreCase))
            {
                string? path = matchedCall != null ? TryExtractToolCallPath(matchedCall.ArgumentsJson) : null;
                if (!string.IsNullOrWhiteSpace(path) &&
                    latestFileMutationIndex.TryGetValue(path.Trim().Replace('\\', '/'), out int latestIdx) &&
                    latestIdx > msgIndex)
                {
                    return 0.2;
                }
                if (content.Length >= 400)
                    return 0.2;
            }

            return 1.0;
        }

        if (role == "assistant")
        {
            if (msg.ToolCalls is { Count: > 0 })
            {
                if (msg.ToolCalls.Any(static tc => !tc.IsSuccess && !string.IsNullOrEmpty(tc.ResultOutput)))
                    return 4.0;

                bool onlyRawFileDumpCalls = msg.ToolCalls.All(static tc =>
                    string.Equals(tc.ToolName, "write_file", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tc.ToolName, "read_file", StringComparison.OrdinalIgnoreCase));
                if (onlyRawFileDumpCalls && string.IsNullOrWhiteSpace(content))
                    return 0.2;

                return 1.5;
            }

            var (clean, _) = ExtractThinkingFromText(content);
            if (clean.Length >= 30)
                return 3.5;

            return 1.0;
        }

        return 1.0;
    }

    private static List<(string Path, string Content)> CollectProtectedSpecExcerpts(IReadOnlyList<ChatMessage>? messages)
    {
        var specs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (messages == null || messages.Count == 0)
            return new List<(string, string)>();

        var toolCallsById = new Dictionary<string, AgentToolCallRecord>(StringComparer.Ordinal);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in m.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(tc.Id))
                    {
                        toolCallsById[tc.Id] = tc;
                    }
                }
            }

            if (!string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(m.Content))
                continue;

            AgentToolCallRecord? matchedCall = null;
            if (!string.IsNullOrWhiteSpace(m.ToolCallId))
            {
                toolCallsById.TryGetValue(m.ToolCallId, out matchedCall);
            }

            string effectiveToolName = !string.IsNullOrWhiteSpace(m.ToolName)
                ? m.ToolName
                : (matchedCall?.ToolName ?? "");
            if (!IsExemptDocRead(effectiveToolName, matchedCall))
                continue;

            string body = m.Content.Trim();
            if (body.StartsWith("[Already in context]", StringComparison.OrdinalIgnoreCase) ||
                body.StartsWith("[Pruned earlier", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? path = TryExtractToolCallPath(matchedCall?.ArgumentsJson);
            if (!string.IsNullOrWhiteSpace(path))
            {
                specs[path.Trim().Replace('\\', '/')] = StudioMemoryService.RedactSecrets(body, out _);
            }
        }

        return specs.Select(static kvp => (kvp.Key, kvp.Value)).ToList();
    }

    private readonly record struct FailedAttemptEntry(
        string Command,
        string ExitStatus,
        List<string> EditedPaths,
        List<string> ErrorLines);

    private static List<FailedAttemptEntry> ExtractFailedAttemptsLedger(IReadOnlyList<ChatMessage>? messages)
    {
        var ledger = new List<FailedAttemptEntry>();
        if (messages == null || messages.Count == 0)
            return ledger;

        var toolResultByCallId = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(m.ToolCallId))
            {
                toolResultByCallId[m.ToolCallId] = m;
            }
        }

        var recentEditedPaths = new List<string>();
        var seenAttemptKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (!string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) || m.ToolCalls is not { Count: > 0 })
                continue;

            for (int j = 0; j < m.ToolCalls.Count; j++)
            {
                var tc = m.ToolCalls[j];
                if (string.Equals(tc.ToolName, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(tc.ToolName, "write_file", StringComparison.OrdinalIgnoreCase))
                {
                    string? path = TryExtractToolCallPath(tc.ArgumentsJson);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        string normalized = StudioMemoryService.RedactSecrets(path.Trim().Replace('\\', '/'), out _);
                        if (!recentEditedPaths.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                        {
                            recentEditedPaths.Add(normalized);
                            if (recentEditedPaths.Count > 5)
                            {
                                recentEditedPaths.RemoveAt(0);
                            }
                        }
                    }
                    continue;
                }

                if (!string.Equals(tc.ToolName, "run_command", StringComparison.OrdinalIgnoreCase))
                    continue;

                string cmd = ExtractCommandString(tc.ArgumentsJson);
                if (string.IsNullOrWhiteSpace(cmd))
                    continue;

                toolResultByCallId.TryGetValue(tc.Id, out var toolMsg);
                string output = !string.IsNullOrWhiteSpace(tc.ResultOutput)
                    ? tc.ResultOutput
                    : (toolMsg?.Content ?? "");

                bool isFailure = !tc.IsSuccess ||
                    (toolMsg?.IsError == true) ||
                    HasNonZeroExitCode(output) ||
                    output.Contains("error CS", StringComparison.OrdinalIgnoreCase) ||
                    output.Contains("Failed!", StringComparison.OrdinalIgnoreCase);

                if (!isFailure)
                {
                    recentEditedPaths.Clear();
                    continue;
                }

                string safeCmd = StudioMemoryService.RedactSecrets(cmd.Trim(), out _);
                string exitStatus = ExtractExitStatus(output, isFailure: true);
                var (summaryLine, extractedErrs) = ExtractBuildTestDetails(output);
                var errorLines = extractedErrs
                    .Take(2)
                    .Select(static l => StudioMemoryService.RedactSecrets(l, out _))
                    .ToList();
                if (errorLines.Count == 0 && !string.IsNullOrWhiteSpace(summaryLine))
                {
                    errorLines.Add(StudioMemoryService.RedactSecrets(summaryLine, out _));
                }

                string dedupKey = $"{safeCmd}|{string.Join(',', recentEditedPaths)}|{errorLines.FirstOrDefault() ?? exitStatus}";
                if (seenAttemptKeys.Add(dedupKey))
                {
                    ledger.Add(new FailedAttemptEntry(
                        safeCmd,
                        exitStatus,
                        new List<string>(recentEditedPaths),
                        errorLines));
                }
            }
        }

        if (ledger.Count > 8)
        {
            ledger.RemoveRange(0, ledger.Count - 8);
        }
        return ledger;
    }

    public static string ComputeSha256Hex(string? text)
        => ComputeSha256Hex(Encoding.UTF8.GetBytes(text ?? ""));

    public static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string FormatDigestEntry(ChatMessage msg)
    {
        string role = (msg.Role ?? "").Trim().ToLowerInvariant();
        if (role == "user")
        {
            string clean = StudioMemoryService.RedactSecrets((msg.Content ?? "").Trim(), out _);
            if (clean.Length > 1500)
            {
                clean = clean[..1500] + "...";
            }
            return string.IsNullOrEmpty(clean) ? "" : $"User: {clean}";
        }

        if (role == "assistant")
        {
            var sb = new StringBuilder();
            var (clean, _) = ExtractThinkingFromText(msg.Content ?? "");
            clean = StudioMemoryService.RedactSecrets(clean, out _);
            if (!string.IsNullOrWhiteSpace(clean))
            {
                if (clean.Length > 1500) clean = clean[..1500] + "...";
                sb.AppendLine($"Assistant: {clean}");
            }

            if (msg.ToolCalls is { Count: > 0 })
            {
                foreach (var tc in msg.ToolCalls)
                {
                    string condensedTarget = CondenseToolCallTarget(tc);
                    sb.AppendLine($"ToolCall: {tc.ToolName}({condensedTarget})");
                }
            }
            return sb.ToString().TrimEnd();
        }

        if (role == "tool")
        {
            string raw = StudioMemoryService.RedactSecrets((msg.Content ?? "").Trim(), out _);
            bool failed = msg.IsError || raw.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) || HasNonZeroExitCode(raw);
            string status = failed ? "FAIL" : "OK";
            string condensed = CondenseHeadTail(raw, headChars: 360, tailChars: 240);
            return $"ToolResult[{msg.ToolName ?? "tool"}|{status}]: {condensed}";
        }

        return "";
    }

    private static string CondenseToolCallTarget(AgentToolCallRecord tc)
    {
        string rawArgs = tc.ArgumentsJson ?? "{}";
        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(rawArgs);
            var parts = new List<string>(2);
            foreach (string key in new[] { "path", "command", "query", "url", "entity", "target" })
            {
                if (root.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    string val = StudioMemoryService.RedactSecrets(prop.GetString() ?? "", out _);
                    if (val.Length > 180) val = val[..180] + "...";
                    parts.Add($"{key}={val}");
                }
            }
            if (parts.Count > 0)
                return string.Join(", ", parts);
        }
        catch
        {
        }

        string safe = StudioMemoryService.RedactSecrets(rawArgs, out _);
        return safe.Length > 160 ? safe[..160] + "..." : safe;
    }

    private static string CondenseHeadTail(string text, int headChars, int tailChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= headChars + tailChars + 32) return text;
        return $"{text[..headChars]}\n... [{text.Length - headChars - tailChars} chars omitted] ...\n{text[^tailChars..]}";
    }

    private static bool IsPruneableFileMutationCall(AgentToolCallRecord tc, int minPayloadChars)
    {
        if (string.IsNullOrEmpty(tc.ArgumentsJson) || tc.ArgumentsJson.Length < minPayloadChars)
            return false;

        if (!string.Equals(tc.ToolName, "write_file", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(tc.ToolName, "edit_file", StringComparison.OrdinalIgnoreCase))
            return false;

        return !tc.ArgumentsJson.Contains("<pruned ", StringComparison.Ordinal);
    }

    private static string? TryPruneMutationArgumentsJson(string rawArgs)
    {
        JsonElement root;
        try
        {
            root = ToolArgumentSanitizer.ParseAndSanitize(rawArgs);
        }
        catch
        {
            return null;
        }

        var obj = new JsonObject();
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String)
            {
                obj["path"] = pathProp.GetString() ?? "";
            }
            if (root.TryGetProperty("replace_all", out var raProp) &&
                (raProp.ValueKind == JsonValueKind.True || raProp.ValueKind == JsonValueKind.False))
            {
                obj["replace_all"] = raProp.GetBoolean();
            }

            bool prunedAnyField = false;
            foreach (string key in PayloadArgumentKeys)
            {
                if (root.TryGetProperty(key, out var valProp) && valProp.ValueKind == JsonValueKind.String)
                {
                    string val = valProp.GetString() ?? "";
                    if (val.StartsWith("<pruned ", StringComparison.Ordinal))
                    {
                        obj[key] = val;
                    }
                    else
                    {
                        obj[key] = $"<pruned {val.Length} chars; current file is on disk>";
                        prunedAnyField = true;
                    }
                }
            }

            if (!prunedAnyField)
            {
                obj["content"] = $"<pruned {rawArgs.Length} chars; current file is on disk>";
            }
        }
        else
        {
            obj["content"] = $"<pruned {rawArgs.Length} chars; current file is on disk>";
        }

        string serialized = obj.ToJsonString();
        return serialized.Length < rawArgs.Length ? serialized : null;
    }

    private static (List<string> Files, int TotalFound, List<string> SkippedVendorDirs) CollectWorkspaceFilesBounded(string workspaceRoot, int maxFiles)
    {
        var files = new List<string>();
        var skippedVendorDirs = new List<string>();
        int totalFound = 0;

        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return (files, 0, skippedVendorDirs);

        string canonicalRoot;
        try
        {
            canonicalRoot = Path.TrimEndingDirectorySeparator(StudioFileToolExecutor.ResolveCanonicalPath(workspaceRoot));
        }
        catch
        {
            canonicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        }

        var pendingDirs = new Stack<string>();
        pendingDirs.Push(canonicalRoot);

        while (pendingDirs.Count > 0)
        {
            string dir = pendingDirs.Pop();
            IEnumerable<string> subDirs;
            IEnumerable<string> dirFiles;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
                dirFiles = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (string file in dirFiles)
            {
                totalFound++;
                string rel = Path.GetRelativePath(canonicalRoot, file).Replace('\\', '/');
                files.Add(rel);
            }

            foreach (string sub in subDirs)
            {
                string name = Path.GetFileName(sub);
                if (ExcludedDirectories.Contains(name))
                    continue;

                string relSub = Path.GetRelativePath(canonicalRoot, sub).Replace('\\', '/');
                if (IsVendorOrArtifactPath(name, relSub))
                {
                    skippedVendorDirs.Add(relSub);
                    continue;
                }

                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch
                {
                    continue;
                }
                pendingDirs.Push(sub);
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        if (files.Count > maxFiles)
        {
            files.RemoveRange(maxFiles, files.Count - maxFiles);
        }

        return (files, totalFound, skippedVendorDirs);
    }

    private static bool IsVendorOrArtifactPath(string dirName, string relSub)
    {
        if (VendorExcludedDirectories.Contains(dirName))
            return true;

        string normalized = relSub.Trim('/');
        return normalized.Equals("wwwroot/lib", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("/wwwroot/lib", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct BuildTestSummary(
        string Command,
        string ExitStatus,
        string SummaryLine,
        List<string> ErrorLines);

    public static bool HasUnresolvedBuildOrTestFailure(IReadOnlyList<ChatMessage>? messages)
    {
        var latest = FindLatestBuildOrTestSummary(messages);
        return latest != null && latest.Value.ExitStatus.StartsWith("Failed", StringComparison.OrdinalIgnoreCase);
    }

    internal static List<string> ExtractRecentMutatedPaths(IReadOnlyList<ChatMessage>? messages, int maxPaths = 6)
    {
        var paths = new List<string>();
        if (messages == null || messages.Count == 0 || maxPaths <= 0)
            return paths;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = messages.Count - 1; i >= 0 && paths.Count < maxPaths; i--)
        {
            var m = messages[i];
            if (!string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) || m.ToolCalls is not { Count: > 0 })
                continue;

            for (int j = m.ToolCalls.Count - 1; j >= 0 && paths.Count < maxPaths; j--)
            {
                var tc = m.ToolCalls[j];
                if (!string.Equals(tc.ToolName, "write_file", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tc.ToolName, "edit_file", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? rawPath = TryExtractToolCallPath(tc.ArgumentsJson);
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                string normalized = StudioMemoryService.RedactSecrets(rawPath.Trim().Replace('\\', '/'), out _);
                if (seen.Add(normalized))
                {
                    paths.Add(normalized);
                }
            }
        }

        return paths;
    }

    private static BuildTestSummary? FindLatestBuildOrTestSummary(IReadOnlyList<ChatMessage>? messages)
    {
        if (messages == null || messages.Count == 0)
            return null;

        var toolResultByCallId = new Dictionary<string, ChatMessage>(StringComparer.Ordinal);
        for (int i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (string.Equals(m.Role, "tool", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(m.ToolCallId))
            {
                toolResultByCallId[m.ToolCallId] = m;
            }
        }

        for (int i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            if (!string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase) || m.ToolCalls is not { Count: > 0 })
                continue;

            for (int j = m.ToolCalls.Count - 1; j >= 0; j--)
            {
                var tc = m.ToolCalls[j];
                if (!string.Equals(tc.ToolName, "run_command", StringComparison.OrdinalIgnoreCase))
                    continue;

                string cmd = ExtractCommandString(tc.ArgumentsJson);
                if (string.IsNullOrWhiteSpace(cmd) || !MatchesBuildOrTestCommand(cmd))
                    continue;

                toolResultByCallId.TryGetValue(tc.Id, out var toolMsg);
                string output = !string.IsNullOrWhiteSpace(tc.ResultOutput)
                    ? tc.ResultOutput
                    : (toolMsg?.Content ?? "");

                bool isFailure = !tc.IsSuccess ||
                    (toolMsg?.IsError == true) ||
                    HasNonZeroExitCode(output);

                string exitStatus = ExtractExitStatus(output, isFailure);
                var (summaryLine, errorLines) = ExtractBuildTestDetails(output);
                return new BuildTestSummary(
                    StudioMemoryService.RedactSecrets(cmd, out _),
                    exitStatus,
                    StudioMemoryService.RedactSecrets(summaryLine, out _),
                    errorLines.Select(l => StudioMemoryService.RedactSecrets(l, out _)).ToList());
            }
        }

        return null;
    }

    internal static string ExtractCommandString(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
            return "";
        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);
            if (root.TryGetProperty("command", out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? "";
            if (root.TryGetProperty("raw", out var rawProp) && rawProp.ValueKind == JsonValueKind.String)
                return rawProp.GetString() ?? "";
        }
        catch
        {
        }
        return "";
    }

    internal static bool MatchesBuildOrTestCommand(string command)
    {
        foreach (string marker in BuildTestCommandMarkers)
        {
            if (command.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ExtractExitStatus(string output, bool isFailure)
    {
        var m = Regex.Match(output ?? "", @"Exit Code:\s*(-?\d+)", RegexOptions.IgnoreCase);
        if (m.Success)
        {
            return m.Groups[1].Value == "0" ? "Passed (Exit Code 0)" : $"Failed (Exit Code {m.Groups[1].Value})";
        }
        return isFailure ? "Failed" : "Passed";
    }

    private static (string SummaryLine, List<string> ErrorLines) ExtractBuildTestDetails(string output)
    {
        string summaryLine = "";
        var errorLines = new List<string>();
        if (string.IsNullOrWhiteSpace(output))
            return (summaryLine, errorLines);

        string[] lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (line.Contains("Build succeeded.", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Build FAILED.", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Passed!", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Failed!", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Total tests:", StringComparison.OrdinalIgnoreCase))
            {
                summaryLine = line;
            }

            if (errorLines.Count < 16 && IsCompilerOrTestErrorLine(line))
            {
                errorLines.Add(line.Length > 260 ? line[..260] + "..." : line);
            }
        }

        if (string.IsNullOrEmpty(summaryLine))
        {
            for (int k = lines.Length - 1; k >= 0; k--)
            {
                string candidate = lines[k].Trim();
                if (!string.IsNullOrEmpty(candidate) && !candidate.StartsWith("Exit Code:", StringComparison.OrdinalIgnoreCase))
                {
                    summaryLine = candidate.Length > 220 ? candidate[..220] + "..." : candidate;
                    break;
                }
            }
        }

        return (summaryLine, errorLines);
    }

    private static bool IsCompilerOrTestErrorLine(string line) =>
        line.Contains("error CS", StringComparison.OrdinalIgnoreCase) ||
        line.Contains(": error ", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Failed!", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Failed ", StringComparison.Ordinal) ||
        line.StartsWith("FAILED ", StringComparison.Ordinal) ||
        line.Contains("Error Message:", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Assert.", StringComparison.Ordinal) ||
        line.Contains(":line ", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Expected:", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Actual:", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("Traceback (most recent", StringComparison.Ordinal) ||
        line.Contains("File \"", StringComparison.Ordinal) ||
        line.Contains("panicked at", StringComparison.Ordinal) ||
        (line.StartsWith("at ", StringComparison.Ordinal) &&
         (line.Contains(".cs", StringComparison.OrdinalIgnoreCase) ||
          line.Contains(".py", StringComparison.OrdinalIgnoreCase) ||
          line.Contains(".rs", StringComparison.OrdinalIgnoreCase) ||
          line.Contains(".ts", StringComparison.OrdinalIgnoreCase)));

    internal static bool HasNonZeroExitCode(string output)
    {
        var m = Regex.Match(output ?? "", @"Exit Code:\s*(-?\d+)", RegexOptions.IgnoreCase);
        return m.Success && m.Groups[1].Value != "0";
    }

    private static string? ExtractFirstErrorLine(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return null;

        string[] lines = output.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            if (IsCompilerOrTestErrorLine(line) ||
                line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
            {
                return line.Length > 240 ? line[..240] + "..." : line;
            }
        }

        return null;
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int count = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') count++;
        }
        return count;
    }

    private static string SanitizeSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return "session";

        var sb = new StringBuilder(Math.Min(sessionId.Length, 48));
        foreach (char c in sessionId.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }

            if (sb.Length >= 48)
                break;
        }

        string cleaned = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(cleaned) ? "session" : cleaned;
    }

    private static int DetermineNextArchiveSequence(string archivesDir, string safeSessionId)
    {
        int maxSeq = 0;
        string prefix = $"{safeSessionId}_compact_";
        foreach (string path in Directory.EnumerateFiles(archivesDir, $"{prefix}*.md"))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length > prefix.Length &&
                int.TryParse(name.AsSpan(prefix.Length), out int parsed) &&
                parsed > maxSeq)
            {
                maxSeq = parsed;
            }
        }
        return maxSeq + 1;
    }

    private static (string CleanText, string Thought) ExtractThinkingFromText(string text)
    {
        if (string.IsNullOrEmpty(text)) return ("", "");
        text = Regex.Replace(text, @"<｜[^>]+｜>", "").Trim();

        int start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        int end = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
        {
            string thought = text.Substring(start + 7, end - (start + 7)).Trim();
            string clean = (text.Substring(0, start) + text.Substring(end + 8)).Trim();
            return (clean, thought);
        }
        if (end >= 0 && start < 0)
        {
            string thought = text.Substring(0, end).Trim();
            string clean = text.Substring(end + 8).Trim();
            return (clean, thought);
        }
        return (text.Trim(), "");
    }

    private static string MergeThoughts(string? primary, string? secondary)
    {
        if (string.IsNullOrWhiteSpace(primary)) return secondary?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(secondary)) return primary.Trim();
        return string.Equals(primary.Trim(), secondary.Trim(), StringComparison.Ordinal)
            ? primary.Trim()
            : $"{primary.Trim()}\n\n{secondary.Trim()}";
    }
}
