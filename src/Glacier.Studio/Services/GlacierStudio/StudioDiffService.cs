using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace Glacier.Studio.Services;

public enum DiffLineKind
{
    Header,
    Hunk,
    Context,
    Added,
    Removed
}

public sealed record DiffLine(
    DiffLineKind Kind,
    int? OldLineNumber,
    int? NewLineNumber,
    string Text);

public sealed record UnifiedDiffResult(
    string Path,
    IReadOnlyList<DiffLine> Lines,
    int AddedCount,
    int RemovedCount,
    bool IsNewFile,
    bool IsTruncated,
    bool HasChanges,
    string FormattedText);

public sealed class StudioDiffService
{
    public const int DefaultMaxTrackedBaselines = 128;
    public const int DefaultMaxBaselineChars = 256 * 1024;
    public static readonly TimeSpan DefaultIndexCacheTtl = TimeSpan.FromSeconds(5);

    private static readonly HashSet<string> s_ignoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        ".glacier",
        "node_modules"
    };

    private sealed record BaselineEntry(string? Content, long Sequence);
    private sealed record WorkspaceIndexCacheEntry(
        string CanonicalRoot,
        int MaxFiles,
        DateTime CachedUtc,
        IReadOnlyList<string> Files);

    private readonly object _baselineLock = new();
    private readonly Dictionary<string, BaselineEntry> _baselines = new(StringComparer.OrdinalIgnoreCase);
    private long _baselineSeq;
    private readonly int _maxTrackedBaselines;
    private readonly int _maxBaselineChars;

    private readonly object _indexLock = new();
    private readonly Dictionary<string, WorkspaceIndexCacheEntry> _indexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _indexCacheTtl;

    public StudioDiffService(
        int maxTrackedBaselines = DefaultMaxTrackedBaselines,
        int maxBaselineChars = DefaultMaxBaselineChars,
        TimeSpan? indexCacheTtl = null)
    {
        _maxTrackedBaselines = Math.Clamp(maxTrackedBaselines, 8, 2048);
        _maxBaselineChars = Math.Clamp(maxBaselineChars, 4096, 4 * 1024 * 1024);
        _indexCacheTtl = indexCacheTtl ?? DefaultIndexCacheTtl;
    }

    public int TrackedBaselineCount
    {
        get
        {
            lock (_baselineLock) return _baselines.Count;
        }
    }

    public bool RecordBaselineIfMissing(string canonicalPath, string? beforeContent)
    {
        string key = NormalizeBaselineKey(canonicalPath);
        if (string.IsNullOrEmpty(key)) return false;

        string? boundedContent = beforeContent;
        if (boundedContent != null && boundedContent.Length > _maxBaselineChars)
        {
            boundedContent = boundedContent[.._maxBaselineChars];
        }

        lock (_baselineLock)
        {
            if (_baselines.ContainsKey(key))
            {
                return false;
            }

            if (_baselines.Count >= _maxTrackedBaselines)
            {
                string? oldestKey = null;
                long oldestSeq = long.MaxValue;
                foreach (var kvp in _baselines)
                {
                    if (kvp.Value.Sequence < oldestSeq)
                    {
                        oldestSeq = kvp.Value.Sequence;
                        oldestKey = kvp.Key;
                    }
                }
                if (oldestKey != null)
                {
                    _baselines.Remove(oldestKey);
                }
            }

            _baselines[key] = new BaselineEntry(boundedContent, ++_baselineSeq);
            return true;
        }
    }

    public bool TryGetBaseline(string canonicalPath, out string? beforeContent)
    {
        string key = NormalizeBaselineKey(canonicalPath);
        if (string.IsNullOrEmpty(key))
        {
            beforeContent = null;
            return false;
        }

        lock (_baselineLock)
        {
            if (_baselines.TryGetValue(key, out var entry))
            {
                beforeContent = entry.Content;
                return true;
            }
        }

        beforeContent = null;
        return false;
    }

    public bool HasBaseline(string canonicalPath) => TryGetBaseline(canonicalPath, out _);

    public IReadOnlyList<string> GetTrackedBaselinePaths()
    {
        lock (_baselineLock)
        {
            return _baselines
                .OrderByDescending(kvp => kvp.Value.Sequence)
                .Select(kvp => kvp.Key)
                .ToList();
        }
    }

    public void ClearSessionBaselines()
    {
        lock (_baselineLock)
        {
            _baselines.Clear();
            _baselineSeq = 0;
        }
    }

    public static UnifiedDiffResult BuildUnifiedDiff(
        string path,
        string? beforeText,
        string afterText,
        int contextLines = 3,
        int maxLines = 250)
    {
        string displayPath = string.IsNullOrWhiteSpace(path)
            ? "untitled"
            : path.Replace('\\', '/').TrimStart('/');
        int ctx = Math.Clamp(contextLines, 0, 20);
        int cap = maxLines <= 0 ? int.MaxValue : Math.Max(4, maxLines);

        bool isNewFile = beforeText == null;
        string normalizedAfter = NormalizeNewlines(afterText ?? "");
        string normalizedBefore = NormalizeNewlines(beforeText ?? "");

        if (!isNewFile && string.Equals(normalizedBefore, normalizedAfter, StringComparison.Ordinal))
        {
            return new UnifiedDiffResult(
                displayPath,
                Array.Empty<DiffLine>(),
                AddedCount: 0,
                RemovedCount: 0,
                IsNewFile: false,
                IsTruncated: false,
                HasChanges: false,
                FormattedText: "");
        }

        string[] oldLines = isNewFile ? Array.Empty<string>() : SplitLines(normalizedBefore);
        string[] newLines = SplitLines(normalizedAfter);

        var ops = ComputeLineEditOps(oldLines, newLines);
        int addedCount = 0;
        int removedCount = 0;
        foreach (var op in ops)
        {
            if (op.Kind == DiffLineKind.Added) addedCount++;
            else if (op.Kind == DiffLineKind.Removed) removedCount++;
        }

        var rawLines = new List<DiffLine>
        {
            new(DiffLineKind.Header, null, null, isNewFile ? "--- /dev/null" : $"--- a/{displayPath}"),
            new(DiffLineKind.Header, null, null, $"+++ b/{displayPath}")
        };

        if (isNewFile && newLines.Length == 0)
        {
            rawLines.Add(new(DiffLineKind.Hunk, null, null, "@@ -0,0 +0,0 @@"));
        }
        else
        {
            AppendUnifiedHunks(rawLines, ops, ctx);
        }

        bool isTruncated = rawLines.Count > cap;
        IReadOnlyList<DiffLine> finalLines = isTruncated
            ? BuildTruncatedLines(rawLines, cap, addedCount, removedCount)
            : rawLines;

        var sb = new StringBuilder(finalLines.Count * 48);
        for (int i = 0; i < finalLines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(finalLines[i].Text);
        }

        return new UnifiedDiffResult(
            displayPath,
            finalLines,
            addedCount,
            removedCount,
            isNewFile,
            isTruncated,
            HasChanges: isNewFile || addedCount > 0 || removedCount > 0,
            sb.ToString());
    }

    public IReadOnlyList<string> IndexWorkspaceFiles(string workspaceRoot, int maxFiles = 2000)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return Array.Empty<string>();

        int boundedMax = Math.Clamp(maxFiles, 1, 20000);
        string canonicalRoot;
        try
        {
            canonicalRoot = Path.GetFullPath(workspaceRoot.Trim());
            var rootLink = Directory.ResolveLinkTarget(canonicalRoot, returnFinalTarget: true);
            if (rootLink != null)
            {
                canonicalRoot = Path.GetFullPath(rootLink.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Trace.TraceWarning($"[StudioDiffService] Failed to resolve workspace root '{workspaceRoot}': {ex.Message}");
            return Array.Empty<string>();
        }

        if (!Directory.Exists(canonicalRoot))
            return Array.Empty<string>();

        DateTime nowUtc = DateTime.UtcNow;
        lock (_indexLock)
        {
            if (_indexCache.TryGetValue(canonicalRoot, out var cached) &&
                cached.MaxFiles == boundedMax &&
                (nowUtc - cached.CachedUtc) <= _indexCacheTtl)
            {
                return cached.Files;
            }
        }

        var files = WalkWorkspaceFiles(canonicalRoot, boundedMax);

        lock (_indexLock)
        {
            _indexCache[canonicalRoot] = new WorkspaceIndexCacheEntry(canonicalRoot, boundedMax, nowUtc, files);
        }

        return files;
    }

    public IReadOnlyList<string> FilterWorkspaceFiles(
        string workspaceRoot,
        string? query,
        IReadOnlyList<string>? prioritizedPaths = null,
        int maxResults = 25,
        int maxIndexedFiles = 2000)
    {
        var allFiles = IndexWorkspaceFiles(workspaceRoot, maxIndexedFiles);
        if (allFiles.Count == 0) return Array.Empty<string>();

        int cap = Math.Clamp(maxResults, 1, 200);
        string trimmed = (query ?? "").Trim().Replace('\\', '/');

        var priorityOrder = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (prioritizedPaths != null)
        {
            for (int i = 0; i < prioritizedPaths.Count; i++)
            {
                string norm = NormalizeRelativeForMatch(prioritizedPaths[i], workspaceRoot);
                if (!string.IsNullOrEmpty(norm) && !priorityOrder.ContainsKey(norm))
                {
                    priorityOrder[norm] = i;
                }
            }
        }

        IEnumerable<string> matches = string.IsNullOrEmpty(trimmed)
            ? allFiles
            : allFiles.Where(f => f.Contains(trimmed, StringComparison.OrdinalIgnoreCase));

        return matches
            .OrderBy(f => priorityOrder.ContainsKey(f) ? 0 : 1)
            .ThenBy(f => priorityOrder.TryGetValue(f, out int rank) ? rank : int.MaxValue)
            .ThenBy(f => string.IsNullOrEmpty(trimmed)
                ? 0
                : Path.GetFileName(f).StartsWith(trimmed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => string.IsNullOrEmpty(trimmed)
                ? 0
                : Path.GetFileName(f).Contains(trimmed, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .ToList();
    }

    public void InvalidateWorkspaceIndex(string? workspaceRoot = null)
    {
        lock (_indexLock)
        {
            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                _indexCache.Clear();
                return;
            }

            try
            {
                string canonicalRoot = Path.GetFullPath(workspaceRoot.Trim());
                _indexCache.Remove(canonicalRoot);
            }
            catch
            {
                _indexCache.Clear();
            }
        }
    }

    private static IReadOnlyList<string> WalkWorkspaceFiles(string canonicalRoot, int maxFiles)
    {
        var results = new List<string>(Math.Min(maxFiles, 256));
        string rootPrefix = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        var pendingDirs = new Stack<string>();
        var visitedDirs = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        pendingDirs.Push(canonicalRoot);
        visitedDirs.Add(canonicalRoot);

        while (pendingDirs.Count > 0 && results.Count < maxFiles)
        {
            string currentDir = pendingDirs.Pop();
            IEnumerable<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"[StudioDiffService] Skipping unreadable directory '{currentDir}': {ex.Message}");
                continue;
            }

            var subDirs = new List<string>();
            var dirFiles = new List<string>();

            foreach (string entry in entries)
            {
                string name = Path.GetFileName(entry);
                if (string.IsNullOrEmpty(name)) continue;

                bool isDir;
                try
                {
                    var attrs = File.GetAttributes(entry);
                    isDir = attrs.HasFlag(FileAttributes.Directory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                if (isDir)
                {
                    if (s_ignoredDirectories.Contains(name)) continue;
                    if (TryResolveContainedPath(entry, rootPrefix, cmp, isDirectory: true, out string safeDir) &&
                        visitedDirs.Add(safeDir))
                    {
                        subDirs.Add(safeDir);
                    }
                }
                else
                {
                    if (TryResolveContainedPath(entry, rootPrefix, cmp, isDirectory: false, out _))
                    {
                        string rel = Path.GetRelativePath(canonicalRoot, entry).Replace('\\', '/');
                        dirFiles.Add(rel);
                    }
                }
            }

            dirFiles.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string rel in dirFiles)
            {
                results.Add(rel);
                if (results.Count >= maxFiles) break;
            }

            subDirs.Sort(StringComparer.OrdinalIgnoreCase);
            for (int i = subDirs.Count - 1; i >= 0; i--)
            {
                pendingDirs.Push(subDirs[i]);
            }
        }

        results.Sort(StringComparer.OrdinalIgnoreCase);
        return results;
    }

    private static bool TryResolveContainedPath(
        string entryPath,
        string rootPrefix,
        StringComparison cmp,
        bool isDirectory,
        out string canonicalPath)
    {
        canonicalPath = "";
        try
        {
            string full = Path.GetFullPath(entryPath);
            if (!full.StartsWith(rootPrefix, cmp))
                return false;

            FileSystemInfo? linkTarget = isDirectory
                ? Directory.ResolveLinkTarget(full, returnFinalTarget: true)
                : File.ResolveLinkTarget(full, returnFinalTarget: true);

            if (linkTarget != null)
            {
                string resolved = Path.GetFullPath(linkTarget.FullName);
                if (!resolved.StartsWith(rootPrefix, cmp))
                    return false;
                canonicalPath = resolved;
            }
            else
            {
                canonicalPath = full;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static string NormalizeRelativeForMatch(string path, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        try
        {
            if (Path.IsPathFullyQualified(trimmed) && !string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return Path.GetRelativePath(Path.GetFullPath(workspaceRoot), Path.GetFullPath(trimmed)).Replace('\\', '/');
            }
        }
        catch { }

        return trimmed.Replace('\\', '/').TrimStart('/');
    }

    private static string NormalizeBaselineKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.Trim();
        try
        {
            if (Path.IsPathFullyQualified(trimmed))
            {
                return Path.GetFullPath(trimmed).Replace('\\', '/');
            }
        }
        catch { }

        string norm = trimmed.Replace('\\', '/');
        while (norm.StartsWith("./", StringComparison.Ordinal))
        {
            norm = norm[2..];
        }
        return norm;
    }

    private static string NormalizeNewlines(string text)
        => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal);

    private static string[] SplitLines(string normalizedText)
    {
        if (string.IsNullOrEmpty(normalizedText))
            return Array.Empty<string>();

        string[] parts = normalizedText.Split('\n');
        // Ignore single trailing sentinel created by final '\n' so line counts match POSIX diff
        if (parts.Length > 0 && parts[^1].Length == 0)
        {
            return parts[..^1];
        }
        return parts;
    }

    private readonly record struct DiffOp(DiffLineKind Kind, int OldIndex, int NewIndex, string Line);

    private static List<DiffOp> ComputeLineEditOps(string[] oldLines, string[] newLines)
    {
        int oldLen = oldLines.Length;
        int newLen = newLines.Length;

        int prefix = 0;
        while (prefix < oldLen && prefix < newLen &&
               string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < (oldLen - prefix) && suffix < (newLen - prefix) &&
               string.Equals(oldLines[oldLen - 1 - suffix], newLines[newLen - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var ops = new List<DiffOp>(oldLen + newLen);

        for (int i = 0; i < prefix; i++)
        {
            ops.Add(new DiffOp(DiffLineKind.Context, i + 1, i + 1, oldLines[i]));
        }

        int midOld = oldLen - prefix - suffix;
        int midNew = newLen - prefix - suffix;

        if (midOld == 0)
        {
            for (int j = 0; j < midNew; j++)
            {
                int newIdx = prefix + j;
                ops.Add(new DiffOp(DiffLineKind.Added, -1, newIdx + 1, newLines[newIdx]));
            }
        }
        else if (midNew == 0)
        {
            for (int i = 0; i < midOld; i++)
            {
                int oldIdx = prefix + i;
                ops.Add(new DiffOp(DiffLineKind.Removed, oldIdx + 1, -1, oldLines[oldIdx]));
            }
        }
        else if ((long)midOld * midNew <= 1_000_000L)
        {
            int cols = midNew + 1;
            int[] dp = new int[(midOld + 1) * cols];

            for (int i = midOld - 1; i >= 0; i--)
            {
                string oLine = oldLines[prefix + i];
                int rowOffset = i * cols;
                int nextRowOffset = (i + 1) * cols;

                for (int j = midNew - 1; j >= 0; j--)
                {
                    if (string.Equals(oLine, newLines[prefix + j], StringComparison.Ordinal))
                    {
                        dp[rowOffset + j] = dp[nextRowOffset + j + 1] + 1;
                    }
                    else
                    {
                        int down = dp[nextRowOffset + j];
                        int right = dp[rowOffset + j + 1];
                        dp[rowOffset + j] = down >= right ? down : right;
                    }
                }
            }

            int oi = 0;
            int nj = 0;
            while (oi < midOld && nj < midNew)
            {
                if (string.Equals(oldLines[prefix + oi], newLines[prefix + nj], StringComparison.Ordinal))
                {
                    ops.Add(new DiffOp(DiffLineKind.Context, prefix + oi + 1, prefix + nj + 1, oldLines[prefix + oi]));
                    oi++;
                    nj++;
                }
                else if (dp[(oi + 1) * cols + nj] >= dp[oi * cols + nj + 1])
                {
                    ops.Add(new DiffOp(DiffLineKind.Removed, prefix + oi + 1, -1, oldLines[prefix + oi]));
                    oi++;
                }
                else
                {
                    ops.Add(new DiffOp(DiffLineKind.Added, -1, prefix + nj + 1, newLines[prefix + nj]));
                    nj++;
                }
            }

            while (oi < midOld)
            {
                ops.Add(new DiffOp(DiffLineKind.Removed, prefix + oi + 1, -1, oldLines[prefix + oi]));
                oi++;
            }

            while (nj < midNew)
            {
                ops.Add(new DiffOp(DiffLineKind.Added, -1, prefix + nj + 1, newLines[prefix + nj]));
                nj++;
            }
        }
        else
        {
            // Bounded fallback for gigantic edits (>1M DP cells) to avoid excessive memory allocation
            for (int i = 0; i < midOld; i++)
            {
                int oldIdx = prefix + i;
                ops.Add(new DiffOp(DiffLineKind.Removed, oldIdx + 1, -1, oldLines[oldIdx]));
            }
            for (int j = 0; j < midNew; j++)
            {
                int newIdx = prefix + j;
                ops.Add(new DiffOp(DiffLineKind.Added, -1, newIdx + 1, newLines[newIdx]));
            }
        }

        for (int s = 0; s < suffix; s++)
        {
            int oldIdx = oldLen - suffix + s;
            int newIdx = newLen - suffix + s;
            ops.Add(new DiffOp(DiffLineKind.Context, oldIdx + 1, newIdx + 1, oldLines[oldIdx]));
        }

        return ops;
    }

    private static void AppendUnifiedHunks(List<DiffLine> output, List<DiffOp> ops, int contextLines)
    {
        int n = ops.Count;
        int idx = 0;

        while (idx < n)
        {
            while (idx < n && ops[idx].Kind == DiffLineKind.Context)
            {
                idx++;
            }
            if (idx >= n) break;

            int hunkStart = Math.Max(0, idx - contextLines);
            int hunkEnd = idx;

            while (hunkEnd < n)
            {
                if (ops[hunkEnd].Kind != DiffLineKind.Context)
                {
                    hunkEnd++;
                    continue;
                }

                int nextChange = hunkEnd;
                while (nextChange < n && ops[nextChange].Kind == DiffLineKind.Context)
                {
                    nextChange++;
                }

                if (nextChange < n && (nextChange - hunkEnd) <= contextLines * 2)
                {
                    hunkEnd = nextChange + 1;
                }
                else
                {
                    hunkEnd = Math.Min(n, hunkEnd + contextLines);
                    break;
                }
            }

            int oldStart = 0;
            int oldCount = 0;
            int newStart = 0;
            int newCount = 0;

            for (int k = hunkStart; k < hunkEnd; k++)
            {
                var op = ops[k];
                if (op.Kind is DiffLineKind.Context or DiffLineKind.Removed)
                {
                    if (oldStart == 0) oldStart = op.OldIndex;
                    oldCount++;
                }
                if (op.Kind is DiffLineKind.Context or DiffLineKind.Added)
                {
                    if (newStart == 0) newStart = op.NewIndex;
                    newCount++;
                }
            }

            if (oldStart == 0 && hunkStart > 0)
            {
                oldStart = Math.Max(0, ops[hunkStart - 1].OldIndex);
            }
            if (newStart == 0 && hunkStart > 0)
            {
                newStart = Math.Max(0, ops[hunkStart - 1].NewIndex);
            }

            output.Add(new DiffLine(
                DiffLineKind.Hunk,
                null,
                null,
                $"@@ -{oldStart},{oldCount} +{newStart},{newCount} @@"));

            for (int k = hunkStart; k < hunkEnd; k++)
            {
                var op = ops[k];
                switch (op.Kind)
                {
                    case DiffLineKind.Context:
                        output.Add(new DiffLine(DiffLineKind.Context, op.OldIndex, op.NewIndex, " " + op.Line));
                        break;
                    case DiffLineKind.Removed:
                        output.Add(new DiffLine(DiffLineKind.Removed, op.OldIndex, null, "-" + op.Line));
                        break;
                    case DiffLineKind.Added:
                        output.Add(new DiffLine(DiffLineKind.Added, null, op.NewIndex, "+" + op.Line));
                        break;
                }
            }

            idx = hunkEnd;
        }
    }

    private static IReadOnlyList<DiffLine> BuildTruncatedLines(
        List<DiffLine> rawLines,
        int maxLines,
        int addedCount,
        int removedCount)
    {
        int take = Math.Max(1, maxLines - 1);
        var capped = new List<DiffLine>(maxLines);
        for (int i = 0; i < take && i < rawLines.Count; i++)
        {
            capped.Add(rawLines[i]);
        }
        capped.Add(new DiffLine(
            DiffLineKind.Header,
            null,
            null,
            $"... (diff truncated at {maxLines} lines; +{addedCount}/-{removedCount} total)"));
        return capped;
    }
}
