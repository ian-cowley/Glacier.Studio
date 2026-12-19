using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.MemEx;
using Glacier.MemEx.Models;
using Glacier.MemEx.Recall;

namespace Glacier.Studio.Services;

public sealed class StudioMemoryTraceRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "raw";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("timestamp_us")]
    public long TimestampUs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;

    [JsonPropertyName("entities")]
    public List<string> Entities { get; set; } = new();

    [JsonPropertyName("breadcrumbs")]
    public List<string> Breadcrumbs { get; set; } = new();

    [JsonPropertyName("base_importance")]
    public float BaseImportance { get; set; } = 1.5f;

    [JsonPropertyName("session_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.Ordinal);
}

[JsonSerializable(typeof(StudioMemoryTraceRecord))]
internal sealed partial class StudioMemoryJsonContext : JsonSerializerContext
{
    internal static StudioMemoryJsonContext Compact { get; } = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    });
}

public sealed record MemoryContextInjection(
    string FormattedContext,
    int EstimatedTokens,
    IReadOnlyList<string> RecalledTraceIds,
    bool IncludedUserMemory,
    bool IncludedWorkspaceMemory)
{
    public static MemoryContextInjection Empty { get; } = new("", 0, Array.Empty<string>(), false, false);
}

public sealed record PastSessionSearchHit(
    string SessionId,
    string Title,
    DateTime UpdatedAt,
    double Score,
    string MatchedSnippet,
    IReadOnlyList<string> MatchedTerms);

public sealed record PastSessionSearchResult(
    IReadOnlyList<PastSessionSearchHit> Hits,
    string FormattedReport);

public sealed record MemoryConsolidationSuggestion(
    int CandidateCount,
    string MarkdownSnippet,
    IReadOnlyList<string> SourceTraceIds);

