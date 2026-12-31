using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Agent.Llm;
using Glacier.Studio.Serialization;
using Glacier.Studio.Services;

namespace Glacier.Studio.Services;

public class GlacierStudioState : IDisposable
{
    private static readonly Regex ValidSessionIdRegex = new(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.Compiled);

    private readonly object _stateLock = new();
    private readonly List<StudioSession> _sessions = new();
    private readonly List<string> _projects = new();
    private readonly List<RemoteNodeProfile> _remoteNodes = new();
    private readonly Dictionary<ModelServerProvider, string> _sessionApiKeys = new();
    private string _activeSessionId = "";
    private string _activeRemoteNodeId = "";
    private readonly string _workspaceRoot;
    private readonly string _sessionsDir;
    private readonly string _exportsDir;
    private readonly string _prefsPath;
    private readonly string _secretsPath;

    private string _theme = "dark";
    private int _fontSizePx = 14;
    private bool _showThinkingByDefault = false;
    private bool _autoExpandToolCards = false;
    private int _maxAgentTurns = 50;
    private int _maxTokens = 16384;
    private bool _requireDestructiveApproval = true;

    private bool _strixTeamEnabled = true;
    private string _strixTeamEndpoint = "http://127.0.0.1:8085";
    private string _strixNeuraleseMode = "shorthand";
    private string _strixSynthesizer = "fastest";
    private int _strixHedgeMs = 0;
    private bool _allowAutonomousTeamDispatch = true;
    private bool _enableThinkingMode = true;
    private bool _preferTeamDispatchMode = false;

    private bool _isRightPanelOpen = false;
    private bool _showAdvancedDrawerTabs = false;
    private string _activeRightTab = "agents";
    private readonly List<string> _touchedFiles = new();

    private readonly StudioMemoryService _memoryService;
    private readonly bool _ownsMemoryService;
    private readonly StudioSkillsService _skillsService;
    private readonly StudioRoutinesService _routinesService;
    private readonly StudioDiffService _diffService;

    private string _accentPreset = StudioThemeService.DefaultAccentPresetId;
    private bool _isCompactHudMode = false;
    private string _activeMemoryModalTab = "curated";
    private bool _enableNpuMemoryEmbeddings = false;
    private readonly List<StudioToastNotification> _notifications = new();

    private HttpClient? _strixHttpClient;
    private StrixTeamClient? _strixTeamClient;
    private bool _disposed;

    private TaskCompletionSource<bool>? _approvalTcs;
    private long _lastStreamNotifyTickMs;

    public IReadOnlyList<StudioSession> Sessions
    {
        get { lock (_stateLock) return _sessions.ToList(); }
    }

    public IReadOnlyList<string> Projects
    {
        get { lock (_stateLock) return _projects.ToList(); }
    }

    public IReadOnlyList<RemoteNodeProfile> RemoteNodes
    {
        get { lock (_stateLock) return _remoteNodes.ToList(); }
    }

    public string ActiveRemoteNodeId
    {
        get { lock (_stateLock) return _activeRemoteNodeId; }
        private set { lock (_stateLock) _activeRemoteNodeId = value; }
    }

    public string ActiveWorkspaceRoot { get; private set; }
    public int UiZoomPercent { get; private set; } = 100;

    // Settings modal & UX preferences
    public bool IsSettingsModalOpen { get; private set; }
    public string ActiveSettingsTab { get; set; } = "general";

    public StudioMemoryService MemoryService => _memoryService;
    public StudioSkillsService SkillsService => _skillsService;
    public StudioRoutinesService RoutinesService => _routinesService;
    public StudioDiffService DiffService => _diffService;

    public bool IsMemoryModalOpen { get; private set; }

    public string ActiveMemoryModalTab
    {
        get => _activeMemoryModalTab;
        set
        {
            string norm = string.IsNullOrWhiteSpace(value) ? "curated" : value.Trim().ToLowerInvariant();
            if (norm is not ("curated" or "traces" or "sessions" or "skills" or "sync")) norm = "curated";
            if (_activeMemoryModalTab == norm) return;
            _activeMemoryModalTab = norm;
            NotifyStateChanged();
        }
    }

