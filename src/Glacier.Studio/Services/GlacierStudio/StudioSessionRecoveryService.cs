using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public enum BackgroundCompactionState
{
    Idle,
    Running,
    Completed,
    Failed
}

/// <summary>
/// Manages non-blocking background context compaction and atomic local session stream
/// checkpointing so UI/chat streaming never freezes and interrupted responses from
/// Glacier.Serve can be seamlessly resumed after disconnects or timeouts.
/// </summary>
public sealed class StudioSessionRecoveryService : IDisposable
{
    private static readonly Regex SafeIdRegex = new(@"[^a-zA-Z0-9_\-]", RegexOptions.Compiled);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _sync = new();
    private readonly SemaphoreSlim _compactionGate = new(1, 1);
    private readonly string _checkpointsDir;
    private Task? _activeCompactionTask;
    private bool _disposed;

    public event Action? OnRecoveryStateChanged;

    public BackgroundCompactionState CompactionState { get; private set; } = BackgroundCompactionState.Idle;
    public string? LastCompactionSummary { get; private set; }
    public DateTimeOffset? LastCompactionUtc { get; private set; }
    public bool IsCompacting => CompactionState == BackgroundCompactionState.Running;

    public StudioSessionRecoveryService(string? workspaceRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(workspaceRoot)
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : workspaceRoot;
        _checkpointsDir = Path.Combine(root, ".glacier", "studio", "checkpoints");
    }

    public string GetCheckpointPath(string sessionId)
    {
        string safe = SanitizeId(sessionId);
        return Path.Combine(_checkpointsDir, $"{safe}.checkpoint.json");
    }

    /// <summary>
    /// Atomically persists an in-flight partial response checkpoint via write-to-temp + replace.
    /// </summary>
    public bool SaveCheckpoint(SessionStreamCheckpointDto checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (string.IsNullOrWhiteSpace(checkpoint.SessionId))
            return false;

        checkpoint.UpdatedUtc = DateTimeOffset.UtcNow.ToString("O");
        string path = GetCheckpointPath(checkpoint.SessionId);
        string tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_checkpointsDir);
            string json = JsonSerializer.Serialize(checkpoint, StudioJsonContext.Default.SessionStreamCheckpointDto);
            File.WriteAllText(tmpPath, json, Utf8NoBom);
            File.Move(tmpPath, path, overwrite: true);
            OnRecoveryStateChanged?.Invoke();
            return true;
        }
        catch
        {
            TryDelete(tmpPath);
            return false;
        }
    }

    public SessionStreamCheckpointDto? LoadCheckpoint(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        string path = GetCheckpointPath(sessionId);
        if (!File.Exists(path))
            return null;

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            var dto = JsonSerializer.Deserialize(json, StudioJsonContext.Default.SessionStreamCheckpointDto);
            return dto != null && !string.IsNullOrWhiteSpace(dto.PartialContent) ? dto : null;
        }
        catch
        {
            return null;
        }
    }

    public bool HasRecoverableCheckpoint(string? sessionId) => LoadCheckpoint(sessionId) != null;

    public void ClearCheckpoint(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return;

        string path = GetCheckpointPath(sessionId);
        if (TryDelete(path))
        {
            OnRecoveryStateChanged?.Invoke();
        }
    }

    /// <summary>
    /// Builds a deterministic continuation prompt allowing Glacier.Serve to resume a partial stream
    /// exactly from the tail of the last checkpointed output.
    /// </summary>
    public static string BuildResumePrompt(SessionStreamCheckpointDto checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        string tail = checkpoint.PartialContent.Trim();
        if (tail.Length > 280)
            tail = tail[^280..];

        return $"Continue your previous response seamlessly after the disconnect. Do NOT repeat earlier text. Resume immediately after:\n\"\"\"{tail}\"\"\"";
    }

    /// <summary>
    /// Launches a single-flight, non-blocking background compaction task.
    /// Returns <c>false</c> if a compaction pass is already running.
    /// </summary>
    public bool TriggerBackgroundCompaction(
        string sessionId,
        Func<CancellationToken, Task<string>> compactionWork,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(compactionWork);
        if (_disposed)
            return false;

        lock (_sync)
        {
            if (!_compactionGate.Wait(0))
                return false;

            CompactionState = BackgroundCompactionState.Running;
            LastCompactionSummary = $"Compacting session {SanitizeId(sessionId)}…";
        }
        OnRecoveryStateChanged?.Invoke();

        Task workTask = Task.Run(async () =>
        {
            try
            {
                string summary = await compactionWork(ct).ConfigureAwait(false);
                CompactionState = BackgroundCompactionState.Completed;
                LastCompactionSummary = string.IsNullOrWhiteSpace(summary) ? "Context compacted." : summary.Trim();
                LastCompactionUtc = DateTimeOffset.UtcNow;
            }
            catch (OperationCanceledException)
            {
                CompactionState = BackgroundCompactionState.Idle;
                LastCompactionSummary = "Compaction cancelled.";
            }
            catch (Exception ex)
            {
                CompactionState = BackgroundCompactionState.Failed;
                LastCompactionSummary = $"Compaction failed: {ex.Message}";
            }
            finally
            {
                try { _compactionGate.Release(); } catch { }
                OnRecoveryStateChanged?.Invoke();
            }
        }, ct);

        lock (_sync)
        {
            _activeCompactionTask = workTask;
        }
        return true;
    }

    public Task WaitForCompactionAsync()
    {
        lock (_sync)
        {
            return _activeCompactionTask ?? Task.CompletedTask;
        }
    }

    public static string SanitizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return "default";
        string cleaned = SafeIdRegex.Replace(id.Trim(), "_");
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        _disposed = true;
        _compactionGate.Dispose();
    }
}