/// <summary>
/// Cross-session persistent memory service for Glacier.Studio:
/// - Wraps <see cref="MemExEngine"/> (ACT-R decay + FWHT/FP32 vector + HippoRAG CSR + MDL surprisal novelty)
///   backed by source-generated JSONL persistence at <c>&lt;workspace&gt;/.glacier/studio/memex.jsonl</c>.
/// - Manages curated <c>~/.glacier/USER.md</c> and <c>&lt;workspace&gt;/.glacier/studio/MEMORY.md</c>
///   with canonical symlink containment and secret-pattern redaction.
/// - Provides BM25 + recency search across persisted <see cref="StudioSession"/> histories.
/// </summary>
public sealed partial class StudioMemoryService : IDisposable
{
    public const int MaxCuratedFileBytes = 64 * 1024;
    public const int LocalMemExTokenBudget = 250;
    public const int RemoteMemExTokenBudget = 600;
    public const int LocalCuratedCharBudget = 1000;
    public const int RemoteCuratedCharBudget = 2800;
    public const int MaxPastSessionOutputChars = 2500;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> TrivialPings = new(StringComparer.OrdinalIgnoreCase)
    {
        "hi", "hey", "hello", "yo", "ping", "test", "ok", "okay", "thanks", "thank you", "thx", "yes", "no", "cool", "nice", "bye"
    };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "that", "this", "with", "from", "have", "what", "when", "where",
        "which", "their", "there", "these", "those", "about", "would", "could", "should", "into",
        "your", "they", "them", "then", "than", "also", "just", "only", "some", "more", "most",
        "very", "much", "make", "made", "like", "need", "want", "please", "help", "give", "show",
        "will", "been", "being", "were", "here", "over", "under", "after", "before", "between",
        "through", "during", "each", "other", "such", "both", "same", "well", "back", "still",
        "user", "assistant", "session", "memory", "file", "files", "code", "project"
    };

    private static readonly HashSet<string> ShortDomainKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "c#", "c++", "f#", "gpu", "cpu", "npu", "mcp", "sql", "css", "aot", "rag", "llm", "api", "cli", "git", "ssh", "tls", "sse"
    };

    private static readonly (Regex Pattern, string Replacement)[] SecretRedactionRules =
    [
        (new Regex(@"-----BEGIN [A-Z0-9 ]+ PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]+ PRIVATE KEY-----", RegexOptions.Compiled), "[REDACTED_PRIVATE_KEY]"),
        (new Regex(@"\bsk-(?:proj-|ant-|live-|test-)?[A-Za-z0-9_\-]{20,}\b", RegexOptions.Compiled), "[REDACTED_API_KEY]"),
        (new Regex(@"\bAIza[0-9A-Za-z\-_]{30,}\b", RegexOptions.Compiled), "[REDACTED_API_KEY]"),
        (new Regex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b", RegexOptions.Compiled), "[REDACTED_TOKEN]"),
        (new Regex(@"\bxox[baprs]-[A-Za-z0-9\-]{16,}\b", RegexOptions.Compiled), "[REDACTED_TOKEN]"),
        (new Regex(@"\bAKIA[0-9A-Z]{16}\b", RegexOptions.Compiled), "[REDACTED_AWS_KEY]"),
        (new Regex(@"(?i)\b(Bearer)\s+[A-Za-z0-9\-_\.=]{20,}", RegexOptions.Compiled), "$1 [REDACTED_TOKEN]"),
        (new Regex(@"(?i)(^|[^A-Za-z0-9])([A-Za-z0-9_]*?(?:api[_-]?key|secret|password|passwd|passphrase|access[_-]?token|auth[_-]?token|private[_-]?key))\s*[:=]\s*[""']?([A-Za-z0-9\-_\.=+/]{12,})[""']?", RegexOptions.Compiled), "$1$2=[REDACTED_SECRET]")
    ];

    private readonly object _sync = new();
    private readonly string _userHomeDir;
    private bool _enableNpuEmbeddings;
    private string? _npuEndpoint;
    private string? _npuModelId;
    private HttpClient? _npuHttpClient;
    private readonly List<StudioMemoryTraceRecord> _records = new();
    private readonly Dictionary<string, StudioMemoryTraceRecord> _recordById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recentTurnFingerprints = new(StringComparer.Ordinal);

    private string _workspaceRoot;
    private string _memExStorePath;
    private string _workspaceMemoryPath;
    private MemExEngine _engine;
    private bool _disposed;

    public StudioMemoryService(
        string? workspaceRoot = null,
        string? userHomeDirectory = null,
        bool enableNpuEmbeddings = false,
        bool loadFromDisk = true)
    {
        _userHomeDir = !string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Path.GetFullPath(userHomeDirectory)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _enableNpuEmbeddings = enableNpuEmbeddings;

        _workspaceRoot = NormalizeWorkspaceRoot(workspaceRoot);
        _memExStorePath = Path.Combine(_workspaceRoot, ".glacier", "studio", "memex.jsonl");
        _workspaceMemoryPath = Path.Combine(_workspaceRoot, ".glacier", "studio", "MEMORY.md");
        _engine = CreateEngine(_enableNpuEmbeddings);

        if (loadFromDisk)
        {
            LoadFromDiskLocked();
        }
    }

    public string WorkspaceRoot
    {
        get { lock (_sync) return _workspaceRoot; }
    }

    public string GlobalGlacierDir => Path.Combine(_userHomeDir, ".glacier");
    public string GlobalUserMemoryPath => Path.Combine(GlobalGlacierDir, "USER.md");

    public string WorkspaceMemoryPath
    {
        get { lock (_sync) return _workspaceMemoryPath; }
    }

    public string MemExStorePath
    {
        get { lock (_sync) return _memExStorePath; }
    }

    public int TraceCount
    {
        get
        {
            lock (_sync)
            {
                return _records.Count;
            }
        }
    }

    public bool IsUsingNpuEmbeddings
    {
        get
        {
            lock (_sync)
            {
                return _engine.IsUsingNpuEmbeddings;
            }
        }
    }

    public string ActiveEmbeddingModelId
    {
        get
        {
            lock (_sync)
            {
                return _engine.ActiveEmbeddingModelId ?? "fast-hash";
            }
        }
    }

    public Task<bool> TryConfigureNpuEmbeddingsAsync(
        string? npuEndpoint,
        string? preferredModelId = null,
        CancellationToken ct = default)
        => TryConfigureNpuEmbeddingsAsync(npuEndpoint, preferredModelId, httpClient: null, ct);

    internal async Task<bool> TryConfigureNpuEmbeddingsAsync(
        string? npuEndpoint,
        string? preferredModelId,
        HttpClient? httpClient,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(npuEndpoint))
        {
            List<StudioMemoryTraceRecord> snapshotForHash;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _enableNpuEmbeddings = false;
                _npuEndpoint = null;
                _npuModelId = null;
                _npuHttpClient = null;
                if (!_engine.IsUsingNpuEmbeddings)
                {
                    return false;
                }
                snapshotForHash = _records.ToList();
                var hashEngine = CreateEngine(enableNpuEmbeddings: false);
                foreach (var rec in snapshotForHash)
                {
                    hashEngine.StoreTrace(ToEpisodicTrace(rec));
                }
                _engine.Dispose();
                _engine = hashEngine;
            }
            return false;
        }

        string trimmedEndpoint = npuEndpoint.Trim();
        // Only pin preferredModelId if it actually looks like an embedding model; otherwise let MemExEngine select
        // an embedding-capable model from /v1/models and verify /v1/embeddings dimensions before swapping.
        string? effectiveModelId = !string.IsNullOrWhiteSpace(preferredModelId) &&
            preferredModelId.Contains("embed", StringComparison.OrdinalIgnoreCase)
            ? preferredModelId.Trim()
            : null;

        string wsSnapshot;
        List<StudioMemoryTraceRecord> recordsSnapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            wsSnapshot = _workspaceRoot;
            recordsSnapshot = _records.ToList();
        }

        var candidateEngine = CreateEngine(
            enableNpuEmbeddings: true,
            embeddingEndpoint: trimmedEndpoint,
            embeddingModelId: effectiveModelId,
            httpClient: httpClient);

        try
        {
            bool npuReady = await candidateEngine.InitializeEmbeddingsAsync(ct).ConfigureAwait(false);
            if (!npuReady || !candidateEngine.IsUsingNpuEmbeddings)
            {
                candidateEngine.Dispose();
                return false;
            }

            foreach (var rec in recordsSnapshot)
            {
                ct.ThrowIfCancellationRequested();
                await candidateEngine.StoreTraceAsync(ToEpisodicTrace(rec), ct).ConfigureAwait(false);
            }

            if (!candidateEngine.IsUsingNpuEmbeddings)
            {
                candidateEngine.Dispose();
                return false;
            }

            List<StudioMemoryTraceRecord> concurrentDelta;
            lock (_sync)
            {
                if (_disposed || !string.Equals(_workspaceRoot, wsSnapshot, StringComparison.OrdinalIgnoreCase))
                {
                    candidateEngine.Dispose();
                    return false;
                }

                var seededIds = new HashSet<string>(recordsSnapshot.Select(r => r.Id), StringComparer.Ordinal);
                concurrentDelta = _records.Where(r => !seededIds.Contains(r.Id)).ToList();
            }

            foreach (var extra in concurrentDelta)
            {
                ct.ThrowIfCancellationRequested();
                await candidateEngine.StoreTraceAsync(ToEpisodicTrace(extra), ct).ConfigureAwait(false);
            }

            lock (_sync)
            {
                if (_disposed || !string.Equals(_workspaceRoot, wsSnapshot, StringComparison.OrdinalIgnoreCase))
                {
                    candidateEngine.Dispose();
                    return false;
                }

                _enableNpuEmbeddings = true;
                _npuEndpoint = trimmedEndpoint;
                _npuModelId = effectiveModelId;
                _npuHttpClient = httpClient;
                _engine.Dispose();
                _engine = candidateEngine;
                return true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            candidateEngine.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[StudioMemoryService] NPU embedding initialization failed, keeping FastHash fallback: {ex.Message}");
            candidateEngine.Dispose();
            return false;
        }
    }

    public MemoryConsolidationSuggestion BuildConsolidationSuggestion(int maxCandidates = 12)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int bounded = Math.Clamp(maxCandidates, 1, 50);
        MemExEngine engineSnapshot;
        lock (_sync)
        {
            engineSnapshot = _engine;
        }

        if (engineSnapshot.Count == 0)
        {
            return new MemoryConsolidationSuggestion(0, string.Empty, Array.Empty<string>());
        }

        var ranked = engineSnapshot.RankConsolidationByInformationGain(maxCount: bounded);
        if (ranked.Count == 0)
        {
            return new MemoryConsolidationSuggestion(0, string.Empty, Array.Empty<string>());
        }

        var existingLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (TryReadWorkspaceMemory(out string existingMd, out _) && !string.IsNullOrWhiteSpace(existingMd))
        {
            foreach (string rawLine in existingMd.Split('\n'))
            {
                string norm = NormalizeConsolidationKey(rawLine);
                if (!string.IsNullOrEmpty(norm))
                {
                    existingLines.Add(norm);
                }
            }
        }

        var bullets = new List<string>(ranked.Count);
        var sourceIds = new List<string>(ranked.Count);
        var seenBullets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in ranked)
        {
            string distilled = DistillTraceForMemory(item.Trace.Content);
            string redacted = RedactSecrets(distilled, out _);
            if (string.IsNullOrWhiteSpace(redacted))
                continue;

            string normKey = NormalizeConsolidationKey(redacted);
            if (existingLines.Contains(normKey) || !seenBullets.Add(normKey))
                continue;

            string tag = item.Trace.Breadcrumbs.Count > 0
                ? string.Join(" > ", item.Trace.Breadcrumbs.Take(3))
                : "Trace";
            bullets.Add($"- [{tag}] {redacted}");
            sourceIds.Add(item.Trace.Id);
        }

        if (bullets.Count == 0)
        {
            return new MemoryConsolidationSuggestion(0, string.Empty, Array.Empty<string>());
        }

        string dateLabel = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sb = new StringBuilder(bullets.Count * 128 + 64);
        sb.AppendLine($"## Consolidated Insights ({dateLabel})");
        foreach (string b in bullets)
        {
            sb.AppendLine(b);
        }

        string finalSnippet = RedactSecrets(sb.ToString().TrimEnd(), out _);
        return new MemoryConsolidationSuggestion(bullets.Count, finalSnippet, sourceIds);
    }

    private static string DistillTraceForMemory(string rawContent)
    {
        string clean = NormalizeWhitespace(rawContent);
        if (string.IsNullOrEmpty(clean)) return string.Empty;

        // Strip raw turn wrapper noise if present so MEMORY.md stays crisp
        if (clean.Contains(" | Assistant: ", StringComparison.Ordinal))
        {
            int idx = clean.IndexOf(" | Assistant: ", StringComparison.Ordinal);
            string assistantPart = clean[(idx + " | Assistant: ".Length)..].Trim();
            if (assistantPart.Length >= 24)
            {
                return Truncate(assistantPart, 240);
            }
        }

        return Truncate(clean, 240);
    }

    private static string NormalizeConsolidationKey(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith("- ", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..].Trim();
        }
        if (trimmed.StartsWith('['))
        {
            int close = trimmed.IndexOf(']');
            if (close > 0 && close + 1 < trimmed.Length)
            {
                trimmed = trimmed[(close + 1)..].Trim();
            }
        }
        return NormalizeWhitespace(trimmed);
    }

    public void SetWorkspaceRoot(string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return;

        string normalized = Path.GetFullPath(workspaceRoot);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.Equals(_workspaceRoot, normalized, StringComparison.OrdinalIgnoreCase))
                return;

            _workspaceRoot = normalized;
            _memExStorePath = Path.Combine(_workspaceRoot, ".glacier", "studio", "memex.jsonl");
            _workspaceMemoryPath = Path.Combine(_workspaceRoot, ".glacier", "studio", "MEMORY.md");

            _records.Clear();
            _recordById.Clear();
            _recentTurnFingerprints.Clear();
            _engine.Dispose();
            _engine = CreateEngine(_enableNpuEmbeddings, _npuEndpoint, _npuModelId, _npuHttpClient);

            LoadFromDiskLocked();
        }
    }

    public static string RedactSecrets(string? input) => RedactSecrets(input, out _);

    public static string RedactSecrets(string? input, out bool redactedAny)
    {
        redactedAny = false;
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string current = input;
        foreach (var (pattern, replacement) in SecretRedactionRules)
        {
            string updated = pattern.Replace(current, replacement);
            if (!string.Equals(updated, current, StringComparison.Ordinal))
            {
                redactedAny = true;
                current = updated;
            }
        }
        return current;
    }

    public static bool IsTrivialPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return true;
        string trimmed = prompt.Trim();
        if (trimmed.StartsWith('/')) return true;
        string clean = trimmed.TrimEnd('!', '?', '.', ',');
        if (clean.Length < 4) return true;
        return TrivialPings.Contains(clean);
    }

    public bool TryReadUserMemory(out string content, out string error)
    {
        content = string.Empty;
        if (!TryResolveGlobalUserMemoryPath(out string safePath, out error))
            return false;

        return TryReadBoundedTextFile(safePath, MaxCuratedFileBytes, out content, out error);
    }

    public bool TryWriteUserMemory(string content, out bool secretsRedacted, out string error)
    {
        secretsRedacted = false;
        if (!TryResolveGlobalUserMemoryPath(out string safePath, out error))
            return false;

        string sanitized = RedactSecrets(content ?? string.Empty, out secretsRedacted);
        if (Encoding.UTF8.GetByteCount(sanitized) > MaxCuratedFileBytes)
        {
            error = $"USER.md exceeds the {MaxCuratedFileBytes / 1024} KB safety limit.";
            return false;
        }

        AtomicWriteAllText(safePath, sanitized);
        error = string.Empty;
        return true;
    }

    public bool TryReadWorkspaceMemory(out string content, out string error)
    {
        content = string.Empty;
        string wsRoot;
        lock (_sync)
        {
            wsRoot = _workspaceRoot;
        }

        if (!GlacierAgentEngine.TryResolveWorkspacePath(".glacier/studio/MEMORY.md", wsRoot, allowEmptyAsRoot: false, out string primaryPath, out error))
            return false;

        if (File.Exists(primaryPath))
        {
            return TryReadBoundedTextFile(primaryPath, MaxCuratedFileBytes, out content, out error);
        }

        // Optional read-only fallback if repo has a root MEMORY.md
        if (GlacierAgentEngine.TryResolveWorkspacePath("MEMORY.md", wsRoot, allowEmptyAsRoot: false, out string rootFallbackPath, out _)
            && File.Exists(rootFallbackPath))
        {
            return TryReadBoundedTextFile(rootFallbackPath, MaxCuratedFileBytes, out content, out error);
        }

        error = string.Empty;
        return true;
    }

    public bool TryWriteWorkspaceMemory(string content, out bool secretsRedacted, out string error)
    {
        secretsRedacted = false;
        string wsRoot;
        lock (_sync)
        {
            wsRoot = _workspaceRoot;
        }

        if (!GlacierAgentEngine.TryResolveWorkspacePath(".glacier/studio/MEMORY.md", wsRoot, allowEmptyAsRoot: false, out string safePath, out error))
            return false;

        string sanitized = RedactSecrets(content ?? string.Empty, out secretsRedacted);
        if (Encoding.UTF8.GetByteCount(sanitized) > MaxCuratedFileBytes)
        {
            error = $"MEMORY.md exceeds the {MaxCuratedFileBytes / 1024} KB safety limit.";
            return false;
        }

        AtomicWriteAllText(safePath, sanitized);
        error = string.Empty;
        return true;
    }

    public async Task<MemoryContextInjection> BuildTurnOneMemoryContextAsync(
        string userPrompt,
        bool isLocalModel,
        int sessionMessageCount,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Only inject cross-session memory on Turn 1 (first user prompt) and never on trivial pings/slash commands
        if (sessionMessageCount > 2 || IsTrivialPrompt(userPrompt))
        {
            return MemoryContextInjection.Empty;
        }

        int curatedBudget = isLocalModel ? LocalCuratedCharBudget : RemoteCuratedCharBudget;
        int memExBudget = isLocalModel ? LocalMemExTokenBudget : RemoteMemExTokenBudget;

        string userMd = TryReadUserMemory(out string uText, out _) ? uText.Trim() : string.Empty;
        string workspaceMd = TryReadWorkspaceMemory(out string wText, out _) ? wText.Trim() : string.Empty;

        var sb = new StringBuilder(1024);
        bool includedUser = false;
        bool includedWorkspace = false;

        if (!string.IsNullOrWhiteSpace(userMd) || !string.IsNullOrWhiteSpace(workspaceMd))
        {
            int userCap = isLocalModel ? 400 : 1200;
            int wsCap = Math.Max(200, curatedBudget - Math.Min(userMd.Length, userCap));

            if (!string.IsNullOrWhiteSpace(userMd))
            {
                includedUser = true;
                sb.AppendLine("### Global User Preferences (`USER.md`)");
                sb.AppendLine(TruncateOnLineBoundary(userMd, userCap));
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(workspaceMd))
            {
                includedWorkspace = true;
                sb.AppendLine("### Workspace Memory (`MEMORY.md`)");
                sb.AppendLine(TruncateOnLineBoundary(workspaceMd, wsCap));
                sb.AppendLine();
            }
        }

        var recalledIds = new List<string>();
        MemExEngine engineSnapshot;
        lock (_sync)
        {
            engineSnapshot = _engine;
        }

        if (engineSnapshot.Count > 0)
        {
            var queryEntities = ExtractEntities(userPrompt);
            var queryKeywords = ExtractSignificantTokens(userPrompt);

            MemoryQueryResult queryRes = await engineSnapshot.QueryAsync(
                queryText: userPrompt,
                queryEntities: queryEntities.Count > 0 ? queryEntities : null,
                maxTokens: Math.Max(memExBudget * 3, 900),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (queryRes.SelectedTraces.Count > 0)
            {
                var queryEntitySet = new HashSet<string>(queryEntities, StringComparer.OrdinalIgnoreCase);
                var filtered = new List<EpisodicTrace>();
                int runningChars = 0;
                int maxMemChars = memExBudget * 4;

                foreach (EpisodicTrace trace in queryRes.SelectedTraces)
                {
                    bool isGlobalPref = trace.Breadcrumbs.Any(b => b.Equals("GlobalPreference", StringComparison.OrdinalIgnoreCase));
                    bool entityMatch = trace.Entities.Any(e => queryEntitySet.Contains(e));
                    int keywordOverlap = CountKeywordOverlap(trace.Content, queryKeywords);

                    if (!isGlobalPref && !entityMatch && keywordOverlap < 2)
                    {
                        continue;
                    }

                    int estLen = trace.Content.Length + 48;
                    if (filtered.Count > 0 && runningChars + estLen > maxMemChars)
                    {
                        continue;
                    }

                    filtered.Add(trace);
                    recalledIds.Add(trace.Id);
                    runningChars += estLen;
                    if (filtered.Count >= (isLocalModel ? 3 : 5))
                        break;
                }

                if (filtered.Count > 0)
                {
                    sb.AppendLine("### Recalled Episodic Memory (`Glacier.MemEx`)");
                    for (int i = 0; i < filtered.Count; i++)
                    {
                        EpisodicTrace t = filtered[i];
                        string tag = t.Breadcrumbs.Count > 0 ? string.Join(" > ", t.Breadcrumbs) : "Trace";
                        sb.AppendLine($"- [{tag}] {Truncate(t.Content, isLocalModel ? 240 : 420)}");
                    }
                }
            }
        }

        string formatted = sb.ToString().Trim();
        if (string.IsNullOrEmpty(formatted))
        {
            return MemoryContextInjection.Empty;
        }

        int estTokens = EstimateTokens(formatted);
        return new MemoryContextInjection(formatted, estTokens, recalledIds, includedUser, includedWorkspace);
    }

    public async Task<StudioMemoryTraceRecord?> CaptureTurnAsync(
        string sessionId,
        string userText,
        string assistantText,
        IReadOnlyList<string>? toolNames = null,
        string? recentToolSummary = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        string userClean = RedactSecrets(NormalizeWhitespace(userText), out _);
        string assistantClean = RedactSecrets(NormalizeWhitespace(StripThinkBlocks(assistantText)), out _);
        string toolSummaryClean = RedactSecrets(NormalizeWhitespace(recentToolSummary ?? string.Empty), out _);
        IReadOnlyList<string> tools = toolNames ?? Array.Empty<string>();
        bool hasTools = tools.Count > 0 || !string.IsNullOrWhiteSpace(toolSummaryClean);

        if (IsTrivialPrompt(userClean) && !hasTools)
            return null;

        if (string.IsNullOrWhiteSpace(assistantClean) && !hasTools)
            return null;

        if (userClean.Length < 8 && assistantClean.Length < 24 && !hasTools)
            return null;

        string fingerprint = ComputeFingerprint($"{sessionId}|{userClean}|{assistantClean}");
        lock (_sync)
        {
            if (!_recentTurnFingerprints.Add(fingerprint))
                return null;

            if (_recentTurnFingerprints.Count > 512)
            {
                _recentTurnFingerprints.Clear();
                _recentTurnFingerprints.Add(fingerprint);
            }
        }

        var sb = new StringBuilder(512);
        sb.Append("User: ").Append(Truncate(userClean, 220));
        if (tools.Count > 0)
        {
            sb.Append(" | Tools: ").Append(string.Join(", ", tools.Distinct(StringComparer.OrdinalIgnoreCase).Take(6)));
        }
        if (!string.IsNullOrWhiteSpace(toolSummaryClean))
        {
            sb.Append(" | ToolOutcome: ").Append(Truncate(toolSummaryClean, 160));
        }
        if (!string.IsNullOrWhiteSpace(assistantClean))
        {
            sb.Append(" | Assistant: ").Append(Truncate(assistantClean, 280));
        }

        string content = sb.ToString();
        MemExEngine engineSnapshot;
        lock (_sync)
        {
            engineSnapshot = _engine;
        }

        if (engineSnapshot.Count > 0)
        {
            NoveltyScoreResult novelty = engineSnapshot.EvaluateNovelty(new EpisodicTrace
            {
                Id = "capture-preview",
                Content = content
            });
            if (!novelty.IsNovel)
                return null;
        }

        var entities = ExtractEntities($"{userClean} {assistantClean} {toolSummaryClean}");
        foreach (string tool in tools.Take(4))
        {
            if (!string.IsNullOrWhiteSpace(tool) && !entities.Contains(tool, StringComparer.OrdinalIgnoreCase))
            {
                entities.Add(tool);
            }
        }

        string shortSess = !string.IsNullOrWhiteSpace(sessionId) && sessionId.Length >= 8
            ? sessionId[..8]
            : (string.IsNullOrWhiteSpace(sessionId) ? "studio" : sessionId);
        string category = ClassifyCategory(userClean, assistantClean, toolSummaryClean, hasTools);
        float importance = ScoreImportance(userClean, assistantClean, toolSummaryClean, hasTools);

        var record = new StudioMemoryTraceRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = "raw",
            Content = content,
            TimestampUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L,
            Entities = entities,
            Breadcrumbs = new List<string> { "Session", shortSess, category },
            BaseImportance = importance,
            SessionId = sessionId,
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = "raw",
                ["session_id"] = sessionId
            }
        };

        await StoreRecordAsync(record, appendOnly: true, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<StudioMemoryTraceRecord> RememberAsync(
        string content,
        IReadOnlyList<string>? entities = null,
        IReadOnlyList<string>? breadcrumbs = null,
        float importance = 3.5f,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(content))
            throw new ArgumentException("Memory content cannot be empty.", nameof(content));

        string clean = RedactSecrets(content.Trim(), out _);
        var finalEntities = entities is { Count: > 0 }
            ? entities.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList()
            : ExtractEntities(clean);
        var finalBreadcrumbs = breadcrumbs is { Count: > 0 }
            ? breadcrumbs.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).Take(6).ToList()
            : new List<string> { "Manual", "Memory" };

        var record = new StudioMemoryTraceRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = "curated",
            Content = clean,
            TimestampUs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L,
            Entities = finalEntities,
            Breadcrumbs = finalBreadcrumbs,
            BaseImportance = Math.Clamp(importance, 0.5f, 5.0f),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = "curated",
                ["source"] = "manual"
            }
        };

        await StoreRecordAsync(record, appendOnly: true, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public IReadOnlyList<StudioMemoryTraceRecord> ListTraces(string? query = null, int limit = 100)
    {
        int clamped = Math.Clamp(limit, 1, 500);
        lock (_sync)
        {
            IEnumerable<StudioMemoryTraceRecord> seq = _records.AsEnumerable().Reverse();
            if (!string.IsNullOrWhiteSpace(query))
            {
                string q = query.Trim();
                seq = seq.Where(r =>
                    r.Content.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    r.Entities.Any(e => e.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    r.Breadcrumbs.Any(b => b.Contains(q, StringComparison.OrdinalIgnoreCase)));
            }
            return seq.Take(clamped).ToList();
        }
    }

    public bool ForgetTrace(string traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId)) return false;
        string key = traceId.Trim();

        lock (_sync)
        {
            if (!_recordById.TryGetValue(key, out var target))
            {
                if (key.Length >= 6)
                {
                    var matches = _records.Where(r => r.Id.StartsWith(key, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (matches.Count == 1) target = matches[0];
                }
            }

            if (target == null) return false;

            _records.Remove(target);
            _recordById.Remove(target.Id);
            _engine.PruneTraces(new[] { target.Id });
            SaveAllAtomicLocked();
            return true;
        }
    }

    public int ClearWorkspaceTraces()
    {
        lock (_sync)
        {
            int count = _records.Count;
            if (count == 0) return 0;

            var ids = _records.Select(r => r.Id).ToList();
            _records.Clear();
            _recordById.Clear();
            _recentTurnFingerprints.Clear();
            _engine.PruneTraces(ids);
            SaveAllAtomicLocked();
            return count;
        }
    }

    public PastSessionSearchResult SearchPastSessions(
        IReadOnlyList<StudioSession> sessions,
        string query,
        string? excludeSessionId = null,
        int maxResults = 5,
        int maxOutputChars = MaxPastSessionOutputChars)
    {
        if (sessions == null || sessions.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return new PastSessionSearchResult(Array.Empty<PastSessionSearchHit>(), "No matching past sessions found.");
        }

        int clampedMax = Math.Clamp(maxResults, 1, 15);
        int clampedChars = Math.Clamp(maxOutputChars, 250, MaxPastSessionOutputChars);
        string cleanQuery = query.Trim();
        List<string> queryTerms = TokenizeSearchTerms(cleanQuery);
        if (queryTerms.Count == 0)
        {
            queryTerms = new List<string> { cleanQuery.ToLowerInvariant() };
        }

        // Build per-session searchable corpus
        var docs = new List<(StudioSession Session, string Corpus, Dictionary<string, int> Tf, int DocLen)>(sessions.Count);
        var df = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in sessions)
        {
            if (!string.IsNullOrWhiteSpace(excludeSessionId) &&
                string.Equals(s.Id, excludeSessionId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string corpus = BuildSessionSearchCorpus(s);
            if (string.IsNullOrWhiteSpace(corpus)) continue;

            var terms = TokenizeSearchTerms(corpus);
            var tf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in terms)
            {
                tf[t] = tf.TryGetValue(t, out int c) ? c + 1 : 1;
            }
            foreach (var uniqueTerm in tf.Keys)
            {
                df[uniqueTerm] = df.TryGetValue(uniqueTerm, out int c) ? c + 1 : 1;
            }
            docs.Add((s, corpus, tf, Math.Max(1, terms.Count)));
        }

        if (docs.Count == 0)
        {
            return new PastSessionSearchResult(Array.Empty<PastSessionSearchHit>(), "No past sessions available to search.");
        }

        double avgDocLen = docs.Average(d => d.DocLen);
        const double k1 = 1.5;
        const double b = 0.75;
        DateTime now = DateTime.Now;
        var hits = new List<PastSessionSearchHit>();

        foreach (var doc in docs)
        {
            double bm25 = 0.0;
            var matchedTerms = new List<string>();
            foreach (string qt in queryTerms)
            {
                if (!doc.Tf.TryGetValue(qt, out int termFreq) || termFreq <= 0)
                    continue;

                matchedTerms.Add(qt);
                int docFreq = df.TryGetValue(qt, out int dVal) ? dVal : 1;
                double idf = Math.Log(1.0 + (docs.Count - docFreq + 0.5) / (docFreq + 0.5));
                double denom = termFreq + k1 * (1.0 - b + b * (doc.DocLen / Math.Max(1.0, avgDocLen)));
                bm25 += idf * ((termFreq * (k1 + 1.0)) / Math.Max(0.0001, denom));
            }

            bool exactPhrase = doc.Corpus.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase);
            bool titleMatch = doc.Session.Title.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase);

            if (bm25 <= 0.0 && !exactPhrase && !titleMatch)
                continue;

            double ageHours = Math.Max(0.0, (now - doc.Session.UpdatedAt).TotalHours);
            double recencyBoost = 1.0 / (1.0 + Math.Log10(1.0 + ageHours));
            double totalScore = bm25 + (exactPhrase ? 1.5 : 0.0) + (titleMatch ? 2.0 : 0.0) + (recencyBoost * 0.35);

            string snippet = ExtractBestSnippet(doc.Session, queryTerms, cleanQuery, maxSnippetChars: 240);
            hits.Add(new PastSessionSearchHit(
                doc.Session.Id,
                doc.Session.Title,
                doc.Session.UpdatedAt,
                Math.Round(totalScore, 4),
                snippet,
                matchedTerms));
        }

        hits.Sort((a, c) =>
        {
            int cmp = c.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : c.UpdatedAt.CompareTo(a.UpdatedAt);
        });

        var topHits = hits.Take(clampedMax).ToList();
        if (topHits.Count == 0)
        {
            return new PastSessionSearchResult(topHits, $"No past sessions matched \"{cleanQuery}\".");
        }

        var reportSb = new StringBuilder(512);
        reportSb.AppendLine($"Past Session Matches for \"{cleanQuery}\" ({topHits.Count} of {hits.Count}):");
        foreach (var h in topHits)
        {
            string line = $"- [{h.SessionId}] {h.Title} ({h.UpdatedAt:yyyy-MM-dd HH:mm}): {h.MatchedSnippet}";
            if (reportSb.Length + line.Length + 2 > clampedChars)
            {
                break;
            }
            reportSb.AppendLine(line);
        }

        string report = reportSb.ToString().TrimEnd();
        if (report.Length > clampedChars)
        {
            report = report[..(clampedChars - 3)] + "...";
        }

        return new PastSessionSearchResult(topHits, report);
    }

    public bool TryResolveGlobalUserMemoryPath(out string safePath, out string error)
    {
        safePath = string.Empty;
        error = string.Empty;
        try
        {
            string homeCanonical = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(_userHomeDir));
            string glacierDirCanonical = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(GlobalGlacierDir));
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!glacierDirCanonical.StartsWith(homeCanonical + Path.DirectorySeparatorChar, cmp))
            {
                error = $"Error: Global .glacier directory '{GlobalGlacierDir}' escapes user home '{_userHomeDir}'.";
                return false;
            }

            string rawTarget = Path.Combine(glacierDirCanonical, "USER.md");
            string canonicalTarget = Path.TrimEndingDirectorySeparator(GlacierAgentEngine.ResolveCanonicalPath(rawTarget));

            string expectedExact = Path.Combine(glacierDirCanonical, "USER.md");
            if (!canonicalTarget.Equals(expectedExact, cmp))
            {
                error = $"Error: Global USER.md target '{rawTarget}' escapes '{glacierDirCanonical}'.";
                return false;
            }

            safePath = canonicalTarget;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error resolving global USER.md path: {ex.Message}";
            return false;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _engine.Dispose();
        }
    }

    private static string NormalizeWorkspaceRoot(string? workspaceRoot)
    {
        string raw = !string.IsNullOrWhiteSpace(workspaceRoot)
            ? workspaceRoot
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();
        return Path.GetFullPath(raw);
    }

    private static MemExEngine CreateEngine(
        bool enableNpuEmbeddings,
        string? embeddingEndpoint = null,
        string? embeddingModelId = null,
        HttpClient? httpClient = null) =>
        new(new MemExOptions
        {
            EnableNpuEmbeddings = enableNpuEmbeddings,
            EmbeddingEndpoint = embeddingEndpoint,
            EmbeddingModelId = embeddingModelId,
            HttpClient = httpClient,
            ProbeTimeout = enableNpuEmbeddings ? TimeSpan.FromMilliseconds(500) : null,
            EmbeddingTimeout = enableNpuEmbeddings ? TimeSpan.FromSeconds(5) : null,
            AutoEmbedMissingVectors = true,
            FallbackHashDimensions = 384,
            MaxPromptTokens = RemoteMemExTokenBudget,
            WeightDecay = 0.25f,
            WeightVector = 0.40f,
            WeightGraph = 0.20f,
            WeightImportance = 0.15f,
            FoldDeepSubtrees = false,
            EnableSurprisalNoveltyScoring = true
        });

    private async Task StoreRecordAsync(StudioMemoryTraceRecord record, bool appendOnly, CancellationToken cancellationToken)
    {
        MemExEngine engineSnapshot;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            engineSnapshot = _engine;
        }

        if (!TryResolveMemExStorePathLocked(out string safeStorePath, out string pathErr))
        {
            throw new UnauthorizedAccessException(pathErr);
        }

        await engineSnapshot.StoreTraceAsync(ToEpisodicTrace(record), cancellationToken).ConfigureAwait(false);

        lock (_sync)
        {
            if (_disposed) return;
            if (!TryResolveMemExStorePathLocked(out safeStorePath, out pathErr))
            {
                throw new UnauthorizedAccessException(pathErr);
            }

            _records.Add(record);
            _recordById[record.Id] = record;

            if (appendOnly)
            {
                AppendSingleLocked(safeStorePath, record);
            }
            else
            {
                SaveAllAtomicLocked(safeStorePath);
            }
        }
    }

    private bool TryResolveMemExStorePathLocked(out string safePath, out string error) =>
        GlacierAgentEngine.TryResolveWorkspacePath(".glacier/studio/memex.jsonl", _workspaceRoot, allowEmptyAsRoot: false, out safePath, out error);

    private void LoadFromDiskLocked()
    {
        if (!TryResolveMemExStorePathLocked(out string safeStorePath, out string pathErr))
        {
            Trace.TraceWarning($"[StudioMemoryService] {pathErr}");
            return;
        }

        if (!File.Exists(safeStorePath))
            return;

        foreach (string line in File.ReadLines(safeStorePath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var rec = JsonSerializer.Deserialize(line, StudioMemoryJsonContext.Compact.StudioMemoryTraceRecord);
                if (rec == null || string.IsNullOrWhiteSpace(rec.Content)) continue;

                rec.Entities ??= new List<string>();
                rec.Breadcrumbs ??= new List<string>();
                rec.Metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);

                _records.Add(rec);
                _recordById[rec.Id] = rec;
                _engine.StoreTrace(ToEpisodicTrace(rec));
            }
            catch (JsonException ex)
            {
                Trace.TraceWarning($"[StudioMemoryService] Skipped malformed memex line: {ex.Message}");
            }
        }
    }

    private static void AppendSingleLocked(string safeStorePath, StudioMemoryTraceRecord record)
    {
        string? dir = Path.GetDirectoryName(safeStorePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string line = JsonSerializer.Serialize(record, StudioMemoryJsonContext.Compact.StudioMemoryTraceRecord) + "\n";
        File.AppendAllText(safeStorePath, line, Utf8NoBom);
    }

    private void SaveAllAtomicLocked(string? preResolvedPath = null)
    {
        string safeStorePath;
        if (!string.IsNullOrEmpty(preResolvedPath))
        {
            safeStorePath = preResolvedPath;
        }
        else if (!TryResolveMemExStorePathLocked(out safeStorePath, out string pathErr))
        {
            throw new UnauthorizedAccessException(pathErr);
        }

        var sb = new StringBuilder(_records.Count * 256);
        foreach (var rec in _records)
        {
            sb.AppendLine(JsonSerializer.Serialize(rec, StudioMemoryJsonContext.Compact.StudioMemoryTraceRecord));
        }
        AtomicWriteAllText(safeStorePath, sb.ToString());
    }

    private static EpisodicTrace ToEpisodicTrace(StudioMemoryTraceRecord rec) =>
        new()
        {
            Id = rec.Id,
            Content = rec.Content,
            TimestampUs = rec.TimestampUs,
            Entities = new List<string>(rec.Entities),
            Breadcrumbs = new List<string>(rec.Breadcrumbs),
            BaseImportance = Math.Clamp(rec.BaseImportance, 0.1f, 5.0f),
            Metadata = new Dictionary<string, string>(rec.Metadata, StringComparer.Ordinal)
        };

    internal static void AtomicWriteAllText(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                writer.Write(content);
                writer.Flush();
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            throw;
        }
    }

    private static bool TryReadBoundedTextFile(string path, int maxBytes, out string content, out string error)
    {
        content = string.Empty;
        error = string.Empty;
        try
        {
            if (!File.Exists(path)) return true;
            var info = new FileInfo(path);
            if (info.Length > maxBytes)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] buf = new byte[maxBytes];
                int read = fs.Read(buf, 0, buf.Length);
                content = Encoding.UTF8.GetString(buf, 0, read);
                return true;
            }
            content = File.ReadAllText(path, Encoding.UTF8);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Error reading '{path}': {ex.Message}";
            return false;
        }
    }

    internal static int EstimateTokens(string text) =>
        string.IsNullOrEmpty(text) ? 0 : Math.Max(1, (text.Length + 3) / 4);

    private static string Truncate(string text, int maxChars) =>
        text.Length <= maxChars ? text : text[..Math.Max(0, maxChars - 3)] + "...";

    private static string TruncateOnLineBoundary(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int cut = text.LastIndexOf('\n', Math.Max(0, maxChars - 1));
        if (cut < maxChars / 3) cut = maxChars;
        return text[..cut].TrimEnd() + "\n... [truncated; open /memory to inspect full file]";
    }

    private static string NormalizeWhitespace(string text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : MultiWhitespaceRegex().Replace(text, " ").Trim();

    private static string StripThinkBlocks(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase).Trim();
    }

    private static string ComputeFingerprint(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash.AsSpan(0, 12));
    }

    internal static List<string> ExtractEntities(string? text)
    {
        var entities = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return entities;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in EntityRegex().Matches(text))
        {
            string val = m.Value.Trim(',', ':', ';', '(', ')', '[', ']', '"', '\'', '`', '?', '!');
            while (val.EndsWith('.')) val = val[..^1];
            if (val.Length < 2 || val.Length > 64 || StopWords.Contains(val)) continue;
            if (seen.Add(val))
            {
                entities.Add(val);
                if (entities.Count >= 16) return entities;
            }
        }

        foreach (string tok in ExtractSignificantTokens(text))
        {
            if (seen.Add(tok))
            {
                entities.Add(tok);
                if (entities.Count >= 16) break;
            }
        }
        foreach (Match m in ShortTokenRegex().Matches(text))
        {
            string tok = m.Value;
            if (ShortDomainKeywords.Contains(tok) && seen.Add(tok))
            {
                entities.Add(tok);
                if (entities.Count >= 16) break;
            }
        }
        return entities;
    }

    private static HashSet<string> ExtractSignificantTokens(string text)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(text)) return tokens;

        foreach (Match m in WordRegex().Matches(text))
        {
            string w = m.Value;
            if (w.Length >= 4 && !StopWords.Contains(w))
            {
                tokens.Add(w.ToLowerInvariant());
            }
        }
        foreach (Match m in ShortTokenRegex().Matches(text))
        {
            string w = m.Value;
            if (ShortDomainKeywords.Contains(w))
            {
                tokens.Add(w.ToLowerInvariant());
            }
        }
        return tokens;
    }

    private static int CountKeywordOverlap(string content, HashSet<string> queryKeywords)
    {
        if (queryKeywords.Count == 0 || string.IsNullOrWhiteSpace(content)) return 0;
        var contentKeywords = ExtractSignificantTokens(content);
        int overlap = 0;
        foreach (string qk in queryKeywords)
        {
            if (contentKeywords.Contains(qk)) overlap++;
        }
        return overlap;
    }

    private static float ScoreImportance(string user, string assistant, string toolSummary, bool hasTools)
    {
        float score = 1.5f;
        string combined = $"{user} {assistant} {toolSummary}";
        if (hasTools) score += 0.5f;
        if (combined.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("fixed", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("exception", StringComparison.OrdinalIgnoreCase))
        {
            score += 0.7f;
        }
        if (user.Contains("prefer", StringComparison.OrdinalIgnoreCase) ||
            user.Contains("always", StringComparison.OrdinalIgnoreCase) ||
            user.Contains("remember", StringComparison.OrdinalIgnoreCase) ||
            user.Contains("never", StringComparison.OrdinalIgnoreCase))
        {
            score += 0.6f;
        }
        return Math.Clamp(score, 1.0f, 3.5f);
    }

    private static string ClassifyCategory(string user, string assistant, string toolSummary, bool hasTools)
    {
        string combined = $"{user} {assistant} {toolSummary}";
        if (combined.Contains("error", StringComparison.OrdinalIgnoreCase) ||
            combined.Contains("fix", StringComparison.OrdinalIgnoreCase))
            return "DebugFix";
        if (user.Contains("prefer", StringComparison.OrdinalIgnoreCase) ||
            user.Contains("always", StringComparison.OrdinalIgnoreCase) ||
            user.Contains("remember", StringComparison.OrdinalIgnoreCase))
            return "Preference";
        return hasTools ? "CodingTask" : "Conversation";
    }

    private static string BuildSessionSearchCorpus(StudioSession s)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine(s.Title);
        foreach (string file in s.WorkingMemory.InspectedFiles.Keys)
        {
            sb.AppendLine(file);
        }
        foreach (string fact in s.WorkingMemory.EstablishedFacts)
        {
            sb.AppendLine(fact);
        }
        foreach (var msg in s.Messages)
        {
            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                sb.AppendLine(msg.Content);
            }
            foreach (var tc in msg.ToolCalls)
            {
                if (!string.IsNullOrWhiteSpace(tc.ToolName)) sb.Append(tc.ToolName).Append(' ');
                if (!string.IsNullOrWhiteSpace(tc.ArgumentsJson)) sb.Append(tc.ArgumentsJson).Append(' ');
                if (!string.IsNullOrWhiteSpace(tc.ResultOutput))
                {
                    sb.AppendLine(Truncate(tc.ResultOutput, 600));
                }
            }
        }
        return sb.ToString();
    }

    private static List<string> TokenizeSearchTerms(string text)
    {
        var terms = new List<string>();
        foreach (Match m in SearchTermRegex().Matches(text.ToLowerInvariant()))
        {
            string t = m.Value;
            if (t.Length >= 2 && !StopWords.Contains(t))
            {
                terms.Add(t);
            }
        }
        return terms;
    }

    private static string ExtractBestSnippet(StudioSession session, List<string> queryTerms, string cleanQuery, int maxSnippetChars)
    {
        string? bestCandidate = null;
        int bestScore = -1;

        void Evaluate(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            int score = 0;
            if (candidate.Contains(cleanQuery, StringComparison.OrdinalIgnoreCase)) score += 10;
            foreach (string term in queryTerms)
            {
                if (candidate.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 2;
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestCandidate = candidate;
            }
        }

        foreach (string fact in session.WorkingMemory.EstablishedFacts) Evaluate(fact);
        foreach (var msg in session.Messages)
        {
            Evaluate(msg.Content);
            foreach (var tc in msg.ToolCalls)
            {
                Evaluate(tc.ResultOutput);
            }
        }

        string chosen = NormalizeWhitespace(bestCandidate ?? session.Title);
        if (chosen.Length <= maxSnippetChars) return chosen;

        // Center window around first matched term
        int hitIdx = chosen.IndexOf(cleanQuery, StringComparison.OrdinalIgnoreCase);
        if (hitIdx < 0)
        {
            foreach (string term in queryTerms)
            {
                hitIdx = chosen.IndexOf(term, StringComparison.OrdinalIgnoreCase);
                if (hitIdx >= 0) break;
            }
        }

        if (hitIdx <= maxSnippetChars / 2)
        {
            return chosen[..(maxSnippetChars - 3)] + "...";
        }

        int start = Math.Max(0, hitIdx - (maxSnippetChars / 3));
        int len = Math.Min(maxSnippetChars - 6, chosen.Length - start);
        return "..." + chosen.Substring(start, len) + "...";
    }

    [GeneratedRegex(@"(?:[A-Za-z0-9_.\-/\\]+\.(?:cs|razor|csproj|slnx|md|json|jsonl|py|ps1|yaml|yml)|[A-Z][a-zA-Z0-9]+(?:\.[A-Z][a-zA-Z0-9]+)+|[A-Z][a-z]+[A-Z][a-zA-Z0-9]*|[a-zA-Z0-9]+(?:_[a-zA-Z0-9]+)+|[a-zA-Z]+-[a-zA-Z0-9]+(?:-[a-zA-Z0-9]+)*)")]
    private static partial Regex EntityRegex();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9_\-]{3,}")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"(?:[A-Za-z][#+]{1,2}|\b[A-Za-z0-9]{2,6}\b)")]
    private static partial Regex ShortTokenRegex();

    [GeneratedRegex(@"[a-z0-9_\.\-]{2,}")]
    private static partial Regex SearchTermRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}