    public bool EnableNpuMemoryEmbeddings
    {
        get => _enableNpuMemoryEmbeddings;
        set
        {
            if (_enableNpuMemoryEmbeddings == value) return;
            _enableNpuMemoryEmbeddings = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public IReadOnlyList<StudioToastNotification> Notifications
    {
        get { lock (_stateLock) return _notifications.ToList(); }
    }

    public void PushNotification(
        string title,
        string message,
        bool isError = false,
        string? routineId = null,
        string? sessionId = null)
    {
        var toast = new StudioToastNotification
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Glacier Studio" : title.Trim(),
            Message = message?.Trim() ?? "",
            IsError = isError,
            RoutineId = routineId,
            SessionId = sessionId,
            CreatedUtc = DateTimeOffset.UtcNow
        };
        lock (_stateLock)
        {
            _notifications.Insert(0, toast);
            while (_notifications.Count > 5)
            {
                _notifications.RemoveAt(_notifications.Count - 1);
            }
        }
        NotifyStateChanged();
    }

    public bool DismissNotification(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        bool removed = false;
        lock (_stateLock)
        {
            int idx = _notifications.FindIndex(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _notifications.RemoveAt(idx);
                removed = true;
            }
        }
        if (removed)
        {
            NotifyStateChanged();
        }
        return removed;
    }

    public async Task<bool> TryConfigureMemoryNpuAsync(GlacierRuntimeLauncherService? launcher, CancellationToken ct = default)
    {
        if (!_enableNpuMemoryEmbeddings)
        {
            await _memoryService.TryConfigureNpuEmbeddingsAsync(null, ct: ct).ConfigureAwait(false);
            NotifyStateChanged();
            return false;
        }

        if (launcher == null || !launcher.TryGetOnlineNpuConfig(out string endpoint, out string model))
        {
            return false;
        }

        bool ok = await _memoryService.TryConfigureNpuEmbeddingsAsync(endpoint, model, ct).ConfigureAwait(false);
        NotifyStateChanged();
        return ok;
    }

    public bool IsRoutinesModalOpen { get; private set; }

    public string AccentPreset
    {
        get => _accentPreset;
        set
        {
            string normalized = StudioThemeService.NormalizePresetId(value);
            if (_accentPreset == normalized) return;
            _accentPreset = normalized;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool IsCompactHudMode
    {
        get => _isCompactHudMode;
        set
        {
            if (_isCompactHudMode == value) return;
            _isCompactHudMode = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public void ToggleCompactHudMode() => IsCompactHudMode = !IsCompactHudMode;

    public string Theme
    {
        get => _theme;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "dark" : value.Trim().ToLowerInvariant();
            if (normalized is not ("dark" or "light" or "system")) normalized = "dark";
            if (_theme == normalized) return;
            _theme = normalized;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public int FontSizePx
    {
        get => _fontSizePx;
        set
        {
            int clamped = Math.Clamp(value, 11, 22);
            if (_fontSizePx == clamped) return;
            _fontSizePx = clamped;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool ShowThinkingByDefault
    {
        get => _showThinkingByDefault;
        set
        {
            if (_showThinkingByDefault == value) return;
            _showThinkingByDefault = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool AutoExpandToolCards
    {
        get => _autoExpandToolCards;
        set
        {
            if (_autoExpandToolCards == value) return;
            _autoExpandToolCards = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public int MaxAgentTurns
    {
        get => _maxAgentTurns;
        set
        {
            int clamped = Math.Clamp(value, 1, 250);
            if (_maxAgentTurns == clamped) return;
            _maxAgentTurns = clamped;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool RequireDestructiveApproval
    {
        get => _requireDestructiveApproval;
        set
        {
            if (_requireDestructiveApproval == value) return;
            _requireDestructiveApproval = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public string SessionSearchQuery { get; set; } = "";
    public bool HeadlessNonInteractive { get; set; }
    public bool EnforceReadOnlyMode { get; set; }

    public IEnumerable<StudioSession> FilteredSessions
    {
        get
        {
            List<StudioSession> snapshot;
            lock (_stateLock)
            {
                snapshot = _sessions.ToList();
            }

            if (string.IsNullOrWhiteSpace(SessionSearchQuery))
                return snapshot;

            string query = SessionSearchQuery.Trim();
            return snapshot.Where(s =>
                s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                Glacier.Studio.Components.Shared.StudioUiHelpers.GetEffectiveSessionTitle(s).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                Glacier.Studio.Components.Shared.StudioUiHelpers.GetSessionProjectLabel(s.WorkspaceRoot).Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Messages.Any(m => m.Content.Contains(query, StringComparison.OrdinalIgnoreCase)));
        }
    }

    public StudioSession ActiveSession
    {
        get
        {
            lock (_stateLock)
            {
                var session = _sessions.FirstOrDefault(s => s.Id == _activeSessionId);
                if (session != null)
                {
                    return session;
                }
            }
            return CreateNewSession("Initial Chat");
        }
    }

    // Model selection state
    public ModelServerProvider Provider { get; set; } = ModelServerProvider.LocalGlacierInference;
    public string EndpointUrl { get; set; } = "http://127.0.0.1:5055/v1";
    public string SelectedModel { get; set; } = "Glacier-Grandmaster-7B-Q4_K_M";

    /// <summary>
    /// Active provider's in-memory API key (scoped per provider so switching providers never leaks another provider's key).
    /// </summary>
    public string ApiKey
    {
        get
        {
            lock (_stateLock)
            {
                return _sessionApiKeys.TryGetValue(Provider, out string? key) ? key : "";
            }
        }
        set
        {
            lock (_stateLock)
            {
                _sessionApiKeys[Provider] = value ?? "";
            }
        }
    }

    public float Temperature { get; set; } = 0.2f;
    public float RepetitionPenalty { get; set; } = 1.0f;
    public int MaxTokens
    {
        get => _maxTokens;
        set
        {
            int clamped = Math.Clamp(value, 1, 131072);
            if (_maxTokens == clamped) return;
            _maxTokens = clamped;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }
    public bool IsAgentMode { get; set; } = true;
    public string? CustomSystemPrompt { get; set; }
    public bool SuppressDefaultSystemPrompt { get; set; }
    public string? ReasoningEffort { get; set; }
    public bool? EnableThinkingOverride { get; set; }
    public string? ResponseFormatJson { get; set; }
    public bool StrictTools { get; set; }
    public string? AdapterId { get; set; }
    public string? RepoCommitSha { get; set; }
    public bool BypassIntentRouter { get; set; }
    public bool PersistSessions { get; set; } = true;
    public bool StreamResponses { get; set; } = true;
    public bool DisableLocalFallback { get; set; }
    public bool UseExplicitEndpointOnly { get; set; }
    public bool EnableMemory { get; set; } = true;
    public bool EnableSkills { get; set; } = true;
    public bool EnableRoutines { get; set; } = true;
    public bool EnableDocPreview { get; set; } = true;

    // Agent status & cancellation / streaming health
    public AgentExecutionStatus ExecutionStatus { get; set; } = AgentExecutionStatus.Idle;
    public string StatusText { get; set; } = "Ready";
    public DateTime? ActiveTurnStartUtc { get; set; }
    public string? ActiveTurnSessionId { get; set; }
    public bool IsCancelling { get; set; }
    public DateTime? LastStreamChunkUtc { get; set; }
    public string? LastErrorCategory { get; set; }
    public bool IsExecutingTurn => ExecutionStatus is AgentExecutionStatus.Thinking
        or AgentExecutionStatus.ExecutingTool
        or AgentExecutionStatus.StreamingResponse;

    // Non-blocking tool approval gate
    public PendingToolApproval? PendingApproval { get; private set; }
    public bool HasUiApprovalSubscriber { get; set; }

    // Telemetry
    public double LastTokensPerSecond { get; set; } = 0.0;
    public TimeSpan LastTurnDuration { get; set; } = TimeSpan.Zero;
    public int ActiveContextTokens { get; set; } = 0;

    // Minimalist Right Inspector Drawer state (collapsed by default)
    public bool IsRightPanelOpen
    {
        get => _isRightPanelOpen;
        set
        {
            if (_isRightPanelOpen == value) return;
            _isRightPanelOpen = value;
            NotifyStateChanged();
        }
    }

    public bool ShowAdvancedDrawerTabs
    {
        get => _showAdvancedDrawerTabs;
        set
        {
            if (_showAdvancedDrawerTabs == value) return;
            _showAdvancedDrawerTabs = value;
            NotifyStateChanged();
        }
    }

    // Active tab on right auxiliary pane: "agents", "doc", "console", "media", "graph", "telemetry"
    public string ActiveRightTab
    {
        get => _activeRightTab;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "agents" : value.Trim().ToLowerInvariant();
            if (normalized is not ("agents" or "doc" or "console" or "media" or "graph" or "telemetry"))
                normalized = "agents";
            if (_activeRightTab == normalized) return;
            _activeRightTab = normalized;
            NotifyStateChanged();
        }
    }

    public void OpenRightPanel(string? tab = null)
    {
        bool changed = false;
        if (!string.IsNullOrWhiteSpace(tab))
        {
            string normalized = tab.Trim().ToLowerInvariant();
            if (normalized is "agents" or "doc" or "console" or "media" or "graph" or "telemetry" && _activeRightTab != normalized)
            {
                _activeRightTab = normalized;
                changed = true;
            }
            if (normalized is "media" or "graph" or "telemetry" && !_showAdvancedDrawerTabs)
            {
                _showAdvancedDrawerTabs = true;
                changed = true;
            }
        }
        if (!_isRightPanelOpen)
        {
            _isRightPanelOpen = true;
            changed = true;
        }
        if (changed) NotifyStateChanged();
    }

    public void CloseRightPanel() => IsRightPanelOpen = false;
    public void ToggleRightPanel() => IsRightPanelOpen = !_isRightPanelOpen;

    // Session touched files (most recent first)
    public List<string> TouchedFiles
    {
        get { lock (_stateLock) return _touchedFiles.ToList(); }
    }

    public void RecordTouchedFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string normalized = path.Replace('\\', '/').Trim();
        lock (_stateLock)
        {
            int existingIdx = _touchedFiles.FindIndex(f => string.Equals(f, normalized, StringComparison.OrdinalIgnoreCase));
            if (existingIdx >= 0)
            {
                _touchedFiles.RemoveAt(existingIdx);
            }
            _touchedFiles.Insert(0, normalized);
            if (_touchedFiles.Count > 50)
            {
                _touchedFiles.RemoveRange(50, _touchedFiles.Count - 50);
            }
        }
        NotifyStateChanged();
    }

    public void ClearTouchedFiles()
    {
        bool hadAny;
        lock (_stateLock)
        {
            hadAny = _touchedFiles.Count > 0;
            _touchedFiles.Clear();
        }
        if (hadAny) NotifyStateChanged();
    }

    // Persisted Strix Team Settings
    public bool StrixTeamEnabled
    {
        get => _strixTeamEnabled;
        set
        {
            if (_strixTeamEnabled == value) return;
            _strixTeamEnabled = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public string StrixTeamEndpoint
    {
        get => _strixTeamEndpoint;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value)
                ? "http://127.0.0.1:8085"
                : value.Trim().TrimEnd('/');
            if (string.Equals(_strixTeamEndpoint, normalized, StringComparison.Ordinal)) return;
            _strixTeamEndpoint = normalized;
            lock (_stateLock)
            {
                _strixTeamClient?.UpdateEndpoint(normalized);
            }
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public string StrixNeuraleseMode
    {
        get => _strixNeuraleseMode;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "shorthand" : value.Trim().ToLowerInvariant();
            if (normalized is not ("shorthand" or "auto" or "off")) normalized = "shorthand";
            if (_strixNeuraleseMode == normalized) return;
            _strixNeuraleseMode = normalized;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public string StrixSynthesizer
    {
        get => _strixSynthesizer;
        set
        {
            string normalized = string.IsNullOrWhiteSpace(value) ? "fastest" : value.Trim();
            if (string.Equals(_strixSynthesizer, normalized, StringComparison.Ordinal)) return;
            _strixSynthesizer = normalized;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public int StrixHedgeMs
    {
        get => _strixHedgeMs;
        set
        {
            int clamped = Math.Clamp(value, 0, 30000);
            if (_strixHedgeMs == clamped) return;
            _strixHedgeMs = clamped;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool AllowAutonomousTeamDispatch
    {
        get => _allowAutonomousTeamDispatch;
        set
        {
            if (_allowAutonomousTeamDispatch == value) return;
            _allowAutonomousTeamDispatch = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool EnableThinkingMode
    {
        get => _enableThinkingMode;
        set
        {
            if (_enableThinkingMode == value) return;
            _enableThinkingMode = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public bool PreferTeamDispatchMode
    {
        get => _preferTeamDispatchMode;
        set
        {
            if (_preferTeamDispatchMode == value) return;
            _preferTeamDispatchMode = value;
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public StrixTeamConfig StrixTeam => new()
    {
        StrixTeamEnabled = _strixTeamEnabled,
        StrixTeamEndpoint = _strixTeamEndpoint,
        StrixNeuraleseMode = _strixNeuraleseMode,
        StrixSynthesizer = _strixSynthesizer,
        StrixHedgeMs = _strixHedgeMs,
        AllowAutonomousTeamDispatch = _allowAutonomousTeamDispatch
    };

    // Live Strix Team State
    private readonly List<LiveTeamTaskStatus> _liveDispatchTasks = new();
    public bool DisablePeerCompactorOffload { get; set; }
    public StrixTeamStatus? TeamStatus { get; internal set; }
    public StrixTeamStatus? StrixTeamStatus
    {
        get => TeamStatus;
        internal set => TeamStatus = value;
    }
    public bool IsProbingTeam { get; private set; }
    public bool IsTeamDispatchActive { get; private set; }
    public bool IsSynthesisRunning { get; private set; }
    public string? ActiveDispatchSummary { get; private set; }
    public StrixTeamDispatchResponse? LastTeamDispatch { get; private set; }
    public string? LastTeamError { get; private set; }
    public DateTimeOffset? LastTeamProbeUtc { get; private set; }
    public IReadOnlyList<LiveTeamTaskStatus> LiveDispatchTasks
    {
        get
        {
            lock (_stateLock)
            {
                return _liveDispatchTasks
                    .Select(static t => new LiveTeamTaskStatus
                    {
                        Id = t.Id,
                        Member = t.Member,
                        Status = t.Status,
                        Hedged = t.Hedged,
                        LatencyMs = t.LatencyMs,
                        Content = t.Content,
                        Error = t.Error
                    })
                    .ToList();
            }
        }
    }

    internal void BeginLiveTeamRun(IEnumerable<LiveTeamTaskStatus> tasks)
    {
        lock (_stateLock)
        {
            _liveDispatchTasks.Clear();
            _liveDispatchTasks.AddRange(tasks);
        }
        IsSynthesisRunning = false;
        NotifyStateChanged();
    }

    internal void ApplyLiveTeamStreamEvent(StrixTeamStreamEvent evt)
    {
        bool changed = false;
        lock (_stateLock)
        {
            switch (evt.Kind)
            {
                case StrixTeamStreamEventKind.DispatchStart:
                    if (evt.Tasks != null)
                    {
                        foreach (var st in evt.Tasks)
                        {
                            var match = _liveDispatchTasks.FirstOrDefault(t => string.Equals(t.Id, st.Id, StringComparison.OrdinalIgnoreCase));
                            if (match != null)
                            {
                                match.Member = string.IsNullOrWhiteSpace(st.Member) ? match.Member : st.Member;
                                match.Status = "running";
                            }
                            else
                            {
                                _liveDispatchTasks.Add(new LiveTeamTaskStatus
                                {
                                    Id = st.Id,
                                    Member = st.Member,
                                    Status = "running"
                                });
                            }
                        }
                        changed = true;
                    }
                    break;

                case StrixTeamStreamEventKind.WorkerDone:
                    if (!string.IsNullOrWhiteSpace(evt.TaskId))
                    {
                        var match = _liveDispatchTasks.FirstOrDefault(t => string.Equals(t.Id, evt.TaskId, StringComparison.OrdinalIgnoreCase));
                        if (match == null)
                        {
                            match = new LiveTeamTaskStatus { Id = evt.TaskId };
                            _liveDispatchTasks.Add(match);
                        }
                        if (!string.IsNullOrWhiteSpace(evt.Member)) match.Member = evt.Member;
                        match.Status = evt.Ok ? "done" : "error";
                        match.Hedged = evt.Hedged;
                        match.LatencyMs = evt.LatencyMs;
                        match.Content = evt.Content ?? "";
                        match.Error = evt.Error ?? "";
                        int doneCount = _liveDispatchTasks.Count(static t => t.Status is "done" or "error");
                        ActiveDispatchSummary = $"Workers {doneCount}/{_liveDispatchTasks.Count} done ({match.Member} in {evt.LatencyMs:F0}ms)...";
                        changed = true;
                    }
                    break;

                case StrixTeamStreamEventKind.SynthesisStart:
                    IsSynthesisRunning = true;
                    ActiveDispatchSummary = $"Synthesizing on {evt.Member ?? "lead"}...";
                    changed = true;
                    break;

                case StrixTeamStreamEventKind.Complete:
                    IsSynthesisRunning = false;
                    changed = true;
                    break;
            }
        }
        if (changed)
        {
            NotifyStateChanged();
        }
    }

    public int OnlineTeamNodeCount => TeamStatus?.HealthyCount ?? 0;
    public int TotalTeamNodeCount => TeamStatus?.EnabledCount ?? 0;
    public bool HasPostQuantumTransport => TeamStatus?.HasPostQuantumTransport ?? false;

    public event Action? OnStateChanged;

    public GlacierStudioState(
        string? workspaceRoot = null,
        HttpClient? strixHttpClient = null,
        StudioMemoryService? memoryService = null,
        StudioSkillsService? skillsService = null,
        StudioRoutinesService? routinesService = null,
        StudioDiffService? diffService = null,
        StudioStateOptions? options = null)
    {
        StudioStateOptions opts = options ?? new StudioStateOptions();
        EnableMemory = opts.EnableMemory;
        EnableSkills = opts.EnableSkills;
        EnableRoutines = opts.EnableRoutines;
        EnableDocPreview = opts.EnableDocPreview;

        _strixHttpClient = strixHttpClient;
        _workspaceRoot = workspaceRoot ?? GlacierWorkspaceResolver.ResolveWorkspaceRoot();
        ActiveWorkspaceRoot = _workspaceRoot;
        _projects.Add(_workspaceRoot);
        _sessionsDir = Path.Combine(_workspaceRoot, ".glacier", "studio", "sessions");
        _exportsDir = Path.Combine(_workspaceRoot, ".glacier", "studio", "exports");
        _prefsPath = Path.Combine(_workspaceRoot, ".glacier", "studio", "studio-prefs.json");
        _secretsPath = ResolveUserSecretsPath(_workspaceRoot);

        // Try reading environment variable for Gemini if available, scoped to RemoteGemini
        var geminiEnv = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (!string.IsNullOrEmpty(geminiEnv))
        {
            _sessionApiKeys[ModelServerProvider.RemoteGemini] = geminiEnv;
        }
        var openAiEnv = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrEmpty(openAiEnv))
        {
            _sessionApiKeys[ModelServerProvider.RemoteOpenAI] = openAiEnv;
        }

        if (!string.IsNullOrWhiteSpace(opts.LoadSingleSessionId))
        {
            string requestedId = opts.LoadSingleSessionId.Trim();
            if (!IsValidSessionId(requestedId))
            {
                throw new ArgumentException($"Invalid session id '{opts.LoadSingleSessionId}'. Allowed: 1-64 chars [a-zA-Z0-9_-].", nameof(options));
            }

            StudioSession? loadedSession = TryLoadSingleSessionFromDisk(requestedId);
            if (loadedSession == null)
            {
                loadedSession = new StudioSession
                {
                    Id = requestedId,
                    Title = "Workspace Session",
                    ModelSnapshot = GetModelDisplayName(),
                    WorkspaceRoot = ActiveWorkspaceRoot
                };
                if (opts.IncludeWelcomeMessage)
                {
                    loadedSession.Messages.Add(CreateWelcomeMessage());
                }
            }
            else
            {
                loadedSession.Id = requestedId;
                if (string.IsNullOrWhiteSpace(loadedSession.WorkspaceRoot))
                {
                    loadedSession.WorkspaceRoot = ActiveWorkspaceRoot;
                }
            }

            _sessions.Add(loadedSession);
            _activeSessionId = loadedSession.Id;
        }
        else
        {
            // Initialize with default session
            var defaultSession = new StudioSession
            {
                Title = "Workspace Session",
                ModelSnapshot = GetModelDisplayName(),
                WorkspaceRoot = ActiveWorkspaceRoot
            };

            if (opts.IncludeWelcomeMessage)
            {
                defaultSession.Messages.Add(CreateWelcomeMessage());
            }

            _sessions.Add(defaultSession);
            _activeSessionId = defaultSession.Id;

            if (opts.LoadPersistedSessions)
            {
                LoadSessionsFromDisk();
            }
        }

        if (opts.LoadPreferences)
        {
            LoadPreferencesFromDisk();
        }
        ActiveSession.WorkspaceRoot = ActiveWorkspaceRoot;

        if (memoryService != null)
        {
            _memoryService = memoryService;
            _memoryService.SetWorkspaceRoot(ActiveWorkspaceRoot);
            _ownsMemoryService = false;
        }
        else
        {
            _memoryService = new StudioMemoryService(ActiveWorkspaceRoot, loadFromDisk: opts.EnableMemory);
            _ownsMemoryService = true;
        }

        if (skillsService != null)
        {
            _skillsService = skillsService;
            if (opts.EnableSkills)
            {
                _skillsService.Reload(ActiveWorkspaceRoot);
            }
        }
        else
        {
            _skillsService = new StudioSkillsService(ActiveWorkspaceRoot, autoLoad: opts.EnableSkills);
        }

        _routinesService = routinesService ?? new StudioRoutinesService(loadFromDisk: opts.EnableRoutines);
        _diffService = diffService ?? new StudioDiffService();
    }

    private static ChatMessage CreateWelcomeMessage() => new()
    {
        Role = "assistant",
        Content = "### Glacier Studio\n\nPure C# .NET 10 autonomous engineering IDE powered by **Glacier Software**.\n\n- **Decision Engine (`Glacier.Clavier`)**: Sub-millisecond intent routing, `SKILL.md` gating (`/learn`), and `Think`/`Fast` turn supervision.\n- **Files & Diffs (`Glacier.DocTree`)**: Filterable workspace tree, inline **Raw** editing, and unified diffs (session baselines + `git diff HEAD`).\n- **Memory & Routines (`Glacier.MemEx`)**: Cross-session trace recall, curated `MEMORY.md` / `USER.md` (`/memory`), and persistent schedules (`/routines`).\n- **Graph, Output & Strix Team**: Live C# AST (`Glacier.Graph`), PowerShell **Output** console, and multi-node GPU/NPU orchestration (`Agents` / `Ctrl+B`, `Ctrl+K` palette, `Ctrl+Shift+H` Compact HUD)."
    };

    private StudioSession? TryLoadSingleSessionFromDisk(string sessionId)
    {
        try
        {
            string filePath = Path.Combine(_sessionsDir, $"{sessionId}.json");
            if (!File.Exists(filePath))
                return null;

            string json = File.ReadAllText(filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, StudioJsonContext.Default.StudioSession);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to load session '{sessionId}': {ex.Message}");
            return null;
        }
    }

    public void ConfigureStrixHttpClient(HttpClient httpClient)
    {
        if (httpClient == null) throw new ArgumentNullException(nameof(httpClient));
        StrixTeamClient? previous;
        lock (_stateLock)
        {
            _strixHttpClient = httpClient;
            previous = _strixTeamClient;
            _strixTeamClient = new StrixTeamClient(_strixHttpClient, _strixTeamEndpoint);
        }
        previous?.Dispose();
    }

    internal StrixTeamClient GetOrCreateStrixTeamClient()
    {
        lock (_stateLock)
        {
            if (_strixTeamClient == null)
            {
                _strixTeamClient = new StrixTeamClient(_strixHttpClient, _strixTeamEndpoint);
            }
            else
            {
                _strixTeamClient.UpdateEndpoint(_strixTeamEndpoint);
            }
            return _strixTeamClient;
        }
    }

    public void UpdateTeamDispatchActivity(
        bool isActive,
        string? summary = null,
        StrixTeamDispatchResponse? response = null,
        string? error = null)
    {
        IsTeamDispatchActive = isActive;
        ActiveDispatchSummary = summary;
        if (response != null)
        {
            LastTeamDispatch = response;
        }
        LastTeamError = error;
        NotifyStateChanged();
    }

    public async Task<StrixTeamStatus?> RefreshStrixTeamAsync(bool probe = false, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return null;

        if (!_strixTeamEnabled)
        {
            bool changed = IsProbingTeam || !string.Equals(LastTeamError, "Strix Team is disabled.", StringComparison.Ordinal);
            IsProbingTeam = false;
            LastTeamError = "Strix Team is disabled.";
            if (changed) NotifyStateChanged();
            return null;
        }

        var prevStatus = TeamStatus;
        string? prevError = LastTeamError;
        bool prevProbing = IsProbingTeam;

        if (probe)
        {
            IsProbingTeam = true;
            LastTeamError = null;
            if (!prevProbing || prevError != null)
            {
                NotifyStateChanged();
            }
        }

        try
        {
            var client = GetOrCreateStrixTeamClient();
            var status = await client.GetTeamStatusAsync(probe, cancellationToken).ConfigureAwait(false);
            LastTeamProbeUtc = DateTimeOffset.UtcNow;

            if (status.Ok)
            {
                TeamStatus = status;
                LastTeamError = null;
                return status;
            }

            TeamStatus = status.Members.Count > 0 ? status : null;
            LastTeamError = !string.IsNullOrWhiteSpace(status.Error)
                ? status.Error
                : $"Strix coordinator returned HTTP {status.StatusCode}.";
            return status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LastTeamError = "Team probe cancelled.";
            return null;
        }
        catch (Exception ex)
        {
            LastTeamProbeUtc = DateTimeOffset.UtcNow;
            LastTeamError = ex.Message;
            return null;
        }
        finally
        {
            bool probingChanged = IsProbingTeam;
            IsProbingTeam = false;
            bool statusChanged = !ReferenceEquals(prevStatus, TeamStatus);
            bool errorChanged = !string.Equals(prevError, LastTeamError, StringComparison.Ordinal);
            if (probingChanged || statusChanged || errorChanged)
            {
                NotifyStateChanged();
            }
        }
    }

    private static bool IsLoopbackEndpointUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return true;

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.IsLoopback;
    }

    public async Task<StrixTeamStatus?> ProbePeerCompactorRosterAsync(
        CancellationToken cancellationToken = default,
        bool strixEndpointExplicitlyConfigured = false)
    {
        if (DisablePeerCompactorOffload || cancellationToken.IsCancellationRequested)
            return null;

        if ((string.IsNullOrWhiteSpace(_strixTeamEndpoint) || !strixEndpointExplicitlyConfigured) &&
            IsLoopbackEndpointUrl(EndpointUrl))
        {
            return null;
        }

        try
        {
            var client = GetOrCreateStrixTeamClient();
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(2));
            var status = await client.GetTeamStatusAsync(probe: false, probeCts.Token).ConfigureAwait(false);
            if (status.Ok && status.Members.Count > 0)
            {
                TeamStatus = status;
                NotifyStateChanged();
                return status;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
        }

        return null;
    }

    public async Task<bool> ReloadStrixTeamAsync(CancellationToken ct = default)
    {
        if (!_strixTeamEnabled)
        {
            LastTeamError = "Strix Team is disabled.";
            NotifyStateChanged();
            return false;
        }

        IsProbingTeam = true;
        LastTeamError = null;
        NotifyStateChanged();

        try
        {
            var client = GetOrCreateStrixTeamClient();
            var reload = await client.ReloadTeamAsync(ct).ConfigureAwait(false);
            if (!reload.Ok)
            {
                LastTeamError = !string.IsNullOrWhiteSpace(reload.Error)
                    ? reload.Error
                    : $"Reload failed (HTTP {reload.StatusCode}).";
                return false;
            }

            var status = await client.GetTeamStatusAsync(probe: true, ct).ConfigureAwait(false);
            LastTeamProbeUtc = DateTimeOffset.UtcNow;
            if (status.Ok)
            {
                TeamStatus = status;
                LastTeamError = null;
            }
            else
            {
                LastTeamError = status.Error;
            }
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            LastTeamError = "Team reload cancelled.";
            return false;
        }
        catch (Exception ex)
        {
            LastTeamError = ex.Message;
            return false;
        }
        finally
        {
            IsProbingTeam = false;
            NotifyStateChanged();
        }
    }

    public async Task<StrixTeamDispatchResponse?> RunManualTeamDispatchAsync(
        IReadOnlyList<StrixTeamTaskInput> tasks,
        string? synthesisPrompt = null,
        CancellationToken ct = default)
    {
        if (!_strixTeamEnabled)
        {
            LastTeamError = "Strix Team is disabled.";
            NotifyStateChanged();
            return null;
        }

        if (tasks == null || tasks.Count == 0)
        {
            LastTeamError = "At least one task is required for Strix Team dispatch.";
            NotifyStateChanged();
            return null;
        }

        var toolInputs = new List<StrixTeamToolTaskInput>(tasks.Count);
        var initialLiveTasks = new List<LiveTeamTaskStatus>(tasks.Count);
        for (int i = 0; i < tasks.Count; i++)
        {
            var t = tasks[i];
            if (t == null || string.IsNullOrWhiteSpace(t.Prompt)) continue;
            string tid = string.IsNullOrWhiteSpace(t.Id) ? $"task_{i + 1}" : t.Id.Trim();
            string tmember = string.IsNullOrWhiteSpace(t.Member) ? "auto" : t.Member.Trim();
            toolInputs.Add(new StrixTeamToolTaskInput
            {
                Id = tid,
                Prompt = t.Prompt.Trim(),
                System = t.SystemPrompt,
                Member = tmember,
                PreferMember = string.IsNullOrWhiteSpace(t.PreferMember) ? null : t.PreferMember.Trim(),
                MaxTokens = t.MaxTokens,
                Temperature = t.Temperature
            });
            initialLiveTasks.Add(new LiveTeamTaskStatus
            {
                Id = tid,
                Member = string.IsNullOrWhiteSpace(t.PreferMember) ? tmember : t.PreferMember.Trim(),
                Status = "running"
            });
        }

        if (toolInputs.Count == 0)
        {
            LastTeamError = "No valid tasks with prompts were supplied for Strix Team dispatch.";
            NotifyStateChanged();
            return null;
        }

        var request = StrixTeamDispatchRequest.FromTaskInputs(
            toolInputs,
            synthesize: true,
            synthesizer: _strixSynthesizer,
            synthesisPrompt: synthesisPrompt,
            neuralese: _strixNeuraleseMode,
            hedgeMs: _strixHedgeMs > 0 ? _strixHedgeMs : null,
            defaultMaxTokens: 220);
        request.SynthesisMaxTokens = 650;

        BeginLiveTeamRun(initialLiveTasks);
        UpdateTeamDispatchActivity(
            isActive: true,
            summary: $"Dispatching {toolInputs.Count} parallel task(s) (neuralese: {_strixNeuraleseMode}, synth: {_strixSynthesizer})...",
            error: null);

        try
        {
            var client = GetOrCreateStrixTeamClient();
            var response = await client.DispatchStreamAsync(request, ApplyLiveTeamStreamEvent, ct).ConfigureAwait(false);
            IsSynthesisRunning = false;

            if (response.Ok)
            {
                int okCount = response.Tasks.Count(t => t.Ok);
                string doneSummary = $"Completed {okCount}/{response.Tasks.Count} task(s) in {response.TotalWallMs:F0}ms ({response.Speedup:F2}x speedup)";
                UpdateTeamDispatchActivity(isActive: false, summary: doneSummary, response: response, error: null);
            }
            else
            {
                string err = !string.IsNullOrWhiteSpace(response.Error)
                    ? response.Error
                    : $"Strix dispatch failed (HTTP {response.StatusCode}).";
                UpdateTeamDispatchActivity(isActive: false, summary: $"Dispatch failed: {err}", response: response, error: err);
            }

            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            IsSynthesisRunning = false;
            UpdateTeamDispatchActivity(isActive: false, summary: "Dispatch cancelled.", error: "Cancelled.");
            return null;
        }
        catch (Exception ex)
        {
            IsSynthesisRunning = false;
            UpdateTeamDispatchActivity(isActive: false, summary: $"Dispatch error: {ex.Message}", error: ex.Message);
            return null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StrixTeamClient? client;
        lock (_stateLock)
        {
            client = _strixTeamClient;
            _strixTeamClient = null;
        }
        client?.Dispose();
        if (_ownsMemoryService)
        {
            _memoryService.Dispose();
        }
    }

    public bool SwitchProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized;
        try
        {
            normalized = Path.GetFullPath(path.Trim().Trim('"', '\''));
        }
        catch
        {
            return false;
        }

        if (!Directory.Exists(normalized)) return false;

        lock (_stateLock)
        {
            if (!_projects.Any(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                _projects.Insert(0, normalized);
            }
            ActiveWorkspaceRoot = normalized;
        }
        _memoryService.SetWorkspaceRoot(normalized);
        _skillsService.Reload(normalized);
        SavePreferencesToDisk();
        NotifyStateChanged();
        return true;
    }

    public bool AddProject(string path) => SwitchProject(path);

    public bool RemoveProject(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        bool workspaceChanged = false;
        string newRoot = "";
        lock (_stateLock)
        {
            int idx = _projects.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 || _projects.Count <= 1) return false;

            string removed = _projects[idx];
            _projects.RemoveAt(idx);
            if (string.Equals(ActiveWorkspaceRoot, removed, StringComparison.OrdinalIgnoreCase))
            {
                ActiveWorkspaceRoot = _projects[0];
                newRoot = ActiveWorkspaceRoot;
                workspaceChanged = true;
            }
        }
        if (workspaceChanged)
        {
            _memoryService.SetWorkspaceRoot(newRoot);
            _skillsService.Reload(newRoot);
        }
        SavePreferencesToDisk();
        NotifyStateChanged();
        return true;
    }

    public void OpenSettingsModal(string tab = "general")
    {
        ActiveSettingsTab = string.IsNullOrWhiteSpace(tab) ? "general" : tab.Trim().ToLowerInvariant();
        IsSettingsModalOpen = true;
        NotifyStateChanged();
    }

    public void CloseSettingsModal()
    {
        IsSettingsModalOpen = false;
        NotifyStateChanged();
    }

    public void OpenMemoryModal(string tab = "curated")
    {
        string norm = string.IsNullOrWhiteSpace(tab) ? "curated" : tab.Trim().ToLowerInvariant();
        if (norm is not ("curated" or "traces" or "sessions" or "skills" or "sync")) norm = "curated";
        _activeMemoryModalTab = norm;
        IsMemoryModalOpen = true;
        NotifyStateChanged();
    }

    public void CloseMemoryModal()
    {
        IsMemoryModalOpen = false;
        NotifyStateChanged();
    }

    public void OpenRoutinesModal()
    {
        IsRoutinesModalOpen = true;
        NotifyStateChanged();
    }

    public void CloseRoutinesModal()
    {
        IsRoutinesModalOpen = false;
        NotifyStateChanged();
    }

    public void UpsertRemoteNode(RemoteNodeProfile profile)
    {
        if (profile == null || string.IsNullOrWhiteSpace(profile.EndpointUrl)) return;
        string normalizedId = string.IsNullOrWhiteSpace(profile.Id)
            ? Guid.NewGuid().ToString("N")[..8]
            : profile.Id.Trim();

        var sanitized = new RemoteNodeProfile
        {
            Id = normalizedId,
            Name = string.IsNullOrWhiteSpace(profile.Name) ? "Remote GPU Node" : profile.Name.Trim(),
            EndpointUrl = profile.EndpointUrl.Trim(),
            DefaultModel = profile.DefaultModel?.Trim() ?? "",
            ArchitectModel = profile.ArchitectModel?.Trim() ?? "",
            CoderModel = profile.CoderModel?.Trim() ?? "",
            Role = profile.Role is "Inference" or "Cluster" or "Worker" ? profile.Role : "Cluster",
            IsEnabled = profile.IsEnabled
        };

        lock (_stateLock)
        {
            int idx = _remoteNodes.FindIndex(n => string.Equals(n.Id, normalizedId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) _remoteNodes[idx] = sanitized;
            else _remoteNodes.Add(sanitized);

            if (string.IsNullOrEmpty(_activeRemoteNodeId))
            {
                _activeRemoteNodeId = sanitized.Id;
            }
        }

        SavePreferencesToDisk();
        NotifyStateChanged();
    }

    public void RemoveRemoteNode(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        bool changed;
        lock (_stateLock)
        {
            int idx = _remoteNodes.FindIndex(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
            changed = idx >= 0;
            if (changed)
            {
                _remoteNodes.RemoveAt(idx);
                if (string.Equals(_activeRemoteNodeId, id, StringComparison.OrdinalIgnoreCase))
                {
                    _activeRemoteNodeId = _remoteNodes.FirstOrDefault()?.Id ?? "";
                }
            }
        }

        if (changed)
        {
            SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public void SetActiveRemoteNode(string id)
    {
        RemoteNodeProfile? node;
        lock (_stateLock)
        {
            node = _remoteNodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
            if (node == null) return;
            _activeRemoteNodeId = node.Id;
        }

        Provider = ModelServerProvider.ClusterBeastCoder;
        EndpointUrl = node.EndpointUrl;
        if (!string.IsNullOrWhiteSpace(node.DefaultModel))
        {
            SelectedModel = node.DefaultModel;
        }
        ActiveSession.ModelSnapshot = GetModelDisplayName();
        SavePreferencesToDisk();
        NotifyStateChanged();
    }

    public RemoteNodeProfile? GetActiveRemoteNode()
    {
        lock (_stateLock)
        {
            return _remoteNodes.FirstOrDefault(n => string.Equals(n.Id, _activeRemoteNodeId, StringComparison.OrdinalIgnoreCase))
                ?? _remoteNodes.FirstOrDefault(n => n.IsEnabled);
        }
    }

    public async Task<bool> RequestToolApprovalAsync(string toolName, string summary, string? diffPreview, CancellationToken ct)
    {
        TaskCompletionSource<bool> tcs;
        lock (_stateLock)
        {
            _approvalTcs?.TrySetResult(false);
            tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _approvalTcs = tcs;
            PendingApproval = new PendingToolApproval
            {
                ToolName = toolName,
                ArgumentsSummary = summary,
                DiffPreview = diffPreview,
                IsDestructive = toolName.Equals("delete_file", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("run_command", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("write_file", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("edit_file", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("save_skill", StringComparison.OrdinalIgnoreCase)
                    || toolName.Equals("write_memory", StringComparison.OrdinalIgnoreCase)
            };
        }

        NotifyStateChanged();
        try
        {
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_approvalTcs, tcs))
                {
                    _approvalTcs = null;
                    PendingApproval = null;
                }
            }
            NotifyStateChanged();
        }
    }

    public void ResolveToolApproval(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_stateLock)
        {
            tcs = _approvalTcs;
            _approvalTcs = null;
            PendingApproval = null;
        }
        tcs?.TrySetResult(approved);
        NotifyStateChanged();
    }

    public void SetUiZoomPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 75, 175);
        if (UiZoomPercent == clamped) return;
        UiZoomPercent = clamped;
        SavePreferencesToDisk();
        NotifyStateChanged();
    }

    public void ZoomIn() => SetUiZoomPercent(UiZoomPercent + 10);
    public void ZoomOut() => SetUiZoomPercent(UiZoomPercent - 10);
    public void ResetZoom() => SetUiZoomPercent(100);

    private void LoadPreferencesFromDisk()
    {
        try
        {
            if (!File.Exists(_prefsPath)) return;
            string json = File.ReadAllText(_prefsPath, Encoding.UTF8);
            var payload = JsonSerializer.Deserialize(json, StudioJsonContext.Default.StudioPreferencesPayload);
            if (payload == null) return;

            UiZoomPercent = Math.Clamp(payload.UiZoomPercent == 0 ? 100 : payload.UiZoomPercent, 75, 175);
            _theme = string.IsNullOrWhiteSpace(payload.Theme) ? "dark" : payload.Theme.Trim().ToLowerInvariant();
            _accentPreset = StudioThemeService.NormalizePresetId(payload.AccentPreset);
            _isCompactHudMode = payload.IsCompactHudMode;
            _fontSizePx = payload.FontSizePx == 0 ? 14 : Math.Clamp(payload.FontSizePx, 11, 22);
            _showThinkingByDefault = payload.ShowThinkingByDefault;
            _autoExpandToolCards = payload.AutoExpandToolCards;
            _maxAgentTurns = payload.MaxAgentTurns <= 0 ? 50 : Math.Clamp(payload.MaxAgentTurns, 1, 250);
            _maxTokens = payload.MaxTokens <= 0 ? 16384 : Math.Clamp(payload.MaxTokens, 1, 131072);
            _requireDestructiveApproval = payload.RequireDestructiveApproval;
            _enableThinkingMode = payload.EnableThinkingMode ?? true;
            _preferTeamDispatchMode = payload.PreferTeamDispatchMode ?? false;
            _enableNpuMemoryEmbeddings = payload.EnableNpuMemoryEmbeddings;

            if (payload.StrixTeam != null)
            {
                _strixTeamEnabled = payload.StrixTeam.StrixTeamEnabled;
                if (!string.IsNullOrWhiteSpace(payload.StrixTeam.StrixTeamEndpoint))
                    _strixTeamEndpoint = payload.StrixTeam.StrixTeamEndpoint.Trim().TrimEnd('/');
                string mode = (payload.StrixTeam.StrixNeuraleseMode ?? "shorthand").Trim().ToLowerInvariant();
                _strixNeuraleseMode = mode is "shorthand" or "auto" or "off" ? mode : "shorthand";
                _strixSynthesizer = string.IsNullOrWhiteSpace(payload.StrixTeam.StrixSynthesizer)
                    ? "fastest"
                    : payload.StrixTeam.StrixSynthesizer.Trim();
                _strixHedgeMs = Math.Clamp(payload.StrixTeam.StrixHedgeMs, 0, 30000);
                _allowAutonomousTeamDispatch = payload.StrixTeam.AllowAutonomousTeamDispatch;
            }

            lock (_stateLock)
            {
                if (payload.Projects != null)
                {
                    foreach (string p in payload.Projects)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) &&
                            !_projects.Any(existing => string.Equals(existing, p, StringComparison.OrdinalIgnoreCase)))
                        {
                            _projects.Add(p);
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(payload.ActiveWorkspaceRoot) && Directory.Exists(payload.ActiveWorkspaceRoot))
                {
                    ActiveWorkspaceRoot = payload.ActiveWorkspaceRoot;
                    if (!_projects.Any(existing => string.Equals(existing, ActiveWorkspaceRoot, StringComparison.OrdinalIgnoreCase)))
                    {
                        _projects.Insert(0, ActiveWorkspaceRoot);
                    }
                }
                if (payload.RemoteNodes != null && payload.RemoteNodes.Count > 0)
                {
                    _remoteNodes.Clear();
                    _remoteNodes.AddRange(payload.RemoteNodes.Where(n => !string.IsNullOrWhiteSpace(n.EndpointUrl)));
                    _activeRemoteNodeId = payload.ActiveRemoteNodeId ?? _remoteNodes.FirstOrDefault()?.Id ?? "";
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to load preferences from '{_prefsPath}': {ex.Message}");
        }
    }

    private void SavePreferencesToDisk()
    {
        if (HeadlessNonInteractive) return;
        try
        {
            StudioPreferencesPayload payload;
            lock (_stateLock)
            {
                payload = new StudioPreferencesPayload
                {
                    UiZoomPercent = UiZoomPercent,
                    ActiveWorkspaceRoot = ActiveWorkspaceRoot,
                    Projects = _projects.ToList(),
                    Theme = _theme,
                    AccentPreset = _accentPreset,
                    IsCompactHudMode = _isCompactHudMode,
                    FontSizePx = _fontSizePx,
                    ShowThinkingByDefault = _showThinkingByDefault,
                    AutoExpandToolCards = _autoExpandToolCards,
                    MaxAgentTurns = _maxAgentTurns,
                    MaxTokens = _maxTokens,
                    RequireDestructiveApproval = _requireDestructiveApproval,
                    EnableThinkingMode = _enableThinkingMode,
                    PreferTeamDispatchMode = _preferTeamDispatchMode,
                    EnableNpuMemoryEmbeddings = _enableNpuMemoryEmbeddings,
                    RemoteNodes = _remoteNodes.ToList(),
                    ActiveRemoteNodeId = _activeRemoteNodeId,
                    StrixTeam = new StrixTeamConfig
                    {
                        StrixTeamEnabled = _strixTeamEnabled,
                        StrixTeamEndpoint = _strixTeamEndpoint,
                        StrixNeuraleseMode = _strixNeuraleseMode,
                        StrixSynthesizer = _strixSynthesizer,
                        StrixHedgeMs = _strixHedgeMs,
                        AllowAutonomousTeamDispatch = _allowAutonomousTeamDispatch
                    }
                };
            }
            string json = JsonSerializer.Serialize(payload, StudioJsonContext.Indented.StudioPreferencesPayload);
            AtomicWriteAllText(_prefsPath, json);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to save preferences to '{_prefsPath}': {ex.Message}");
        }
    }

    internal static bool IsValidSessionId(string? sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && ValidSessionIdRegex.IsMatch(sessionId);

    public void LoadSessionsFromDisk()
    {
        try
        {
            if (Directory.Exists(_sessionsDir))
            {
                var files = Directory.GetFiles(_sessionsDir, "*.json");
                lock (_stateLock)
                {
                    foreach (var file in files)
                    {
                        try
                        {
                            string json = File.ReadAllText(file, Encoding.UTF8);
                            var session = JsonSerializer.Deserialize(json, StudioJsonContext.Default.StudioSession);
                            if (session != null && IsValidSessionId(session.Id))
                            {
                                if (!_sessions.Any(s => s.Id == session.Id))
                                {
                                    _sessions.Add(session);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Trace.TraceWarning($"[GlacierStudioState] Failed to deserialize session '{file}': {ex.Message}");
                        }
                    }

                    // Keep default session first, then sort remaining by newest updated
                    if (_sessions.Count > 1)
                    {
                        var head = _sessions[0];
                        var tail = _sessions.Skip(1).OrderByDescending(s => s.UpdatedAt).ToList();
                        _sessions.Clear();
                        _sessions.Add(head);
                        _sessions.AddRange(tail);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to load sessions from disk: {ex.Message}");
        }
    }

    public void SaveSessionToDisk(StudioSession session)
    {
        if (!PersistSessions) return;
        try
        {
            if (!IsValidSessionId(session.Id)) return;
            string filePath = Path.Combine(_sessionsDir, $"{session.Id}.json");
            string json = JsonSerializer.Serialize(session, StudioJsonContext.Indented.StudioSession);
            AtomicWriteAllText(filePath, json);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to save session '{session.Id}': {ex.Message}");
        }
    }

    public async Task SaveSessionToDiskAsync(StudioSession session, CancellationToken ct = default)
    {
        if (!PersistSessions) return;
        try
        {
            if (!IsValidSessionId(session.Id)) return;
            string filePath = Path.Combine(_sessionsDir, $"{session.Id}.json");
            string json = JsonSerializer.Serialize(session, StudioJsonContext.Indented.StudioSession);
            await AtomicWriteAllTextAsync(filePath, json, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to save session async '{session.Id}': {ex.Message}");
        }
    }

    internal string SecretsFilePath => _secretsPath;

    private static string ResolveUserSecretsPath(string workspaceRoot)
    {
        string baseAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseAppData))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            baseAppData = string.IsNullOrWhiteSpace(home)
                ? Path.GetTempPath()
                : Path.Combine(home, ".local", "share");
        }

        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        byte[] hash = System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? normalizedRoot.ToLowerInvariant() : normalizedRoot));
        string vaultKey = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        string vaultDir = Path.Combine(baseAppData, "GlacierStudio", "vaults", vaultKey);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                Directory.CreateDirectory(vaultDir);
                File.SetUnixFileMode(vaultDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Trace.TraceWarning($"[GlacierStudioState] Could not set 0700 mode on '{vaultDir}': {ex.Message}");
            }
        }
        return Path.Combine(vaultDir, "secrets.enc.json");
    }

    public void SaveProviderApiKey(ModelServerProvider provider, string apiKey, string? keyFilePath = null)
    {
        var payload = LoadSecretsPayload();
        string providerKey = provider.ToString();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            payload.EncryptedProviderKeys.Remove(providerKey);
            lock (_stateLock)
            {
                _sessionApiKeys.Remove(provider);
            }
        }
        else
        {
            string encrypted = StudioSecretProtector.Encrypt(apiKey, keyFilePath);
            if (!string.IsNullOrEmpty(encrypted))
            {
                payload.EncryptedProviderKeys[providerKey] = encrypted;
            }
            lock (_stateLock)
            {
                _sessionApiKeys[provider] = apiKey;
            }
        }

        string json = JsonSerializer.Serialize(payload, StudioJsonContext.Indented.StudioEncryptedSecretsPayload);
        AtomicWriteAllText(_secretsPath, json, restrictPermissions: true);
        NotifyStateChanged();
    }

    public bool HasSavedApiKey(ModelServerProvider provider, string? keyFilePath = null)
    {
        var payload = LoadSecretsPayload();
        return payload.EncryptedProviderKeys.TryGetValue(provider.ToString(), out string? encrypted) &&
               !string.IsNullOrWhiteSpace(encrypted);
    }

    public void ClearSavedApiKey(ModelServerProvider provider, string? keyFilePath = null)
    {
        SaveProviderApiKey(provider, "", keyFilePath);
    }

    public string GetApiKeyStorageKind(ModelServerProvider provider)
    {
        if (HasSavedApiKey(provider))
            return "Vault";

        string? envKey = provider switch
        {
            ModelServerProvider.RemoteGemini => Environment.GetEnvironmentVariable("GEMINI_API_KEY"),
            ModelServerProvider.RemoteOpenAI => Environment.GetEnvironmentVariable("OPENAI_API_KEY"),
            _ => null
        };
        if (!string.IsNullOrEmpty(envKey))
            return "Environment";

        lock (_stateLock)
        {
            if (_sessionApiKeys.TryGetValue(provider, out string? sessionKey) && !string.IsNullOrEmpty(sessionKey))
                return "Session";
        }

        return "None";
    }

    public string LoadProviderApiKey(ModelServerProvider provider, string? keyFilePath = null)
    {
        var payload = LoadSecretsPayload();
        if (!payload.EncryptedProviderKeys.TryGetValue(provider.ToString(), out string? encrypted) ||
            string.IsNullOrWhiteSpace(encrypted))
        {
            return "";
        }

        return StudioSecretProtector.Decrypt(encrypted, keyFilePath);
    }

    private StudioEncryptedSecretsPayload LoadSecretsPayload()
    {
        try
        {
            if (!File.Exists(_secretsPath))
                return new StudioEncryptedSecretsPayload();
            string json = File.ReadAllText(_secretsPath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, StudioJsonContext.Default.StudioEncryptedSecretsPayload)
                ?? new StudioEncryptedSecretsPayload();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierStudioState] Failed to load encrypted secrets from '{_secretsPath}': {ex.Message}");
            return new StudioEncryptedSecretsPayload();
        }
    }

    private static void AtomicWriteAllText(string path, string content, bool restrictPermissions = false)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var streamOpts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (restrictPermissions && !OperatingSystem.IsWindows())
            {
                streamOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, streamOpts))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(content);
                writer.Flush();
                if (restrictPermissions)
                {
                    fs.Flush(flushToDisk: true);
                }
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { Trace.TraceWarning($"[GlacierStudioState] Temp cleanup failed for '{tempPath}': {ex.Message}"); }
            }
            throw;
        }
    }

    private static async Task AtomicWriteAllTextAsync(string path, string content, CancellationToken ct, bool restrictPermissions = false)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var streamOpts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous
            };
            if (restrictPermissions && !OperatingSystem.IsWindows())
            {
                streamOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var fs = new FileStream(tempPath, streamOpts))
            await using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) { Trace.TraceWarning($"[GlacierStudioState] Temp cleanup failed for '{tempPath}': {ex.Message}"); }
            }
            throw;
        }
    }

    public void SaveActiveSession()
    {
        var session = ActiveSession;
        session.UpdatedAt = DateTime.Now;
        SaveSessionToDisk(session);
    }

    public async Task SaveActiveSessionAsync(CancellationToken ct = default)
    {
        var session = ActiveSession;
        session.UpdatedAt = DateTime.Now;
        await SaveSessionToDiskAsync(session, ct).ConfigureAwait(false);
    }

    public StudioSession ForkSessionAtMessage(string sourceSessionId, string messageId)
    {
        if (string.IsNullOrWhiteSpace(sourceSessionId))
            throw new ArgumentException("Source session ID cannot be null or whitespace.", nameof(sourceSessionId));
        if (string.IsNullOrWhiteSpace(messageId))
            throw new ArgumentException("Message ID cannot be null or whitespace.", nameof(messageId));

        StudioSession forked;
        lock (_stateLock)
        {
            var source = _sessions.FirstOrDefault(s => string.Equals(s.Id, sourceSessionId, StringComparison.Ordinal));
            if (source == null)
                throw new ArgumentException($"Session '{sourceSessionId}' was not found.", nameof(sourceSessionId));

            int matchIndex = source.Messages.FindIndex(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
            if (matchIndex < 0)
                throw new ArgumentException($"Message '{messageId}' was not found in session '{sourceSessionId}'.", nameof(messageId));

            string sourceTitle = string.IsNullOrWhiteSpace(source.Title) ? "New Conversation" : source.Title;
            string forkTitle = sourceTitle.EndsWith(" (Fork)", StringComparison.OrdinalIgnoreCase)
                ? sourceTitle
                : $"{sourceTitle} (Fork)";

            var clonedMessages = new List<ChatMessage>(matchIndex + 1);
            int clonedTokens = 0;
            for (int i = 0; i <= matchIndex; i++)
            {
                var srcMsg = source.Messages[i];
                var clonedToolCalls = new List<AgentToolCallRecord>(srcMsg.ToolCalls?.Count ?? 0);
                if (srcMsg.ToolCalls != null)
                {
                    foreach (var tc in srcMsg.ToolCalls)
                    {
                        clonedToolCalls.Add(new AgentToolCallRecord
                        {
                            Id = tc.Id,
                            ToolName = tc.ToolName,
                            ArgumentsJson = tc.ArgumentsJson,
                            ResultOutput = tc.ResultOutput,
                            IsSuccess = tc.IsSuccess,
                            IsPending = tc.IsPending,
                            Duration = tc.Duration,
                            IsExpanded = tc.IsExpanded
                        });
                    }
                }

                clonedMessages.Add(new ChatMessage
                {
                    Id = srcMsg.Id,
                    Role = srcMsg.Role,
                    Content = srcMsg.Content,
                    ThinkingContent = srcMsg.ThinkingContent,
                    Timestamp = srcMsg.Timestamp,
                    ToolCalls = clonedToolCalls,
                    ToolCallId = srcMsg.ToolCallId,
                    ToolName = srcMsg.ToolName,
                    IsError = srcMsg.IsError,
                    IsCancelled = srcMsg.IsCancelled,
                    ModelUsed = srcMsg.ModelUsed,
                    PromptTokens = srcMsg.PromptTokens,
                    CompletionTokens = srcMsg.CompletionTokens,
                    CachedTokens = srcMsg.CachedTokens,
                    FinishReason = srcMsg.FinishReason,
                    StrixMember = srcMsg.StrixMember,
                    PromptMs = srcMsg.PromptMs,
                    DecodeMs = srcMsg.DecodeMs,
                    ApiTokensPerSecond = srcMsg.ApiTokensPerSecond,
                    ExecutionPlan = srcMsg.ExecutionPlan,
                    IsPlanExpanded = srcMsg.IsPlanExpanded,
                    DurationSeconds = srcMsg.DurationSeconds,
                    TokensPerSecond = srcMsg.TokensPerSecond
                });
                clonedTokens += srcMsg.PromptTokens + srcMsg.CompletionTokens;
            }

            var now = DateTime.Now;
            forked = new StudioSession
            {
                Title = forkTitle,
                CreatedAt = now,
                UpdatedAt = now,
                ParentSessionId = source.Id,
                ForkedFromMessageId = messageId,
                WorkspaceRoot = source.WorkspaceRoot,
                ModelSnapshot = source.ModelSnapshot,
                Messages = clonedMessages,
                TotalTokensUsed = clonedTokens
            };

            while (_sessions.Any(s => string.Equals(s.Id, forked.Id, StringComparison.Ordinal)))
            {
                forked.Id = Guid.NewGuid().ToString("N")[..8];
            }

            _sessions.Insert(0, forked);
            _activeSessionId = forked.Id;
        }

        ActiveContextTokens = 0;
        _diffService.ClearSessionBaselines();
        SaveSessionToDisk(forked);
        NotifyStateChanged();
        return forked;
    }

    public StudioSession CreateNewSession(string title = "New Conversation")
    {
        var session = new StudioSession
        {
            Title = title,
            ModelSnapshot = GetModelDisplayName(),
            WorkspaceRoot = ActiveWorkspaceRoot
        };

        lock (_stateLock)
        {
            _sessions.Insert(0, session);
            _activeSessionId = session.Id;
        }
        ActiveContextTokens = 0;
        _diffService.ClearSessionBaselines();
        SaveSessionToDisk(session);
        NotifyStateChanged();
        return session;
    }

    public void SwitchSession(string sessionId)
    {
        StudioSession? target;
        bool prefsChanged = false;
        string? switchedWorkspaceRoot = null;
        lock (_stateLock)
        {
            target = _sessions.FirstOrDefault(s => s.Id == sessionId);
            if (target != null)
            {
                _activeSessionId = target.Id;
                if (!string.IsNullOrWhiteSpace(target.WorkspaceRoot) && Directory.Exists(target.WorkspaceRoot))
                {
                    if (!string.Equals(ActiveWorkspaceRoot, target.WorkspaceRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        switchedWorkspaceRoot = target.WorkspaceRoot;
                    }
                    ActiveWorkspaceRoot = target.WorkspaceRoot;
                    if (!_projects.Any(p => string.Equals(p, target.WorkspaceRoot, StringComparison.OrdinalIgnoreCase)))
                    {
                        _projects.Insert(0, target.WorkspaceRoot);
                    }
                    prefsChanged = true;
                }
            }
        }

        if (target != null)
        {
            ActiveContextTokens = 0;
            _diffService.ClearSessionBaselines();
            if (switchedWorkspaceRoot != null)
            {
                _memoryService.SetWorkspaceRoot(switchedWorkspaceRoot);
                _skillsService.Reload(switchedWorkspaceRoot);
            }
            if (prefsChanged) SavePreferencesToDisk();
            NotifyStateChanged();
        }
    }

    public void DeleteSession(string sessionId)
    {
        StudioSession? target;
        bool needNewDefault = false;
        lock (_stateLock)
        {
            target = _sessions.FirstOrDefault(s => s.Id == sessionId);
            if (target == null) return;
            _sessions.Remove(target);
            if (_activeSessionId == sessionId)
            {
                var next = _sessions.FirstOrDefault();
                if (next != null)
                {
                    _activeSessionId = next.Id;
                }
                else
                {
                    needNewDefault = true;
                }
            }
        }

        if (IsValidSessionId(sessionId))
        {
            try
            {
                string filePath = Path.Combine(_sessionsDir, $"{sessionId}.json");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[GlacierStudioState] Failed to delete session file '{sessionId}': {ex.Message}");
            }
        }

        if (needNewDefault)
        {
            CreateNewSession();
            return;
        }
        NotifyStateChanged();
    }

    public int DeleteSessions(IEnumerable<string> sessionIds)
    {
        if (sessionIds == null) return 0;
        var targetIds = new HashSet<string>(
            sessionIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.Ordinal);
        if (targetIds.Count == 0) return 0;

        var deletedIds = new List<string>();
        bool activeDeleted = false;
        bool needNewDefault = false;

        lock (_stateLock)
        {
            for (int i = _sessions.Count - 1; i >= 0; i--)
            {
                var session = _sessions[i];
                if (!targetIds.Contains(session.Id))
                    continue;

                if (string.Equals(session.Id, _activeSessionId, StringComparison.Ordinal))
                {
                    activeDeleted = true;
                }
                deletedIds.Add(session.Id);
                _sessions.RemoveAt(i);
            }

            if (deletedIds.Count == 0)
            {
                return 0;
            }

            if (activeDeleted)
            {
                _touchedFiles.Clear();
                var next = _sessions.FirstOrDefault();
                if (next != null)
                {
                    _activeSessionId = next.Id;
                }
                else
                {
                    _activeSessionId = "";
                    needNewDefault = true;
                }
            }
        }

        if (activeDeleted)
        {
            ActiveContextTokens = 0;
            _diffService.ClearSessionBaselines();
        }

        foreach (string id in deletedIds)
        {
            if (!IsValidSessionId(id)) continue;
            try
            {
                string filePath = Path.Combine(_sessionsDir, $"{id}.json");
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[GlacierStudioState] Failed to delete session file '{id}': {ex.Message}");
            }
        }

        if (needNewDefault)
        {
            CreateNewSession();
        }
        else
        {
            NotifyStateChanged();
        }

        return deletedIds.Count;
    }

    public string ExportActiveSessionAsJson()
    {
        return JsonSerializer.Serialize(ActiveSession, StudioJsonContext.Indented.StudioSession);
    }

    public string ExportActiveSessionAsMarkdown()
    {
        var session = ActiveSession;
        var sb = new StringBuilder();
        sb.AppendLine($"# {session.Title}");
        sb.AppendLine();
        sb.AppendLine($"> **Model**: {session.ModelSnapshot}  ");
        sb.AppendLine($"> **Created**: {session.CreatedAt:yyyy-MM-dd HH:mm:ss}  ");
        sb.AppendLine($"> **Updated**: {session.UpdatedAt:yyyy-MM-dd HH:mm:ss}  ");
        sb.AppendLine($"> **Messages**: {session.Messages.Count}  ");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        foreach (var msg in session.Messages)
        {
            string sender = msg.Role switch
            {
                "assistant" => "🤖 Assistant (Glacier Agent)",
                "user" => "👤 User",
                "system" => "⚙️ System",
                "tool" => $"🛠️ Tool ({msg.ToolName ?? "Unknown"})",
                _ => msg.Role
            };

            sb.AppendLine($"### {sender} — *{msg.Timestamp:HH:mm:ss}*");
            sb.AppendLine();

            if (!string.IsNullOrEmpty(msg.ThinkingContent))
            {
                sb.AppendLine("<details>");
                sb.AppendLine("<summary>🧠 Thought Process</summary>");
                sb.AppendLine();
                sb.AppendLine(msg.ThinkingContent);
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            if (msg.ToolCalls.Count > 0)
            {
                foreach (var tc in msg.ToolCalls)
                {
                    sb.AppendLine($"**Tool Invocation**: `{tc.ToolName}` ({tc.Duration.TotalMilliseconds:F0} ms)");
                    sb.AppendLine("```json");
                    sb.AppendLine(tc.ArgumentsJson);
                    sb.AppendLine("```");
                    if (!string.IsNullOrEmpty(tc.ResultOutput))
                    {
                        sb.AppendLine("**Result**:");
                        sb.AppendLine("```");
                        sb.AppendLine(tc.ResultOutput);
                        sb.AppendLine("```");
                    }
                    sb.AppendLine();
                }
            }

            if (!string.IsNullOrEmpty(msg.Content))
            {
                sb.AppendLine(msg.Content);
                sb.AppendLine();
            }

            sb.AppendLine("---");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string ExportActiveSessionToDisk(string format)
    {
        Directory.CreateDirectory(_exportsDir);
        string safeTitle = string.Join("_", ActiveSession.Title.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "Session";
        if (safeTitle.Length > 40) safeTitle = safeTitle.Substring(0, 40);

        var session = ActiveSession;
        string safeId = IsValidSessionId(session.Id) ? session.Id : Guid.NewGuid().ToString("N")[..8];
        string ext = format.Equals("json", StringComparison.OrdinalIgnoreCase) ? "json" : "md";
        string fileName = $"{safeTitle}_{safeId}.{ext}";
        string filePath = Path.Combine(_exportsDir, fileName);

        string content = ext == "json" ? ExportActiveSessionAsJson() : ExportActiveSessionAsMarkdown();
        AtomicWriteAllText(filePath, content);
        return filePath;
    }

    public IReadOnlyList<string> GetModelPresetsForProvider(ModelServerProvider provider) => provider switch
    {
        ModelServerProvider.LocalOllama =>
        [
            "llama3.2",
            "llama3.1:8b",
            "qwen2.5-coder:7b",
            "deepseek-r1:8b",
            "mistral",
            "phi3:mini"
        ],
        ModelServerProvider.LocalGlacierInference =>
        [
            "Glacier-Grandmaster-7B-Q4_K_M",
            "Glacier-Grandmaster-4B-Q4_K_M",
            "Qwen3-4B-Instruct-2507-Q4_K_M",
            "Qwen2.5-7B-Instruct-1M-Q4_K_M",
            "DeepSeek-R1-Distill-Qwen-7B-Q4_K_M",
            "Glacier-Architect-Coder-14B-Grandmaster-Q4_K_M",
            "Glacier-Architect-Coder-14B-Q4_K_M",
            "DeepSeek-R1-Distill-Qwen-14B-Q4_K_M"
        ],
        ModelServerProvider.LocalGlacierDistributed =>
        [
            "Glacier-Architect-Coder-14B-Grandmaster-Q4_K_M",
            "Glacier-Architect-Coder-14B-Q4_K_M",
            "DeepSeek-R1-Distill-Qwen-14B-Q4_K_M",
            "Qwen3-4B-Instruct-2507-Q4_K_M",
            "Qwen2.5-7B-Instruct-1M-Q4_K_M"
        ],
        ModelServerProvider.LocalNpuSidecar =>
        [
            "qwen3.5-9b",
            "qwen3-4b",
            "lfm2.5-1.2b",
            "gemma-3-4b",
            "llama3.2:3b"
        ],
        ModelServerProvider.ClusterBeastCoder =>
        [
            "qwen2.5-coder-14b-instruct-q3_k_m",
            "qwen2.5-coder-7b-instruct",
            "DeepSeek-R1-Distill-Qwen-14B-Q4_K_M"
        ],
        ModelServerProvider.LocalLMStudio =>
        [
            "local-model",
            "qwen2.5-coder-7b-instruct",
            "deepseek-r1-distill-qwen-14b",
            "meta-llama-3.1-8b-instruct"
        ],
        ModelServerProvider.RemoteGemini =>
        [
            "gemini-2.5-flash",
            "gemini-2.5-pro",
            "gemini-2.0-flash-exp",
            "gemini-1.5-pro"
        ],
        ModelServerProvider.RemoteOpenAI =>
        [
            "gpt-4o",
            "gpt-4o-mini",
            "o1-preview",
            "o1-mini",
            "gpt-3.5-turbo"
        ],
        _ => ["custom-model"]
    };

    public void SetProvider(ModelServerProvider provider)
    {
        Provider = provider;
        switch (provider)
        {
            case ModelServerProvider.LocalOllama:
                EndpointUrl = "http://127.0.0.1:11434/v1";
                SelectedModel = "llama3.2";
                break;
            case ModelServerProvider.LocalGlacierInference:
                EndpointUrl = "http://127.0.0.1:5055/v1";
                SelectedModel = "Glacier-Grandmaster-7B-Q4_K_M";
                break;
            case ModelServerProvider.LocalGlacierDistributed:
                EndpointUrl = "http://127.0.0.1:8080/v1";
                SelectedModel = "Glacier-Architect-Coder-14B-Grandmaster-Q4_K_M";
                break;
            case ModelServerProvider.LocalNpuSidecar:
                EndpointUrl = "http://127.0.0.1:52625/v1";
                SelectedModel = "qwen3.5-9b";
                break;
            case ModelServerProvider.ClusterBeastCoder:
                var activeNode = GetActiveRemoteNode();
                EndpointUrl = activeNode?.EndpointUrl ?? ResolveDefaultClusterEndpointUrl();
                SelectedModel = !string.IsNullOrWhiteSpace(activeNode?.DefaultModel)
                    ? activeNode.DefaultModel
                    : "qwen2.5-coder-14b-instruct-q3_k_m";
                break;
            case ModelServerProvider.LocalLMStudio:
                EndpointUrl = "http://127.0.0.1:1234/v1";
                SelectedModel = "local-model";
                break;
            case ModelServerProvider.RemoteGemini:
                EndpointUrl = "https://generativelanguage.googleapis.com/v1beta/openai";
                SelectedModel = "gemini-2.5-flash";
                EnsureProviderApiKeyLoaded(provider, "GEMINI_API_KEY");
                break;
            case ModelServerProvider.RemoteOpenAI:
                EndpointUrl = "https://api.openai.com/v1";
                SelectedModel = "gpt-4o";
                EnsureProviderApiKeyLoaded(provider, "OPENAI_API_KEY");
                break;
            case ModelServerProvider.RemoteCustom:
                EnsureProviderApiKeyLoaded(provider, null);
                break;
        }

        ActiveSession.ModelSnapshot = GetModelDisplayName();
        NotifyStateChanged();
    }

    private void EnsureProviderApiKeyLoaded(ModelServerProvider provider, string? envVarName)
    {
        lock (_stateLock)
        {
            if (_sessionApiKeys.TryGetValue(provider, out string? existing) && !string.IsNullOrEmpty(existing))
                return;
        }

        string loaded = LoadProviderApiKey(provider);
        if (string.IsNullOrEmpty(loaded) && !string.IsNullOrEmpty(envVarName))
        {
            loaded = Environment.GetEnvironmentVariable(envVarName) ?? "";
        }

        if (!string.IsNullOrEmpty(loaded))
        {
            lock (_stateLock)
            {
                _sessionApiKeys[provider] = loaded;
            }
        }
    }

    public string GetModelDisplayName() => Provider switch
    {
        ModelServerProvider.LocalOllama => $"Ollama · {SelectedModel}",
        ModelServerProvider.LocalGlacierInference => $"Glacier.Inference · {SelectedModel}",
        ModelServerProvider.LocalGlacierDistributed => $"Glacier.Distributed · {SelectedModel}",
        ModelServerProvider.LocalNpuSidecar => $"NPU Sidecar · {SelectedModel}",
        ModelServerProvider.ClusterBeastCoder => $"Remote Cluster · {SelectedModel}",
        ModelServerProvider.LocalLMStudio => $"LM Studio · {SelectedModel}",
        ModelServerProvider.LocalCustom => $"Local · {SelectedModel}",
        ModelServerProvider.RemoteGemini => $"Gemini · {SelectedModel}",
        ModelServerProvider.RemoteOpenAI => $"OpenAI · {SelectedModel}",
        ModelServerProvider.RemoteCustom => $"Cloud · {SelectedModel}",
        _ => SelectedModel
    };

    public static string ResolveDefaultClusterEndpointUrl() =>
        Environment.GetEnvironmentVariable("GLACIER_CLUSTER_URL") ?? "http://127.0.0.1:8080/v1";

    public static string ResolveDefaultModelsRootDir() =>
        Environment.GetEnvironmentVariable("GLACIER_MODELS_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".glacier", "models");

    public void NotifyStateChanged()
    {
        Volatile.Write(ref _lastStreamNotifyTickMs, Environment.TickCount64);
        OnStateChanged?.Invoke();
    }

    public void NotifyStreamingStateChanged()
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastStreamNotifyTickMs);
        if (now - prev >= 60 && Interlocked.CompareExchange(ref _lastStreamNotifyTickMs, now, prev) == prev)
        {
            OnStateChanged?.Invoke();
        }
    }
}

