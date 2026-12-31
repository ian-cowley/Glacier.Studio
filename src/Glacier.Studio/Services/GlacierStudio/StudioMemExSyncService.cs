using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public enum MemExSyncState
{
    Disabled,
    Idle,
    Syncing,
    Synced,
    Offline,
    Error
}

public sealed record MemExSyncResult(
    bool IsSuccess,
    int PushedCount,
    int PulledCount,
    string Message,
    MemExSyncState State);

/// <summary>
/// Strictly opt-in multi-machine shared <c>Glacier.MemEx</c> sync client targeting a
/// user-configured Sovereign Vault or S3-compatible HTTP endpoint.
/// Zero hardcoded endpoints or credentials; tokens are read exclusively from session input
/// or <c>GLACIER_MEMEX_SYNC_TOKEN</c> and every trace is secret-redacted before egress.
/// </summary>
public sealed class StudioMemExSyncService
{
    private readonly HttpClient _http;
    private readonly StudioMemoryService _memoryService;
    private readonly HashSet<string> _knownRemoteIds = new(StringComparer.Ordinal);

    public event Action? OnSyncStateChanged;

    public bool IsEnabled { get; set; }
    public string EndpointUrl { get; set; }
    public string AgentIdentity { get; set; }
    public string? SessionBearerToken { get; set; }

    public MemExSyncState State { get; private set; } = MemExSyncState.Disabled;
    public DateTimeOffset? LastSyncUtc { get; private set; }
    public int LastPushedCount { get; private set; }
    public int LastPulledCount { get; private set; }
    public string StatusMessage { get; private set; } = "Sync disabled (opt-in).";

    public StudioMemExSyncService(HttpClient httpClient, StudioMemoryService memoryService)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _memoryService = memoryService ?? throw new ArgumentNullException(nameof(memoryService));

        string envUrl = Environment.GetEnvironmentVariable("GLACIER_MEMEX_SYNC_URL") ?? "";
        EndpointUrl = SanitizeEndpoint(envUrl) ?? "";
        IsEnabled = !string.IsNullOrWhiteSpace(EndpointUrl);
        State = IsEnabled ? MemExSyncState.Idle : MemExSyncState.Disabled;
        StatusMessage = IsEnabled ? $"Ready to sync with {EndpointUrl}" : "Sync disabled (opt-in).";

        string host = Environment.MachineName;
        AgentIdentity = string.IsNullOrWhiteSpace(host) ? "glacier-studio" : $"studio-{host.ToLowerInvariant()}";
    }

    public static string? SanitizeEndpoint(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
            return null;

        string trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            return null;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return null;

        return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
    }

    public async Task<MemExSyncResult> SyncNowAsync(string workspaceKey, CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            UpdateState(MemExSyncState.Disabled, "Sync is disabled. Enable opt-in sync and set a Vault URL.");
            return new MemExSyncResult(false, 0, 0, StatusMessage, State);
        }

        string? baseUrl = SanitizeEndpoint(EndpointUrl);
        if (baseUrl == null)
        {
            UpdateState(MemExSyncState.Error, "Invalid sync endpoint URL (must be http:// or https://).");
            return new MemExSyncResult(false, 0, 0, StatusMessage, State);
        }

        string safeAgent = string.IsNullOrWhiteSpace(AgentIdentity) ? "glacier-studio" : AgentIdentity.Trim();
        UpdateState(MemExSyncState.Syncing, $"Syncing memories as '{safeAgent}'…");

        try
        {
            IReadOnlyList<StudioMemoryTraceRecord> localTraces = _memoryService.ListTraces(limit: 200);
            var outgoing = new List<MemExSyncTraceDto>(localTraces.Count);
            foreach (var rec in localTraces)
            {
                string redacted = StudioMemoryService.RedactSecrets(rec.Content ?? "", out _);
                outgoing.Add(new MemExSyncTraceDto
                {
                    Id = rec.Id,
                    Kind = rec.Kind,
                    Content = redacted,
                    TimestampUs = rec.TimestampUs,
                    OriginAgent = safeAgent,
                    Entities = rec.Entities?.ToList() ?? new List<string>(),
                    BaseImportance = rec.BaseImportance
                });
            }

            var snapshot = new MemExSyncSnapshotDto
            {
                AgentId = safeAgent,
                WorkspaceKey = string.IsNullOrWhiteSpace(workspaceKey) ? "default" : workspaceKey.Trim(),
                SentUtc = DateTimeOffset.UtcNow.ToString("O"),
                SinceUtc = LastSyncUtc?.ToString("O"),
                Traces = outgoing
            };

            string url = $"{baseUrl}/v1/memex/sync";
            string payloadJson = JsonSerializer.Serialize(snapshot, StudioJsonContext.Default.MemExSyncSnapshotDto);
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
            };

            string? token = !string.IsNullOrWhiteSpace(SessionBearerToken)
                ? SessionBearerToken.Trim()
                : Environment.GetEnvironmentVariable("GLACIER_MEMEX_SYNC_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            }

            using var res = await _http.SendAsync(req, ct).ConfigureAwait(false);
            string body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                UpdateState(MemExSyncState.Error, $"Sync HTTP {(int)res.StatusCode}: {Truncate(body, 140)}");
                return new MemExSyncResult(false, 0, 0, StatusMessage, State);
            }

            var parsed = JsonSerializer.Deserialize(body, StudioJsonContext.Default.MemExSyncResponseDto);
            int pulled = 0;
            if (parsed?.Traces is { Count: > 0 })
            {
                var existingIds = new HashSet<string>(localTraces.Select(t => t.Id), StringComparer.Ordinal);
                foreach (var incoming in parsed.Traces)
                {
                    if (string.IsNullOrWhiteSpace(incoming.Content) ||
                        existingIds.Contains(incoming.Id) ||
                        _knownRemoteIds.Contains(incoming.Id))
                    {
                        continue;
                    }

                    string safeContent = StudioMemoryService.RedactSecrets(incoming.Content, out _);
                    await _memoryService.RememberAsync(
                        content: safeContent,
                        entities: incoming.Entities,
                        breadcrumbs: new[] { $"sync:{incoming.OriginAgent}" },
                        importance: incoming.BaseImportance,
                        cancellationToken: ct).ConfigureAwait(false);
                    existingIds.Add(incoming.Id);
                    _knownRemoteIds.Add(incoming.Id);
                    pulled++;
                }
            }

            LastPushedCount = outgoing.Count;
            LastPulledCount = pulled;
            LastSyncUtc = DateTimeOffset.UtcNow;
            UpdateState(MemExSyncState.Synced, $"Synced ↑{LastPushedCount} ↓{LastPulledCount} at {LastSyncUtc.Value:HH:mm:ss} UTC");
            return new MemExSyncResult(true, LastPushedCount, LastPulledCount, StatusMessage, State);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            UpdateState(MemExSyncState.Offline, $"Vault unreachable ({ex.Message})");
            return new MemExSyncResult(false, 0, 0, StatusMessage, State);
        }
        catch (Exception ex)
        {
            UpdateState(MemExSyncState.Error, $"Sync failed: {ex.Message}");
            return new MemExSyncResult(false, 0, 0, StatusMessage, State);
        }
    }

    private void UpdateState(MemExSyncState state, string message)
    {
        State = state;
        StatusMessage = message;
        OnSyncStateChanged?.Invoke();
    }

    private static string Truncate(string s, int max)
    {
        string trimmed = (s ?? "").Trim();
        return trimmed.Length > max ? trimmed[..max] + "…" : trimmed;
    }
}
