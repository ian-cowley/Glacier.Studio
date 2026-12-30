using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Tools;
using Glacier.Pdf.Markdown;

namespace Glacier.Studio.Services;

public sealed class StudioFileToolExecutor
{
    private const int MaxReadPreviewChars = 24000;
    private const long MaxEditFileBytes = 2 * 1024 * 1024;

    private static readonly StringComparison WorkspacePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly GlacierStudioState _state;
    private readonly GlacierConsoleService _consoleService;
    private readonly GlacierDocTreePreviewService _docPreviewService;
    private readonly GlacierWorkspaceGraphService _graphService;
    private readonly ConcurrentDictionary<string, ReadCacheEntry> _readFileDedupCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct ReadCacheEntry(DateTime LastWriteUtc, long ByteLen, int CharLen, bool WasTruncated);

    public StudioFileToolExecutor(
        GlacierStudioState state,
        GlacierConsoleService consoleService,
        GlacierDocTreePreviewService docPreviewService,
        GlacierWorkspaceGraphService graphService)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _consoleService = consoleService ?? throw new ArgumentNullException(nameof(consoleService));
        _docPreviewService = docPreviewService ?? throw new ArgumentNullException(nameof(docPreviewService));
        _graphService = graphService ?? throw new ArgumentNullException(nameof(graphService));
    }

    public static bool CanHandle(string? toolName) =>
        toolName is not null &&
        (toolName.Equals("read_file", StringComparison.OrdinalIgnoreCase) ||
         toolName.Equals("edit_file", StringComparison.OrdinalIgnoreCase) ||
         toolName.Equals("write_file", StringComparison.OrdinalIgnoreCase) ||
         toolName.Equals("delete_file", StringComparison.OrdinalIgnoreCase));

    public Task<(bool IsSuccess, string Output)> ExecuteAsync(
        StudioSession session,
        string workspaceRoot,
        string toolName,
        string argumentsJson,
        CancellationToken ct,
        bool isScheduled = false)
    {
        var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);
        return ExecuteAsync(session, workspaceRoot, toolName, root, ct, isScheduled);
    }

    public Task<(bool IsSuccess, string Output)> ExecuteAsync(
        StudioSession session,
        string workspaceRoot,
        string toolName,
        JsonElement root,
        CancellationToken ct,
        bool isScheduled = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);

        return toolName.Trim().ToLowerInvariant() switch
        {
            "read_file" => ExecuteReadFileAsync(session, workspaceRoot, root, ct),
            "edit_file" => ExecuteEditFileAsync(session, workspaceRoot, root, ct, isScheduled),
            "write_file" => ExecuteWriteFileAsync(session, workspaceRoot, root, ct, isScheduled),
            "delete_file" => ExecuteDeleteFileAsync(session, workspaceRoot, root, ct, isScheduled),
            _ => Task.FromResult((false, $"Error: Unknown file tool '{toolName}'."))
        };
    }

    private async Task<(bool IsSuccess, string Output)> ExecuteReadFileAsync(
        StudioSession session,
        string workspaceRoot,
        JsonElement root,
        CancellationToken ct)
    {
        var memory = session.WorkingMemory;
        string path = ExtractPathArgument(root);
        if (!TryResolveWorkspacePath(path, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out string readErr))
        {
            return (false, readErr);
        }
        if (ContainsSensitiveSecretTarget(path, out string readSecretReason) ||
            ContainsSensitiveSecretTarget(fullPath, out readSecretReason))
        {
            return (false, $"Error: {readSecretReason}");
        }
        if (!File.Exists(fullPath))
        {
            string? resolvedCandidate = _graphService.TryResolveFilePath(path);
            if (!string.IsNullOrEmpty(resolvedCandidate) &&
                TryResolveWorkspacePath(resolvedCandidate, workspaceRoot, allowEmptyAsRoot: false, out string safeResolved, out _) &&
                File.Exists(safeResolved))
            {
                fullPath = safeResolved;
                if (ContainsSensitiveSecretTarget(fullPath, out string resolvedSecretReason))
                {
                    return (false, $"Error: {resolvedSecretReason}");
                }
            }
            else
            {
                return (false, $"Error: File '{path}' does not exist.");
            }
        }

        if (!TryParseOptionalLineNumber(root, "start_line", out int? startLine, out string startLineErr))
        {
            return (false, startLineErr);
        }
        if (!TryParseOptionalLineNumber(root, "end_line", out int? endLine, out string endLineErr))
        {
            return (false, endLineErr);
        }
        bool hasLineRange = startLine.HasValue || endLine.HasValue;

        var fi = new FileInfo(fullPath);
        string dedupKey = BuildReadDedupKey(session.Id, fullPath);
        if (!hasLineRange &&
            _readFileDedupCache.TryGetValue(dedupKey, out var cachedRead) &&
            cachedRead.LastWriteUtc == fi.LastWriteTimeUtc &&
            cachedRead.ByteLen == fi.Length &&
            !cachedRead.WasTruncated)
        {
            string relCached = _graphService.NormalizeRelativePath(fullPath);
            return (true, $"[Already in context] `{relCached}` ({cachedRead.CharLen} chars, unchanged since last read in this session). Reuse the content already in context.");
        }

        if (Path.GetExtension(fullPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var (pdfOk, pdfText) = await ExtractPdfTextBoundedAsync(fullPath, ct).ConfigureAwait(false);
            if (!pdfOk)
            {
                return (false, pdfText);
            }
            if (_state.EnableDocPreview)
            {
                await _docPreviewService.LoadFileAsync(fullPath, ct).ConfigureAwait(false);
            }
            string relPdf = _graphService.NormalizeRelativePath(fullPath);
            _state.RecordTouchedFile(relPdf);
            bool pdfTrunc = pdfText.Length > MaxReadPreviewChars;
            string pdfOut = pdfTrunc
                ? pdfText[..MaxReadPreviewChars] + BuildReadTruncationNotice(pdfText.Length, CountLines(pdfText), isPdf: true)
                : pdfText;
            memory.RecordFileInspection(relPdf, pdfText.Length, Array.Empty<string>());
            _readFileDedupCache[dedupKey] = new ReadCacheEntry(fi.LastWriteTimeUtc, fi.Length, pdfText.Length, pdfTrunc);
            return (true, pdfOut);
        }

        if (LooksLikeBinaryFile(fullPath))
        {
            string relBin = _graphService.NormalizeRelativePath(fullPath);
            return (false, $"Error: `{relBin}` appears to be a binary file ({fi.Length} bytes, extension '{fi.Extension}') and cannot be read as UTF-8 text.");
        }

        string content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
        if (_state.EnableDocPreview)
        {
            await _docPreviewService.LoadFileAsync(fullPath, ct).ConfigureAwait(false);
        }

        var discoveredSymbols = _graphService.IngestFileContent(fullPath, content);
        await _graphService.IngestFileContentAsync(fullPath, content, ct).ConfigureAwait(false);
        string relReadPath = _graphService.NormalizeRelativePath(fullPath);
        _state.RecordTouchedFile(relReadPath);
        memory.RecordFileInspection(relReadPath, content.Length, discoveredSymbols);

        if (hasLineRange)
        {
            if (content.Length == 0)
            {
                return (true, $"Lines 0-0 of 0 (`{relReadPath}` is empty).");
            }

            string[] lines = content
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace("\r", "\n", StringComparison.Ordinal)
                .Split('\n');
            int totalLines = lines.Length;

            int rawStart = startLine ?? 1;
            int rawEnd = endLine ?? Math.Min(totalLines, rawStart + 199);
            if (rawStart > rawEnd && startLine.HasValue && endLine.HasValue)
            {
                return (false, $"Error: 'start_line' ({rawStart}) cannot be greater than 'end_line' ({rawEnd}).");
            }

            int start = Math.Clamp(rawStart, 1, totalLines);
            int end = Math.Clamp(rawEnd, 1, totalLines);
            if (start > end)
            {
                (start, end) = (end, start);
            }

            var sb = new StringBuilder();
            sb.AppendLine($"Lines {start}-{end} of {totalLines}:");
            for (int lineNo = start; lineNo <= end; lineNo++)
            {
                sb.AppendLine($"{lineNo}: {lines[lineNo - 1]}");
            }

            string rangedOut = sb.ToString().TrimEnd('\r', '\n');
            bool rangeTruncated = rangedOut.Length > MaxReadPreviewChars;
            return (true, rangeTruncated
                ? rangedOut[..MaxReadPreviewChars] + BuildReadTruncationNotice(content.Length, totalLines, isRangeRead: true)
                : rangedOut);
        }

        if (Path.GetFileName(fullPath).Equals("PROJECT_SOURCE.md", StringComparison.OrdinalIgnoreCase) && content.Length > 3000)
        {
            int cutStartIdx = content.IndexOf("## Table of Contents", StringComparison.OrdinalIgnoreCase);
            if (cutStartIdx < 0)
            {
                cutStartIdx = content.IndexOf("# Project Configuration & Metadata", StringComparison.OrdinalIgnoreCase);
            }
            int coreSrcIdx = content.IndexOf("# Core Library Source Code", StringComparison.OrdinalIgnoreCase);
            if (coreSrcIdx < 0)
            {
                coreSrcIdx = content.IndexOf("## `src/", StringComparison.OrdinalIgnoreCase);
            }
            if (cutStartIdx > 0 && coreSrcIdx > cutStartIdx)
            {
                content = content[..cutStartIdx].TrimEnd() + "\n\n" + content[coreSrcIdx..];
            }
        }

        bool truncated = content.Length > MaxReadPreviewChars;
        _readFileDedupCache[dedupKey] = new ReadCacheEntry(fi.LastWriteTimeUtc, fi.Length, content.Length, truncated);
        return (true, truncated
            ? content[..MaxReadPreviewChars] + BuildReadTruncationNotice(content.Length, CountLines(content))
            : content);
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines++;
            }
        }
        return lines;
    }

    private static string BuildReadTruncationNotice(int totalChars, int totalLines, bool isRangeRead = false, bool isPdf = false)
    {
        if (isPdf)
        {
            return $"\n...(truncated at {MaxReadPreviewChars} chars of {totalChars} total chars / {totalLines} lines — PDF preview is bounded to {MaxReadPreviewChars} chars)";
        }

        if (isRangeRead)
        {
            return $"\n...(truncated at {MaxReadPreviewChars} chars of {totalChars} total chars / {totalLines} lines — narrow start_line and end_line to read specific ranges)";
        }

        return $"\n...(truncated at {MaxReadPreviewChars} chars of {totalChars} total chars / {totalLines} lines — use read_file with start_line and end_line to read specific ranges)";
    }

    private static bool TryParseOptionalLineNumber(JsonElement root, string propertyName, out int? value, out string error)
    {
        value = null;
        error = "";
        if (!root.TryGetProperty(propertyName, out var prop) ||
            prop.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return true;
        }

        int parsed;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int numVal))
        {
            parsed = numVal;
        }
        else if (prop.ValueKind == JsonValueKind.String &&
                 int.TryParse(prop.GetString()?.Trim(), out int strVal))
        {
            parsed = strVal;
        }
        else
        {
            error = $"Error: '{propertyName}' must be a 1-based positive integer (>= 1).";
            return false;
        }

        if (parsed <= 0)
        {
            error = $"Error: '{propertyName}' must be >= 1 (received {parsed}).";
            return false;
        }

        value = parsed;
        return true;
    }

    private async Task<(bool IsSuccess, string Output)> ExecuteEditFileAsync(
        StudioSession session,
        string workspaceRoot,
        JsonElement root,
        CancellationToken ct,
        bool isScheduled)
    {
        var memory = session.WorkingMemory;
        string ePath = ExtractPathArgument(root);
        if (!TryResolveWorkspacePath(ePath, workspaceRoot, allowEmptyAsRoot: false, out string fullEPath, out string editErr))
        {
            return (false, editErr);
        }
        if (ContainsSensitiveSecretTarget(ePath, out string editSecretReason) ||
            ContainsSensitiveSecretTarget(fullEPath, out editSecretReason))
        {
            return (false, $"Error: {editSecretReason}");
        }
        if (!File.Exists(fullEPath))
        {
            return (false, $"Error: File '{ePath}' does not exist. Use `write_file` to create a new file.");
        }

        var editFileInfo = new FileInfo(fullEPath);
        if (editFileInfo.Length > MaxEditFileBytes)
        {
            return (false, $"Error: File '{ePath}' exceeds the 2 MB edit_file safety limit ({editFileInfo.Length / 1024.0:F1} KB).");
        }
        if (LooksLikeBinaryFile(fullEPath))
        {
            return (false, $"Error: '{ePath}' appears to be a binary file and cannot be edited with `edit_file`.");
        }

        string oldText = root.TryGetProperty("old_text", out var otProp) ? otProp.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(oldText) && root.TryGetProperty("old_string", out var osProp))
        {
            oldText = osProp.GetString() ?? "";
        }
        string newText = root.TryGetProperty("new_text", out var ntProp) ? ntProp.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(newText) && root.TryGetProperty("new_string", out var nsProp))
        {
            newText = nsProp.GetString() ?? "";
        }
        bool replaceAll = root.TryGetProperty("replace_all", out var raProp) && raProp.ValueKind == JsonValueKind.True;

        if (string.IsNullOrEmpty(oldText))
        {
            return (false, "Error: 'old_text' cannot be empty. Provide the exact existing snippet to replace.");
        }

        if (string.Equals(oldText, newText, StringComparison.Ordinal) ||
            string.Equals(oldText.Replace("\r\n", "\n"), newText.Replace("\r\n", "\n"), StringComparison.Ordinal))
        {
            return (false, "Error: 'old_text' and 'new_text' are identical — no change was made. Supply modified 'new_text' to actually change the file.");
        }

        string originalRaw = await File.ReadAllTextAsync(fullEPath, ct).ConfigureAwait(false);
        var (editOk, updatedRaw, replacedCount, matchDiag) = ApplySurgicalTextEdit(originalRaw, oldText, newText, replaceAll);
        if (!editOk)
        {
            return (false, matchDiag);
        }

        var editDiff = StudioDiffService.BuildUnifiedDiff(ePath, originalRaw, updatedRaw);
        string editDiffPreview = !string.IsNullOrWhiteSpace(editDiff.FormattedText)
            ? editDiff.FormattedText
            : "(No textual changes)";
        if (!await ConfirmDestructiveToolIfNeededAsync("edit_file", $"{ePath} ({replacedCount} replacement{(replacedCount == 1 ? "" : "s")})", editDiffPreview, ct, isScheduled).ConfigureAwait(false))
        {
            return (false, isScheduled
                ? $"Error: Editing '{ePath}' is auto-denied during scheduled routine runs."
                : $"Error: Editing '{ePath}' was denied by user.");
        }

        _state.DiffService.RecordBaselineIfMissing(fullEPath, originalRaw);
        _state.DiffService.InvalidateWorkspaceIndex(workspaceRoot);
        InvalidateReadCacheForPath(fullEPath);

        await File.WriteAllTextAsync(fullEPath, updatedRaw, ct).ConfigureAwait(false);
        if (_state.EnableDocPreview)
        {
            await _docPreviewService.LoadFileAsync(fullEPath, ct).ConfigureAwait(false);
        }

        var editedSymbols = _graphService.IngestFileContent(fullEPath, updatedRaw);
        await _graphService.IngestFileContentAsync(fullEPath, updatedRaw, ct).ConfigureAwait(false);
        string relEditPath = _graphService.NormalizeRelativePath(fullEPath);
        _state.RecordTouchedFile(relEditPath);
        memory.RecordFileInspection(relEditPath, updatedRaw.Length, editedSymbols);
        memory.RecordFact($"Edited '{relEditPath}' ({replacedCount} occurrence(s))");

        _consoleService.AddLog("AGENT", $"File edited cleanly: {ePath} ({replacedCount} occurrence(s))");
        return (true, $"Successfully applied {replacedCount} edit(s) to '{ePath}'.");
    }

    private async Task<(bool IsSuccess, string Output)> ExecuteWriteFileAsync(
        StudioSession session,
        string workspaceRoot,
        JsonElement root,
        CancellationToken ct,
        bool isScheduled)
    {
        var memory = session.WorkingMemory;
        string wPath = ExtractPathArgument(root);
        if (!TryResolveWorkspacePath(wPath, workspaceRoot, allowEmptyAsRoot: false, out string fullWPath, out string writeErr))
        {
            return (false, writeErr);
        }
        if (ContainsSensitiveSecretTarget(wPath, out string writeSecretReason) ||
            ContainsSensitiveSecretTarget(fullWPath, out writeSecretReason))
        {
            return (false, $"Error: {writeSecretReason}");
        }
        string wContent = root.TryGetProperty("content", out var wcProp) ? wcProp.GetString() ?? "" : "";
        string? writeBeforeText = File.Exists(fullWPath) ? ReadFileBoundedForDiff(fullWPath) : null;
        var writeDiff = StudioDiffService.BuildUnifiedDiff(wPath, writeBeforeText, wContent);
        string diffPreview = !string.IsNullOrWhiteSpace(writeDiff.FormattedText)
            ? writeDiff.FormattedText
            : "(No textual changes)";
        if (!await ConfirmDestructiveToolIfNeededAsync("write_file", $"{wPath} ({wContent.Length} chars)", diffPreview, ct, isScheduled).ConfigureAwait(false))
        {
            return (false, isScheduled
                ? $"Error: Writing '{wPath}' is auto-denied during scheduled routine runs."
                : $"Error: Writing '{wPath}' was denied by user.");
        }

        _state.DiffService.RecordBaselineIfMissing(fullWPath, writeBeforeText);
        _state.DiffService.InvalidateWorkspaceIndex(workspaceRoot);
        InvalidateReadCacheForPath(fullWPath);

        string? dir = Path.GetDirectoryName(fullWPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(fullWPath, wContent, ct).ConfigureAwait(false);
        if (_state.EnableDocPreview)
        {
            await _docPreviewService.LoadFileAsync(fullWPath, ct).ConfigureAwait(false);
        }

        var writtenSymbols = _graphService.IngestFileContent(fullWPath, wContent);
        await _graphService.IngestFileContentAsync(fullWPath, wContent, ct).ConfigureAwait(false);
        string relWritePath = _graphService.NormalizeRelativePath(fullWPath);
        _state.RecordTouchedFile(relWritePath);
        memory.RecordFileInspection(relWritePath, wContent.Length, writtenSymbols);
        memory.RecordFact($"Wrote {wContent.Length} chars to '{relWritePath}'");

        _consoleService.AddLog("AGENT", $"File created/updated: {wPath} ({wContent.Length} chars)");
        return (true, $"Successfully wrote {wContent.Length} characters to '{wPath}'.");
    }

    private async Task<(bool IsSuccess, string Output)> ExecuteDeleteFileAsync(
        StudioSession session,
        string workspaceRoot,
        JsonElement root,
        CancellationToken ct,
        bool isScheduled)
    {
        var memory = session.WorkingMemory;
        string dPath = ExtractPathArgument(root);
        if (!TryResolveWorkspacePath(dPath, workspaceRoot, allowEmptyAsRoot: false, out string fullDPath, out string delErr))
        {
            return (false, delErr);
        }
        if (ContainsSensitiveSecretTarget(dPath, out string delSecretReason) ||
            ContainsSensitiveSecretTarget(fullDPath, out delSecretReason))
        {
            return (false, $"Error: {delSecretReason}");
        }
        if (!File.Exists(fullDPath))
        {
            return (false, $"Error: File '{dPath}' does not exist.");
        }
        string? deleteBeforeText = ReadFileBoundedForDiff(fullDPath);
        var deleteDiff = StudioDiffService.BuildUnifiedDiff(dPath, deleteBeforeText, "");
        if (!await ConfirmDestructiveToolIfNeededAsync("delete_file", dPath, deleteDiff.FormattedText, ct, isScheduled).ConfigureAwait(false))
        {
            return (false, isScheduled
                ? $"Error: Deleting '{dPath}' is auto-denied during scheduled routine runs."
                : $"Error: Deleting '{dPath}' was denied by user.");
        }
        _state.DiffService.RecordBaselineIfMissing(fullDPath, deleteBeforeText);
        _state.DiffService.InvalidateWorkspaceIndex(workspaceRoot);
        InvalidateReadCacheForPath(fullDPath);
        File.Delete(fullDPath);
        string relDelPath = _graphService.NormalizeRelativePath(fullDPath);
        memory.RecordFact($"Deleted file '{relDelPath}'");
        _consoleService.AddLog("AGENT", $"File deleted: {relDelPath}");
        return (true, $"Successfully deleted '{relDelPath}'.");
    }

    private async Task<bool> ConfirmDestructiveToolIfNeededAsync(
        string toolName,
        string summary,
        string? diffPreview,
        CancellationToken ct,
        bool isScheduled = false)
    {
        if (isScheduled)
        {
            _consoleService.AddLog("SCHEDULE", $"Auto-denied destructive tool '{toolName}' during scheduled execution.");
            return false;
        }
        if (_state.HeadlessNonInteractive && _state.RequireDestructiveApproval)
        {
            _consoleService.AddLog("HEADLESS", $"Auto-denied destructive tool '{toolName}' in non-interactive headless mode without --auto-approve.");
            return false;
        }
        if (!_state.RequireDestructiveApproval)
        {
            return true;
        }
        if (!_state.HasUiApprovalSubscriber)
        {
            _consoleService.AddLog("SECURITY", $"Auto-denied destructive tool '{toolName}' because no interactive UI approval handler is subscribed.");
            return false;
        }
        return await _state.RequestToolApprovalAsync(toolName, summary, diffPreview, ct).ConfigureAwait(false);
    }

    private static string ExtractPathArgument(JsonElement root)
    {
        string path = root.TryGetProperty("path", out var pathProp) ? pathProp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(path) && root.TryGetProperty("raw", out var rawProp))
        {
            path = rawProp.GetString() ?? "";
        }
        return path;
    }

    private static string BuildReadDedupKey(string sessionId, string fullPath)
        => $"{sessionId}|{Path.GetFullPath(fullPath)}";

    public void InvalidateReadCacheForPath(string canonicalPath)
    {
        string normalized = Path.GetFullPath(canonicalPath);
        foreach (string key in _readFileDedupCache.Keys)
        {
            if (key.EndsWith("|" + normalized, StringComparison.OrdinalIgnoreCase))
            {
                _readFileDedupCache.TryRemove(key, out _);
            }
        }
    }

    public void InvalidateSessionReadCache(string sessionId)
    {
        string prefix = sessionId + "|";
        foreach (string key in _readFileDedupCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                _readFileDedupCache.TryRemove(key, out _);
            }
        }
    }

    public static (bool Ok, string UpdatedText, int ReplacedCount, string DiagnosticError) ApplySurgicalTextEdit(
        string originalRaw,
        string oldText,
        string newText,
        bool replaceAll = false)
    {
        if (string.IsNullOrEmpty(oldText))
        {
            return (false, originalRaw, 0, "Error: 'old_text' cannot be empty.");
        }

        bool usesCrLf = originalRaw.Contains("\r\n", StringComparison.Ordinal);
        string normContent = originalRaw.Replace("\r\n", "\n");
        string normOld = oldText.Replace("\r\n", "\n");
        string normNew = newText.Replace("\r\n", "\n");

        var indices = new List<int>();
        int scan = 0;
        while (scan <= normContent.Length - normOld.Length)
        {
            int idx = normContent.IndexOf(normOld, scan, StringComparison.Ordinal);
            if (idx < 0) break;
            indices.Add(idx);
            scan = idx + normOld.Length;
        }

        if (indices.Count == 0)
        {
            string[] fileLines = normContent.Split('\n');
            string needleFirstLine = normOld.Split('\n')[0].Trim();
            var candidates = new List<(int LineNo, int Score, string Line)>();
            string[] needleTokens = Regex.Split(needleFirstLine, @"\W+")
                .Where(static t => t.Length >= 3)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            for (int i = 0; i < fileLines.Length; i++)
            {
                string trimmed = fileLines[i].Trim();
                if (string.IsNullOrEmpty(trimmed)) continue;
                int score = 0;
                if (!string.IsNullOrEmpty(needleFirstLine) &&
                    trimmed.Contains(needleFirstLine, StringComparison.OrdinalIgnoreCase))
                {
                    score += 100;
                }
                foreach (string tok in needleTokens)
                {
                    if (trimmed.Contains(tok, StringComparison.OrdinalIgnoreCase)) score += 10;
                }
                if (score > 0)
                {
                    string preview = trimmed.Length > 100 ? trimmed[..100] + "..." : trimmed;
                    candidates.Add((i + 1, score, preview));
                }
            }

            string topHint = candidates.Count > 0
                ? " Closest matching lines: " + string.Join("; ", candidates
                    .OrderByDescending(static c => c.Score)
                    .Take(3)
                    .Select(static c => $"L{c.LineNo}: `{c.Line}`"))
                : "";
            return (false, originalRaw, 0,
                $"Error: 'old_text' was not found in the file.{topHint} Call `read_file` to inspect exact lines before retrying.");
        }

        if (indices.Count > 1 && !replaceAll)
        {
            return (false, originalRaw, 0,
                $"Error: 'old_text' matched {indices.Count} locations. Include surrounding lines for a unique match or pass `\"replace_all\": true`.");
        }

        string replacedNorm = replaceAll
            ? normContent.Replace(normOld, normNew, StringComparison.Ordinal)
            : string.Concat(normContent.AsSpan(0, indices[0]), normNew, normContent.AsSpan(indices[0] + normOld.Length));

        string finalOut = usesCrLf ? replacedNorm.Replace("\n", "\r\n", StringComparison.Ordinal) : replacedNorm;
        return (true, finalOut, replaceAll ? indices.Count : 1, "");
    }

    public static bool ContainsSensitiveSecretTarget(string input, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string normalizedSlashes = input.Replace('\\', '/');

        string[] blockedTargets =
        [
            ".vault_pass",
            ".strix_cluster_psk",
            "secrets.enc.json",
            "provider-keys.enc.json",
            "local.key",
            "http-client.private.env.json",
            "id_rsa",
            ".git/config",
            "GLACIER_VAULT_PASSPHRASE",
            "GEMINI_API_KEY",
            "OPENAI_API_KEY",
            "/proc/self/environ"
        ];

        foreach (string target in blockedTargets)
        {
            if (normalizedSlashes.Contains(target, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Access to sensitive credential target '{target}' is blocked by Zero Secrets Policy.";
                return true;
            }
        }

        if (Regex.IsMatch(normalizedSlashes, @"(?:^|[\s""'/\\=;,|&()<>])[^\s""'/\\;,|&()<>]+\.(?:pfx|pem|key)(?=$|[\s""'/\\;,|&()<>:])", RegexOptions.IgnoreCase))
        {
            reason = "Access to private key/certificate files (*.pfx, *.pem, *.key) is blocked by Zero Secrets Policy.";
            return true;
        }

        // Match every .env token across paths, commands, ADS streams (e.g. .env:stream, foo/.env.prod:ads),
        // trailing dot/space normalization tricks (e.g. ".env.", ".env "), and multi-dot suffixes (.env.dev.local).
        // Only exact safe template names (.env.example, .env.template, .env.sample) with no ADS or extra suffix are allowlisted.
        foreach (Match match in Regex.Matches(
                     input,
                     @"(?:^|[\s""'/\\=;,|&()<>])(\.env(?:[.:_-][^\s""'/\\;,|&()<>]*)?)(?=$|[\s""'/\\;,|&()<>])",
                     RegexOptions.IgnoreCase))
        {
            string token = match.Groups[1].Value;
            if (token.Equals(".env.example", StringComparison.OrdinalIgnoreCase) ||
                token.Equals(".env.template", StringComparison.OrdinalIgnoreCase) ||
                token.Equals(".env.sample", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            reason = "Access to sensitive credential target '.env' is blocked by Zero Secrets Policy.";
            return true;
        }

        return false;
    }

    public static bool LooksLikeBinaryFile(string fullPath)
    {
        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buf = new byte[Math.Min(4096, (int)Math.Min(fs.Length, 4096L))];
            int read = fs.Read(buf, 0, buf.Length);
            for (int i = 0; i < read; i++)
            {
                if (buf[i] == 0) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static async Task<(bool Ok, string Output)> ExtractPdfTextBoundedAsync(string fullPath, CancellationToken ct)
    {
        // Primary zero-Python Pillar 23 path: Glacier.Pdf DocumentMarkdownConverter with RequiresImageInput triage
        try
        {
            ct.ThrowIfCancellationRequested();
            DocumentMarkdownResult pdfResult = await Task.Run(
                () => GlacierDocTreePreviewService.ConvertPdfWithTriage(fullPath),
                ct).ConfigureAwait(false);

            bool hasImagePages = pdfResult.PagesRequiringImageInput is { Count: > 0 };
            string markdown = pdfResult.Markdown?.Trim() ?? "";
            if (!string.IsNullOrWhiteSpace(markdown) || hasImagePages)
            {
                var sb = new StringBuilder(markdown.Length + 256);
                if (hasImagePages)
                {
                    sb.AppendLine($"[PDF Triage: RequiresImageInput=true; image_input_pages=[{string.Join(", ", pdfResult.PagesRequiringImageInput)}]; est_token_reduction={pdfResult.EstimatedTokenSavingsPercent:F1}%]");
                }
                else
                {
                    sb.AppendLine($"[PDF Triage: RequiresImageInput=false; pages={pdfResult.PageCount}; est_token_reduction={pdfResult.EstimatedTokenSavingsPercent:F1}%]");
                }
                if (!string.IsNullOrWhiteSpace(markdown))
                {
                    sb.Append(markdown);
                }
                return (true, sb.ToString().Trim());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Fall through to external helpers only if Glacier.Pdf cannot decode the PDF
        }

        static async Task<(int ExitCode, string StdOut, string StdErr)> RunHelperAsync(string exe, string[] args, CancellationToken token)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "", $"Failed to start {exe}");
            Task<string> outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
        }

        try
        {
            var (code, stdout, _) = await RunHelperAsync("pdftotext", [fullPath, "-"], ct).ConfigureAwait(false);
            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                return (true, stdout.Trim());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        try
        {
            const string pyScript = "import sys\np=sys.argv[1]\ntry:\n import pypdf as m\n r=m.PdfReader(p)\n print('\\n'.join(pg.extract_text() or '' for pg in r.pages))\nexcept Exception:\n import fitz\n d=fitz.open(p)\n print('\\n'.join(pg.get_text() for pg in d))";
            var (code, stdout, _) = await RunHelperAsync("python", ["-c", pyScript, fullPath], ct).ConfigureAwait(false);
            if (code == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                return (true, stdout.Trim());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }

        return (false, $"Error: Unable to extract text from PDF '{Path.GetFileName(fullPath)}'. Install `pdftotext` or Python `pypdf`/`pymupdf` so PDFs can be read cleanly.");
    }

    private static string NormalizeExtendedPrefix(string fullPath)
    {
        if (fullPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + fullPath.Substring(@"\\?\UNC\".Length);
        }
        if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return fullPath.Substring(@"\\?\".Length);
        }
        return fullPath;
    }

    public static string ResolveCanonicalPath(string path)
    {
        string fullPath = NormalizeExtendedPrefix(Path.GetFullPath(path));
        const int maxLinkHops = 64;
        int hopCount = 0;

        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return fullPath;

        var remaining = new Queue<string>(
            fullPath.Substring(root.Length)
                .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries));

        string current = root;
        while (remaining.Count > 0)
        {
            string segment = remaining.Dequeue();
            current = Path.Combine(current, segment);

            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(current);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                while (remaining.Count > 0)
                {
                    current = Path.Combine(current, remaining.Dequeue());
                }
                return NormalizeExtendedPrefix(Path.GetFullPath(current));
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                FileSystemInfo? target = (attrs & FileAttributes.Directory) != 0
                    ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                    : new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);

                if (target != null)
                {
                    hopCount++;
                    if (hopCount > maxLinkHops)
                    {
                        throw new UnauthorizedAccessException($"Access denied: Symbolic link depth exceeded {maxLinkHops} hops for '{fullPath}'.");
                    }

                    string targetFull = NormalizeExtendedPrefix(Path.GetFullPath(target.FullName));
                    string? targetRoot = Path.GetPathRoot(targetFull);
                    if (string.IsNullOrEmpty(targetRoot))
                    {
                        throw new UnauthorizedAccessException($"Access denied: Invalid link target '{targetFull}' for '{fullPath}'.");
                    }

                    var nextQueue = new Queue<string>(
                        targetFull.Substring(targetRoot.Length)
                            .Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries));
                    while (remaining.Count > 0)
                    {
                        nextQueue.Enqueue(remaining.Dequeue());
                    }

                    current = targetRoot;
                    remaining = nextQueue;
                }
            }
        }

        return NormalizeExtendedPrefix(Path.GetFullPath(current));
    }

    public static bool TryResolveWorkspacePath(string rawPath, string workspaceRoot, bool allowEmptyAsRoot, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (allowEmptyAsRoot)
            {
                fullPath = Path.GetFullPath(workspaceRoot);
                return true;
            }
            error = "Error: 'path' argument is required.";
            return false;
        }

        if (HasDisallowedWindowsPathSyntax(rawPath, out error))
        {
            return false;
        }

        try
        {
            string normalizedWorkspace = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(workspaceRoot));
            string rawCandidate = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(normalizedWorkspace, rawPath));

            string canonicalCandidate = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(rawCandidate));
            if (HasDisallowedWindowsPathSyntax(canonicalCandidate, out error))
            {
                return false;
            }

            bool isWithinWorkspace =
                canonicalCandidate.Equals(normalizedWorkspace, WorkspacePathComparison) ||
                canonicalCandidate.StartsWith(normalizedWorkspace + Path.DirectorySeparatorChar, WorkspacePathComparison);

            if (!isWithinWorkspace)
            {
                error = $"Error: Path '{rawPath}' resolves outside the workspace boundary ('{workspaceRoot}').";
                return false;
            }

            fullPath = canonicalCandidate;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error: Invalid path '{rawPath}': {ex.Message}";
            return false;
        }
    }

    internal static bool HasDisallowedWindowsPathSyntax(string path, out string error)
    {
        error = "";

        if (path.Contains('\0', StringComparison.Ordinal))
        {
            error = $"Error: Path '{path}' contains a disallowed null character.";
            return true;
        }

        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith("//./", StringComparison.Ordinal))
        {
            error = $"Error: Path '{path}' uses a disallowed Win32 device namespace prefix.";
            return true;
        }

        string inspect = path;
        if (inspect.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            inspect = inspect.Substring(@"\\?\UNC\".Length);
        }
        else if (inspect.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            inspect = inspect.Substring(@"\\?\".Length);
        }

        string[] segments = inspect.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (i == 0 && seg.Length == 2 && char.IsAsciiLetter(seg[0]) && seg[1] == ':')
            {
                continue;
            }

            if (seg.Contains(':', StringComparison.Ordinal))
            {
                error = $"Error: Path '{path}' contains disallowed Windows alternate data stream or colon syntax.";
                return true;
            }

            if (seg is "." or "..")
            {
                continue;
            }

            if (seg.EndsWith('.') || char.IsWhiteSpace(seg[^1]))
            {
                error = $"Error: Path '{path}' contains disallowed trailing dot or space normalization syntax.";
                return true;
            }
        }

        return false;
    }

    internal static string ReadFileBoundedForDiff(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists) return "";
            if (info.Length <= StudioDiffService.DefaultMaxBaselineChars)
            {
                return File.ReadAllText(fullPath, Encoding.UTF8);
            }

            using var reader = new StreamReader(fullPath, Encoding.UTF8);
            char[] buf = new char[StudioDiffService.DefaultMaxBaselineChars];
            int read = reader.ReadBlock(buf, 0, buf.Length);
            return new string(buf, 0, read);
        }
        catch
        {
            return "";
        }
    }
}
