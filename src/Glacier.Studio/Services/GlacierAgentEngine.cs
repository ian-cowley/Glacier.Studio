using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public class GlacierAgentEngine : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly GlacierStudioState _state;
    private readonly GlacierConsoleService _consoleService;
    private readonly GlacierDocTreePreviewService _docPreviewService;
    private readonly GlacierMcpManager _mcpManager;
    private readonly GlacierWorkspaceGraphService _graphService;
    private GlacierRuntimeLauncherService? _launcherService;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly object _ctsLock = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _scheduledTimers = new();
    private CancellationTokenSource? _currentCts;
    private bool _disposed;

    private string ActiveWorkspaceRoot =>
        !string.IsNullOrWhiteSpace(_state.ActiveWorkspaceRoot)
            ? _state.ActiveWorkspaceRoot
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

    public GlacierWorkspaceGraphService GraphService => _graphService;
    public GlacierRuntimeLauncherService? LauncherService
    {
        get => _launcherService;
        set => _launcherService = value;
    }

    public GlacierAgentEngine(
        HttpClient httpClient,
        GlacierStudioState state,
        GlacierConsoleService consoleService,
        GlacierDocTreePreviewService docPreviewService,
        GlacierMcpManager mcpManager,
        GlacierWorkspaceGraphService? graphService = null,
        GlacierRuntimeLauncherService? launcherService = null)
    {
        _httpClient = httpClient;
        _state = state;
        _consoleService = consoleService;
        _docPreviewService = docPreviewService;
        _mcpManager = mcpManager;
        _graphService = graphService ?? new GlacierWorkspaceGraphService(ActiveWorkspaceRoot);
        _launcherService = launcherService;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelAllScheduledTimers();
        lock (_ctsLock)
        {
            try { _currentCts?.Cancel(); } catch { }
            _currentCts?.Dispose();
            _currentCts = null;
        }
        _turnLock.Dispose();
    }

    private void CancelAllScheduledTimers()
    {
        foreach (var kvp in _scheduledTimers)
        {
            if (_scheduledTimers.TryRemove(kvp.Key, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }
        }
    }

    public void CancelCurrentExecution()
    {
        _state.IsCancelling = true;
        lock (_ctsLock)
        {
            try { _currentCts?.Cancel(); } catch { }
        }
        _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
        _state.StatusText = "Cancelled by user";
        _state.NotifyStateChanged();
    }

    public Task ProcessUserMessageAsync(string prompt)
        => ProcessUserMessageAsync(prompt, isScheduled: false);

    public async Task ProcessUserMessageAsync(string prompt, bool isScheduled)
    {
        if (string.IsNullOrWhiteSpace(prompt) || _disposed) return;

        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            CancellationTokenSource turnCts;
            lock (_ctsLock)
            {
                _currentCts?.Dispose();
                _currentCts = new CancellationTokenSource();
                turnCts = _currentCts;
            }
            var ct = turnCts.Token;

            var session = _state.ActiveSession;
            string workspaceRoot = ActiveWorkspaceRoot;
            _state.IsCancelling = false;
            _state.LastErrorCategory = null;

            session.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = prompt,
                Timestamp = DateTime.Now
            });
            session.UpdatedAt = DateTime.Now;

            if (session.Title == "New Conversation" || session.Title == "Initial Chat")
            {
                session.Title = prompt.Length > 28 ? prompt[..25] + "..." : prompt;
            }

            _state.NotifyStateChanged();

            await ExecutePromptCoreAsync(session, workspaceRoot, prompt, isScheduled, ct).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public async Task RegenerateLastResponseAsync()
    {
        if (_disposed) return;

        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            var session = _state.ActiveSession;
            int lastUserIdx = session.Messages.FindLastIndex(m => m.Role == "user");
            if (lastUserIdx < 0) return;

            string prompt = session.Messages[lastUserIdx].Content;
            if (lastUserIdx + 1 < session.Messages.Count)
            {
                session.Messages.RemoveRange(lastUserIdx + 1, session.Messages.Count - (lastUserIdx + 1));
            }
            session.UpdatedAt = DateTime.Now;
            _state.NotifyStateChanged();

            CancellationTokenSource turnCts;
            lock (_ctsLock)
            {
                _currentCts?.Dispose();
                _currentCts = new CancellationTokenSource();
                turnCts = _currentCts;
            }

            await ExecutePromptCoreAsync(session, ActiveWorkspaceRoot, prompt, isScheduled: false, turnCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public async Task EditUserMessageAndReplayAsync(string messageId, string newContent)
    {
        if (_disposed || string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(newContent)) return;

        await _turnLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            var session = _state.ActiveSession;
            int idx = session.Messages.FindIndex(m => m.Id == messageId && m.Role == "user");
            if (idx < 0) return;

            string trimmed = newContent.Trim();
            session.Messages[idx].Content = trimmed;
            session.Messages[idx].Timestamp = DateTime.Now;
            if (idx + 1 < session.Messages.Count)
            {
                session.Messages.RemoveRange(idx + 1, session.Messages.Count - (idx + 1));
            }
            session.UpdatedAt = DateTime.Now;
            _state.NotifyStateChanged();

            CancellationTokenSource turnCts;
            lock (_ctsLock)
            {
                _currentCts?.Dispose();
                _currentCts = new CancellationTokenSource();
                turnCts = _currentCts;
            }

            await ExecutePromptCoreAsync(session, ActiveWorkspaceRoot, trimmed, isScheduled: false, turnCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task ExecutePromptCoreAsync(
        StudioSession session,
        string workspaceRoot,
        string prompt,
        bool isScheduled,
        CancellationToken ct)
    {
        if (prompt.StartsWith("/"))
        {
            await HandleSlashCommandAsync(session, workspaceRoot, prompt, isScheduled, ct).ConfigureAwait(false);
            if (_state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }

        await RunAgentLoopAsync(session, workspaceRoot, prompt, ct).ConfigureAwait(false);
    }

    private async Task HandleSlashCommandAsync(
        StudioSession session,
        string workspaceRoot,
        string prompt,
        bool isScheduled,
        CancellationToken ct)
    {
        var parts = prompt.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();
        string args = parts.Length > 1 ? parts[1] : "";

        switch (cmd)
        {
            case "/help":
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = @"### ⚡ Glacier Super Agent Studio Slash Commands
- `/help`: Show available studio slash commands and usage guide.
- `/team <objective>`: Run autonomous heterogeneous agent team across Host (DeepSeek-R1) + Remote Node (Qwen-Coder).
- `/terminal <command>`: Directly run shell command in the interactive console.
- `/inspect <filepath>`: Load and preview any workspace file in the Glacier.DocTree viewer.
- `/graph [entity]`: Query the in-process `Glacier.Graph` Knowledge Graph ontology.
- `/mcp`: List all connected MCP servers and open MCP Settings.
- `/settings`: Open Glacier Studio Settings.
- `/clear`: Clear message history and working memory in the current session.
- `/reset`: Reset conversation state and session working memory.
- `/status`: Inspect active model, session state, and engine status.
- `/plan <objective>`: Formulate a multi-step structured engineering execution plan.
- `/goal <objective>`: Run autonomous goal-directed ReAct agent task.",
                    Timestamp = DateTime.Now
                });
                break;

            case "/clear":
            case "/reset":
                CancelAllScheduledTimers();
                session.Messages.Clear();
                session.WorkingMemory = new StudioWorkingMemory();
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "Conversation history and session working memory cleared. Ready for your instructions.",
                    Timestamp = DateTime.Now
                });
                break;

            case "/status":
                var activeModel = _state.SelectedModel ?? "Default";
                var statusReport = $"### 📊 Glacier Studio Status\n" +
                                   $"- **Session**: `{session.Title}` (ID: `{session.Id}`)\n" +
                                   $"- **Active Model**: `{activeModel}` (Provider: `{_state.Provider}`)\n" +
                                   $"- **Execution Status**: `{_state.ExecutionStatus}`\n" +
                                   $"- **Messages in History**: {session.Messages.Count}\n" +
                                   $"- **MCP Servers**: {_mcpManager.Servers.Count} configured\n" +
                                   $"- **Agent Mode**: {(_state.IsAgentMode ? "Enabled (Multi-Turn ReAct)" : "Disabled (Direct Chat)")}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = statusReport,
                    Timestamp = DateTime.Now
                });
                break;

            case "/graph":
                string graphTarget = string.IsNullOrWhiteSpace(args) ? "Workspace" : args.Trim();
                string graphSummary = await _graphService.QueryNeighborhoodSummaryAsync(graphTarget, maxEdges: 35, cancellationToken: ct).ConfigureAwait(false);
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = graphSummary,
                    Timestamp = DateTime.Now
                });
                break;

            case "/terminal":
                if (!string.IsNullOrWhiteSpace(args))
                {
                    if (isScheduled && GlacierConsoleService.ContainsDisallowedAgentShellConstruct(args, out string rejectReason))
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"⚠️ Scheduled `/terminal` command rejected: {rejectReason}",
                            IsError = true,
                            Timestamp = DateTime.Now
                        });
                        break;
                    }
                    _state.ActiveRightTab = "console";
                    _state.NotifyStateChanged();
                    var (exitCode, output) = await _consoleService.ExecuteCommandAsync(args, isScheduled ? "AGENT" : "USER", ct).ConfigureAwait(false);
                    session.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        Content = $"```powershell\n$ {args}\n# Exit code: {exitCode}\n{output}\n```",
                        Timestamp = DateTime.Now
                    });
                }
                break;

            case "/inspect":
                if (!string.IsNullOrWhiteSpace(args))
                {
                    if (TryResolveWorkspacePath(args, workspaceRoot, allowEmptyAsRoot: false, out string safeInspectPath, out string inspectErr))
                    {
                        await _docPreviewService.LoadFileAsync(safeInspectPath, ct).ConfigureAwait(false);
                        _state.ActiveRightTab = "doc";
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"Loaded **{args}** into Document Preview pane. Inspected with `Glacier.DocTree` AST.",
                            Timestamp = DateTime.Now
                        });
                    }
                    else
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = inspectErr,
                            IsError = true,
                            Timestamp = DateTime.Now
                        });
                    }
                }
                break;

            case "/mcp":
                var sb = new StringBuilder("### 🛠️ Connected MCP Servers & Tools\n\n");
                foreach (var s in _mcpManager.Servers)
                {
                    sb.AppendLine($"- **{s.Name}** (`{s.StatusMessage}`):");
                    foreach (var t in s.AvailableTools)
                    {
                        sb.AppendLine($"  - `{t}`");
                    }
                }
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = sb.ToString(),
                    Timestamp = DateTime.Now
                });
                _state.OpenSettingsModal("mcp");
                break;

            case "/settings":
                _state.OpenSettingsModal("general");
                break;

            case "/btw":
                await RunAgentLoopAsync(session, workspaceRoot, $"[FAST DIRECT ANSWER]: {args}", ct).ConfigureAwait(false);
                break;

            case "/compact":
                await CompactSessionHistoryAsync(session, ct).ConfigureAwait(false);
                break;

            case "/runtimes":
            case "/telemetry":
                _state.ActiveRightTab = "telemetry";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "Opened **Hardware & Inference Runtimes** panel in the right auxiliary drawer.",
                    Timestamp = DateTime.Now
                });
                break;

            case "/browser":
                await RunAgentLoopAsync(session, workspaceRoot, $"Please search the web or inspect online references for: {args}", ct).ConfigureAwait(false);
                break;

            case "/schedule":
                HandleScheduleCommand(session, args);
                break;

            case "/grill-me":
                await RunAgentLoopAsync(session, workspaceRoot, $"Please interview me thoroughly and ask probing questions to align on technical requirements and design decisions for: {args}", ct).ConfigureAwait(false);
                break;

            case "/plan":
            case "/goal":
                await RunAgentLoopAsync(session, workspaceRoot, $"Please formulate and execute a step-by-step plan for: {args}", ct).ConfigureAwait(false);
                break;

            case "/team":
            case "/teamwork":
            case "/cluster":
                await RunHeterogeneousTeamWorkflowAsync(session, workspaceRoot, args, ct).ConfigureAwait(false);
                break;

            default:
                if (cmd.StartsWith("/mcp:"))
                {
                    var segs = cmd.Substring(5).Split(':', 2);
                    if (segs.Length == 2)
                    {
                        string sName = segs[0];
                        string tName = segs[1];
                        string callArgs = string.IsNullOrWhiteSpace(args) ? "{}" : args;
                        string mcpOut = await _mcpManager.ExecuteMcpToolAsync(sName, tName, callArgs, ct).ConfigureAwait(false);
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"### 🛠️ MCP Result: `{sName}:{tName}`\n```json\n{mcpOut}\n```",
                            Timestamp = DateTime.Now
                        });
                        break;
                    }
                }
                await RunAgentLoopAsync(session, workspaceRoot, prompt, ct).ConfigureAwait(false);
                break;
        }

        _state.NotifyStateChanged();
    }

    private void HandleScheduleCommand(StudioSession session, string rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Usage: `/schedule <delay> <command-or-prompt>` (e.g. `/schedule 30s /status` or `/schedule 5m Run build health check`).",
                Timestamp = DateTime.Now
            });
            return;
        }

        var tokens = rawArgs.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 2 && TryParseDelayToken(tokens[0], out TimeSpan delay))
        {
            string instruction = tokens[1].Trim();
            DateTime fireAt = DateTime.Now.Add(delay);
            session.WorkingMemory.RecordFact($"Scheduled ({fireAt:HH:mm:ss}): {instruction}");
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"⏱ **Timer Armed**: Will execute `{instruction}` in **{delay.TotalSeconds:F2}s** (at `{fireAt:HH:mm:ss}`).",
                Timestamp = DateTime.Now
            });

            Guid timerId = Guid.NewGuid();
            var timerCts = new CancellationTokenSource();
            _scheduledTimers[timerId] = timerCts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, timerCts.Token).ConfigureAwait(false);
                    if (!_disposed && !timerCts.IsCancellationRequested)
                    {
                        await ProcessUserMessageAsync(instruction, isScheduled: true).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled via /clear, /reset, or engine dispose
                }
                catch (Exception ex)
                {
                    _consoleService.AddLog("SCHEDULE", $"Scheduled task failed: {ex.Message}", isError: true);
                }
                finally
                {
                    if (_scheduledTimers.TryRemove(timerId, out var removed))
                    {
                        removed.Dispose();
                    }
                }
            });
            return;
        }

        session.WorkingMemory.RecordFact($"Scheduled reminder: {rawArgs.Trim()}");
        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = $"⏱ **Reminder Recorded** in session working memory: *\"{rawArgs.Trim()}\"* (tip: prefix with a duration such as `30s` or `5m` to arm an automatic execution timer).",
            Timestamp = DateTime.Now
        });
    }

    private static bool TryParseDelayToken(string token, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        if (string.IsNullOrWhiteSpace(token)) return false;
        string trimmed = token.Trim().ToLowerInvariant();

        double multiplierSeconds = 1.0;
        string numericPart = trimmed;
        if (trimmed.EndsWith("ms") && trimmed.Length > 2)
        {
            multiplierSeconds = 0.001;
            numericPart = trimmed[..^2];
        }
        else if (trimmed.EndsWith("s") && trimmed.Length > 1)
        {
            multiplierSeconds = 1.0;
            numericPart = trimmed[..^1];
        }
        else if (trimmed.EndsWith("m") && trimmed.Length > 1)
        {
            multiplierSeconds = 60.0;
            numericPart = trimmed[..^1];
        }
        else if (trimmed.EndsWith("h") && trimmed.Length > 1)
        {
            multiplierSeconds = 3600.0;
            numericPart = trimmed[..^1];
        }
        else
        {
            return false;
        }

        if (double.TryParse(numericPart, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double val) && val > 0 && val <= 86400)
        {
            delay = TimeSpan.FromSeconds(val * multiplierSeconds);
            return true;
        }
        return false;
    }

    private static string CleanStreamControlTokens(string text)
    {
        if (!text.Contains("<|im_", StringComparison.Ordinal) && !text.Contains("<|endoftext|>", StringComparison.Ordinal))
            return text;
        return text
            .Replace("<|im_end|>", "", StringComparison.Ordinal)
            .Replace("<|endoftext|>", "", StringComparison.Ordinal)
            .Replace("<|im_start|>", "", StringComparison.Ordinal);
    }

    private async Task RunAgentLoopAsync(StudioSession session, string workspaceRoot, string initialPrompt, CancellationToken ct)
    {
        _state.ActiveTurnStartUtc = DateTime.UtcNow;
        _state.ActiveTurnSessionId = session.Id;
        _state.LastStreamChunkUtc = null;
        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
        _state.StatusText = _state.IsAgentMode ? "Architect: Formulating Strategic Plan..." : "Thinking...";
        _state.NotifyStateChanged();

        var stopwatch = Stopwatch.StartNew();

        int maxTurns = _state.IsAgentMode ? Math.Clamp(_state.MaxAgentTurns, 1, 50) : 1;
        int currentTurn = 0;
        int totalCompletionTokens = 0;
        ChatMessage? currentAssistantMsg = null;

        // Stage 1: Architect Cognitive Expansion Step via System-1 Intent Router
        AnalyzedDeveloperIntent? analyzedIntent = null;
        string? strategicPlan = null;
        if (_state.IsAgentMode)
        {
            analyzedIntent = GlacierIntentRouter.Analyze(initialPrompt, workspaceRoot);
            strategicPlan = analyzedIntent.StrategicPlan;
            _consoleService.AddLog("ARCHITECT", $"Strategic Plan formulated: [{analyzedIntent.Archetype}] Target: '{analyzedIntent.Target}' ({analyzedIntent.Confidence * 100f:F1}% conf, {analyzedIntent.LatencyMs:F2}ms)");
        }

        int turnToolCallsExecuted = 0;
        string lastToolSignature = "";
        int consecutiveDuplicateToolCalls = 0;

        int maxToolTurnsBeforeSynthesis = (analyzedIntent?.Archetype is DeveloperIntentArchetype.ArchitectureReview
            or DeveloperIntentArchetype.CodeSearch
            or DeveloperIntentArchetype.DocumentationAndSpecs)
            ? Math.Min(6, Math.Max(1, maxTurns - 1))
            : Math.Max(1, maxTurns - 1);

        try
        {
            while (currentTurn < maxTurns && !ct.IsCancellationRequested)
            {
                currentTurn++;
                bool isSynthesisTurn = _state.IsAgentMode && maxTurns > 1 &&
                    (currentTurn >= maxTurns ||
                     consecutiveDuplicateToolCalls >= 2 ||
                     (turnToolCallsExecuted >= maxToolTurnsBeforeSynthesis && currentTurn > maxToolTurnsBeforeSynthesis));

                _state.StatusText = isSynthesisTurn
                    ? "Phase 4: Synthesizing Ground-Truth Review..."
                    : $"Agent Cycle {currentTurn}/{maxTurns}...";
                _state.NotifyStateChanged();

                // Prepare OpenAI-compatible chat messages payload
                var messagesPayload = BuildMessagesPayload(session, workspaceRoot, strategicPlan, analyzedIntent, isSynthesisTurn);
                var toolsPayload = isSynthesisTurn ? new JsonArray() : GetToolsSchema(analyzedIntent);

                // Dual-tier routing resolution
                string targetEndpoint;
                string targetModel;
                AgentTurnTier turnTier = AgentTurnTier.LocalFastTool;

                if (_state.Provider == ModelServerProvider.LocalNpuSidecar)
                {
                    turnTier = AgentTurnTier.LocalFastTool;
                    if (_launcherService != null &&
                        _launcherService.TryGetOnlineNpuConfig(out string npuEndpoint, out string npuModel))
                    {
                        targetEndpoint = npuEndpoint;
                        targetModel = !string.IsNullOrWhiteSpace(npuModel)
                            ? npuModel
                            : _state.SelectedModel;
                    }
                    else
                    {
                        targetEndpoint = GlacierRuntimeLauncherService.NormalizeOpenAiV1Endpoint(_state.EndpointUrl);
                        targetModel = _state.SelectedModel;
                    }
                }
                else if (_state.Provider is ModelServerProvider.LocalGlacierDistributed or ModelServerProvider.ClusterBeastCoder)
                {
                    turnTier = GlacierIntentRouter.ResolveTurnTier(_state.Provider, analyzedIntent, currentTurn, isSynthesisTurn);

                    var activeRemoteNode = _state.GetActiveRemoteNode();
                    if (_state.Provider == ModelServerProvider.ClusterBeastCoder && activeRemoteNode != null)
                    {
                        targetEndpoint = activeRemoteNode.EndpointUrl;
                        targetModel = turnTier == AgentTurnTier.RemoteDeepReasoning && !string.IsNullOrWhiteSpace(activeRemoteNode.ArchitectModel)
                            ? activeRemoteNode.ArchitectModel
                            : (!string.IsNullOrWhiteSpace(activeRemoteNode.DefaultModel) ? activeRemoteNode.DefaultModel : _state.SelectedModel);
                    }
                    else
                    {
                        targetEndpoint = _launcherService != null
                            ? _launcherService.ResolveEndpointForTurn(turnTier)
                            : _state.EndpointUrl;

                        targetModel = _launcherService != null
                            ? _launcherService.ResolveModelForTurn(turnTier)
                            : _state.SelectedModel;
                    }
                }
                else if (_state.Provider == ModelServerProvider.LocalGlacierInference &&
                         _launcherService is { AllowNpuOffloadOnBusyGpu: true })
                {
                    turnTier = GlacierIntentRouter.ResolveTurnTier(_state.Provider, analyzedIntent, currentTurn, isSynthesisTurn);
                    if (turnTier == AgentTurnTier.LocalFastTool && _launcherService.ShouldUseNpuForLocalFastTool())
                    {
                        targetEndpoint = _launcherService.ResolveEndpointForTurn(turnTier);
                        targetModel = _launcherService.ResolveModelForTurn(turnTier);
                        _consoleService.AddLog("NPU", $"[NPU OFFLOAD]: Routing LocalFastTool turn {currentTurn} to NPU sidecar ({targetEndpoint}, {targetModel}).");
                    }
                    else
                    {
                        targetEndpoint = _state.EndpointUrl;
                        targetModel = _state.SelectedModel;
                    }
                }
                else
                {
                    targetEndpoint = _state.EndpointUrl;
                    targetModel = _state.SelectedModel;
                }

                // Create a distinct assistant message for this turn
                currentAssistantMsg = new ChatMessage
                {
                    Role = "assistant",
                    Timestamp = DateTime.Now,
                    ModelUsed = targetModel,
                    ExecutionPlan = currentTurn == 1 ? strategicPlan : null
                };
                session.Messages.Add(currentAssistantMsg);

                _state.ExecutionStatus = AgentExecutionStatus.StreamingResponse;
                _state.StatusText = isSynthesisTurn
                    ? $"Streaming Executive Synthesis ({targetModel})..."
                    : $"Streaming Turn {currentTurn} ({targetModel})...";
                _state.NotifyStateChanged();

                var contentStreamBuf = new StringBuilder();
                var reasoningStreamBuf = new StringBuilder();

                LlmStreamResult? streamResult = null;
                try
                {
                    streamResult = await StreamWithGpuBusyTrackingAsync(
                        targetEndpoint,
                        targetModel,
                        _state.ApiKey,
                        messagesPayload,
                        toolsPayload,
                        onContentDelta: delta =>
                        {
                            contentStreamBuf.Append(CleanStreamControlTokens(delta));
                            currentAssistantMsg.Content = contentStreamBuf.ToString();
                            _state.LastStreamChunkUtc = DateTime.UtcNow;
                            _state.NotifyStreamingStateChanged();
                        },
                        onReasoningDelta: delta =>
                        {
                            reasoningStreamBuf.Append(delta);
                            currentAssistantMsg.ThinkingContent = reasoningStreamBuf.ToString();
                            _state.LastStreamChunkUtc = DateTime.UtcNow;
                            _state.NotifyStreamingStateChanged();
                        },
                        ct).ConfigureAwait(false);

                    if (turnTier == AgentTurnTier.RemoteDeepReasoning && targetEndpoint == _launcherService?.BeastEndpointUrl)
                    {
                        _launcherService?.RecordRemoteSuccess();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (targetEndpoint == _launcherService?.BeastEndpointUrl || turnTier == AgentTurnTier.RemoteDeepReasoning)
                {
                    _launcherService?.RecordRemoteFailure(ex.Message);

                    string fallbackEndpoint = $"http://127.0.0.1:{_launcherService?.InferencePort ?? 5055}/v1";
                    string fallbackModel = _launcherService?.ResolveModelForTurn(AgentTurnTier.LocalFastTool) ?? _state.SelectedModel;

                    _consoleService.AddLog("HYBRID",
                        $"[FALLBACK]: Remote node error ({ex.Message}). Automatically failing over turn {currentTurn} to local standalone runtime ({fallbackEndpoint}).",
                        isError: true);

                    contentStreamBuf.Clear();
                    contentStreamBuf.Append($"> ⚠️ *Remote cluster node unavailable ({ex.Message}). Failing over to local model (`{fallbackModel}`).*\n\n");
                    currentAssistantMsg.Content = contentStreamBuf.ToString();
                    currentAssistantMsg.ModelUsed = fallbackModel;
                    _state.NotifyStateChanged();

                    try
                    {
                        streamResult = await StreamWithGpuBusyTrackingAsync(
                            fallbackEndpoint,
                            fallbackModel,
                            _state.ApiKey,
                            messagesPayload,
                            toolsPayload,
                            onContentDelta: delta =>
                            {
                                contentStreamBuf.Append(CleanStreamControlTokens(delta));
                                currentAssistantMsg.Content = contentStreamBuf.ToString();
                                _state.LastStreamChunkUtc = DateTime.UtcNow;
                                _state.NotifyStreamingStateChanged();
                            },
                            onReasoningDelta: delta =>
                            {
                                reasoningStreamBuf.Append(delta);
                                currentAssistantMsg.ThinkingContent = reasoningStreamBuf.ToString();
                                _state.LastStreamChunkUtc = DateTime.UtcNow;
                                _state.NotifyStreamingStateChanged();
                            },
                            ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception fallbackEx)
                    {
                        _consoleService.AddLog("SYSTEM", $"Local fallback failed: {fallbackEx.Message}", isError: true);
                        _state.ExecutionStatus = AgentExecutionStatus.Error;
                        _state.LastErrorCategory = "Network";
                        _state.StatusText = $"Endpoint Error: {fallbackEx.Message}";
                        currentAssistantMsg.IsError = true;
                        currentAssistantMsg.Content += $"### ⚠️ Model Endpoint Error\n\nCould not communicate with local fallback endpoint at `{fallbackEndpoint}`: `{fallbackEx.Message}`";
                        break;
                    }
                }
                catch (Exception ex)
                {
                    _consoleService.AddLog("SYSTEM", $"Model API error: {ex.Message}", isError: true);
                    _state.ExecutionStatus = AgentExecutionStatus.Error;
                    _state.LastErrorCategory = ex.Message.Contains("401", StringComparison.Ordinal) || ex.Message.Contains("403", StringComparison.Ordinal)
                        ? "Auth"
                        : "Network";
                    _state.StatusText = $"Endpoint Error: {ex.Message}";
                    currentAssistantMsg.IsError = true;
                    currentAssistantMsg.Content = $"### ⚠️ Model Endpoint Error\n\nCould not communicate with model endpoint at `{targetEndpoint}`: `{ex.Message}`\n\nPlease ensure the model server is running and reachable, or switch to a different provider in Settings.";
                    break;
                }

                if (streamResult == null) break;

                if (!string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                {
                    currentAssistantMsg.Content = CleanStreamControlTokens(currentAssistantMsg.Content).TrimEnd();
                }

                totalCompletionTokens += streamResult.CompletionTokens;
                currentAssistantMsg.PromptTokens = streamResult.PromptTokens;
                currentAssistantMsg.CompletionTokens = streamResult.CompletionTokens;
                if (streamResult.TotalTokens > 0)
                {
                    session.TotalTokensUsed += streamResult.TotalTokens;
                    _state.ActiveContextTokens = streamResult.TotalTokens;
                }

                // Fallback text-based tool call extraction from Content only (never execute tool calls from internal ReasoningContent)
                if (streamResult.ToolCalls.Count == 0 && !string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                {
                    var (extractedCalls, cleanedContent) = ExtractToolCallsFromContent(currentAssistantMsg.Content);
                    if (extractedCalls.Count > 0)
                    {
                        currentAssistantMsg.Content = cleanedContent;
                        if (!isSynthesisTurn)
                        {
                            streamResult.ToolCalls.AddRange(extractedCalls);
                        }
                        _state.NotifyStateChanged();
                    }
                }

                // Clavier Autonomous Auto-Bootstrapping for Turn 1 WebResearchAndNews
                if (streamResult.ToolCalls.Count == 0 && currentTurn == 1 && !isSynthesisTurn && _state.IsAgentMode)
                {
                    if (analyzedIntent?.Archetype == DeveloperIntentArchetype.WebResearchAndNews)
                    {
                        var urlMatch = Regex.Match(initialPrompt, @"https?://[^\s""'>]+|news\.google\.com", RegexOptions.IgnoreCase);
                        if (urlMatch.Success)
                        {
                            string targetUrl = urlMatch.Value;
                            if (!targetUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                targetUrl = "https://" + targetUrl;

                            _consoleService.AddLog("CLAVIER", $"Auto-executing Phase 1 Web Retrieval for: {targetUrl}");
                            streamResult.ToolCalls.Add(new ToolCallItem
                            {
                                Id = $"call_{Guid.NewGuid():N}"[..12],
                                Name = "fetch_web_url",
                                Arguments = JsonSerializer.Serialize(new FetchWebUrlArgsDto { Url = targetUrl }, StudioJsonContext.Default.FetchWebUrlArgsDto)
                            });
                        }
                        else
                        {
                            string cleanQuery = Regex.Replace(initialPrompt, @"^(?:please\s+|can\s+you\s+)?(?:search\s+for|find|get\s+news\s+on|browse|look\s+up|read\s+news\s+from|summarize)\s+", "", RegexOptions.IgnoreCase).Trim();
                            if (string.IsNullOrWhiteSpace(cleanQuery)) cleanQuery = "latest world news";

                            _consoleService.AddLog("CLAVIER", $"Auto-executing Phase 1 Web Search for: {cleanQuery}");
                            streamResult.ToolCalls.Add(new ToolCallItem
                            {
                                Id = $"call_{Guid.NewGuid():N}"[..12],
                                Name = "search_web",
                                Arguments = JsonSerializer.Serialize(new SearchWebArgsDto { Query = cleanQuery }, StudioJsonContext.Default.SearchWebArgsDto)
                            });
                        }

                        if (currentAssistantMsg.Content.Trim().Length < 50 || currentAssistantMsg.Content.Contains("unable to browse", StringComparison.OrdinalIgnoreCase))
                        {
                            currentAssistantMsg.Content = "";
                        }
                        _state.NotifyStateChanged();
                    }
                }

                if (isSynthesisTurn)
                {
                    streamResult.ToolCalls.Clear();
                    if (string.IsNullOrWhiteSpace(currentAssistantMsg.Content) || currentAssistantMsg.Content.Trim().Length < 120)
                    {
                        _consoleService.AddLog("CLAVIER", "Appending structured ground-truth synthesis from Working Memory & Knowledge Graph.");
                        string synthesized = SynthesizeGroundTruthReport(session, analyzedIntent);
                        currentAssistantMsg.Content = string.IsNullOrWhiteSpace(currentAssistantMsg.Content)
                            ? synthesized
                            : $"{currentAssistantMsg.Content.Trim()}\n\n{synthesized}";
                        _state.NotifyStateChanged();
                    }
                    break;
                }

                // If tool calls were returned, execute each tool
                if (streamResult.ToolCalls.Count > 0 && _state.IsAgentMode)
                {
                    _state.ExecutionStatus = AgentExecutionStatus.ExecutingTools;

                    for (int tcIdx = 0; tcIdx < streamResult.ToolCalls.Count; tcIdx++)
                    {
                        var toolCall = streamResult.ToolCalls[tcIdx];
                        if (ct.IsCancellationRequested)
                        {
                            break;
                        }

                        string sig = $"{toolCall.Name.ToLowerInvariant()}|{toolCall.Arguments}";
                        if (sig == lastToolSignature)
                        {
                            consecutiveDuplicateToolCalls++;
                        }
                        else
                        {
                            lastToolSignature = sig;
                            consecutiveDuplicateToolCalls = 0;
                        }

                        var toolRecord = new AgentToolCallRecord
                        {
                            Id = toolCall.Id,
                            ToolName = toolCall.Name,
                            ArgumentsJson = toolCall.Arguments
                        };
                        currentAssistantMsg.ToolCalls.Add(toolRecord);

                        _state.StatusText = $"Executing {toolCall.Name}...";
                        _state.NotifyStateChanged();

                        var toolSw = Stopwatch.StartNew();
                        var (isToolSuccess, toolResult) = await ExecuteToolAsync(session, workspaceRoot, toolCall.Name, toolCall.Arguments, ct).ConfigureAwait(false);
                        toolSw.Stop();
                        turnToolCallsExecuted++;

                        // Stage 4 Clavier Post-Tool Supervision (Error Recovery & Graph Path Resolution)
                        string? recoveryHint = GlacierIntentRouter.SuperviseToolExecution(
                            toolCall.Name,
                            toolCall.Arguments,
                            toolResult,
                            _graphService);

                        if (!string.IsNullOrEmpty(recoveryHint))
                        {
                            _consoleService.AddLog("CLAVIER", recoveryHint);
                            toolResult = $"{toolResult}\n\n{recoveryHint}";
                        }

                        toolRecord.IsSuccess = isToolSuccess;
                        toolRecord.Duration = toolSw.Elapsed;
                        toolRecord.ResultOutput = toolResult;

                        // Add tool message to session history for next turn
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = toolCall.Id,
                            ToolName = toolCall.Name,
                            Content = toolResult,
                            IsError = !isToolSuccess,
                            Timestamp = DateTime.Now
                        });
                    }

                    if (!ct.IsCancellationRequested)
                    {
                        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
                        _state.NotifyStateChanged();
                    }
                }
                else
                {
                    int sessionToolCount = session.Messages.Count(m => m.Role == "tool");

                    // If local model returned an empty completion after tool execution (e.g. context window limit reached),
                    // synthesize a ground-truth report from Working Memory, Knowledge Graph, and executed tool outputs.
                    if (currentAssistantMsg != null && string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                    {
                        if (sessionToolCount > 0)
                        {
                            _consoleService.AddLog("CLAVIER", "Local model returned empty completion after tool execution; synthesizing ground-truth report from Working Memory & Knowledge Graph.");
                            currentAssistantMsg.Content = SynthesizeGroundTruthReport(session, analyzedIntent);
                            _state.NotifyStateChanged();
                            break;
                        }
                        else if (string.IsNullOrWhiteSpace(currentAssistantMsg.ReasoningContent))
                        {
                            currentAssistantMsg.Content = $"*(Model `{_state.SelectedModel}` returned an empty response. Try clearing the thread with `/clear` or check the Terminal tab for inference server logs.)*";
                            _state.NotifyStateChanged();
                            break;
                        }
                    }

                    // Stage 4 Clavier In-Flight Step Supervision: evaluate whether the turn stalled or asked a timid question
                    if (_state.IsAgentMode && currentTurn < maxTurns && currentAssistantMsg != null && !string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                    {
                        var supervision = GlacierIntentRouter.SuperviseTurnCompletion(
                            currentAssistantMsg.Content,
                            currentTurn,
                            maxTurns,
                            sessionToolCount,
                            analyzedIntent,
                            session.WorkingMemory,
                            _graphService);

                        if (supervision.ShouldContinueAutonomously && !string.IsNullOrWhiteSpace(supervision.DirectiveMessage))
                        {
                            _consoleService.AddLog(
                                "CLAVIER",
                                $"In-Flight Step Supervisor ({supervision.Confidence * 100f:F1}% conf, {supervision.LatencyMs:F2}ms): {supervision.DirectiveMessage}");

                            session.Messages.Add(new ChatMessage
                            {
                                Role = "user",
                                Content = supervision.DirectiveMessage,
                                Timestamp = DateTime.Now
                            });
                            continue;
                        }
                    }

                    // No more tool calls and no pending phase transition, ReAct cycle finishes
                    break;
                }
            }

            stopwatch.Stop();
            _state.LastTurnDuration = stopwatch.Elapsed;
            double elapsedSeconds = stopwatch.Elapsed.TotalSeconds;

            if (totalCompletionTokens > 0 && elapsedSeconds > 0)
            {
                _state.LastTokensPerSecond = totalCompletionTokens / elapsedSeconds;
            }
            else
            {
                _state.LastTokensPerSecond = 0.0;
            }

            if (currentAssistantMsg != null)
            {
                currentAssistantMsg.DurationSeconds = elapsedSeconds;
                currentAssistantMsg.TokensPerSecond = _state.LastTokensPerSecond;
            }

            if (ct.IsCancellationRequested || _state.ExecutionStatus == AgentExecutionStatus.Cancelled)
            {
                _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
                _state.StatusText = "Cancelled by user";
                if (currentAssistantMsg != null)
                {
                    currentAssistantMsg.IsCancelled = true;
                    EnsureCancelledToolCallsBalanced(session, currentAssistantMsg);
                    if (!currentAssistantMsg.Content.Contains("Execution was cancelled"))
                    {
                        currentAssistantMsg.DurationSeconds = elapsedSeconds;
                        currentAssistantMsg.Content += "\n\n*(Execution was cancelled)*";
                    }
                }
            }
            else if (_state.ExecutionStatus != AgentExecutionStatus.Error)
            {
                _state.ExecutionStatus = AgentExecutionStatus.Completed;
                _state.StatusText = _state.LastTokensPerSecond > 0
                    ? $"Completed in {elapsedSeconds:F2}s ({_state.LastTokensPerSecond:F1} tok/s)"
                    : $"Completed in {elapsedSeconds:F2}s";
            }
        }
        catch (OperationCanceledException)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
            _state.StatusText = "Cancelled by user";
            if (currentAssistantMsg != null)
            {
                currentAssistantMsg.IsCancelled = true;
                EnsureCancelledToolCallsBalanced(session, currentAssistantMsg);
                currentAssistantMsg.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
                currentAssistantMsg.Content += "\n\n*(Execution was cancelled)*";
            }
        }
        catch (Exception ex)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Error;
            _state.LastErrorCategory ??= "Engine";
            _state.StatusText = $"Error: {ex.Message}";
            if (currentAssistantMsg != null)
            {
                currentAssistantMsg.IsError = true;
                currentAssistantMsg.DurationSeconds = stopwatch.Elapsed.TotalSeconds;
                currentAssistantMsg.Content += $"\n\n**Agent Execution Error:** `{ex.Message}`";
            }
        }
        finally
        {
            _state.IsCancelling = false;
            _state.ActiveTurnSessionId = null;
            _state.ActiveTurnStartUtc = null;
            _state.LastStreamChunkUtc = null;
            if (_state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            _state.NotifyStateChanged();
        }
    }

    private static void EnsureCancelledToolCallsBalanced(StudioSession session, ChatMessage assistantMsg)
    {
        if (assistantMsg.ToolCalls.Count == 0) return;
        foreach (var tc in assistantMsg.ToolCalls)
        {
            if (string.IsNullOrEmpty(tc.Id)) continue;
            bool hasToolMsg = session.Messages.Any(m => m.Role == "tool" && string.Equals(m.ToolCallId, tc.Id, StringComparison.Ordinal));
            if (!hasToolMsg)
            {
                session.Messages.Add(new ChatMessage
                {
                    Role = "tool",
                    ToolCallId = tc.Id,
                    ToolName = tc.ToolName,
                    Content = "[Cancelled by user]",
                    IsError = true,
                    Timestamp = DateTime.Now
                });
            }
        }
    }

    private async Task RunHeterogeneousTeamWorkflowAsync(StudioSession session, string workspaceRoot, string objective, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(objective))
        {
            objective = "Design and implement a high-throughput lock-free concurrency primitive with benchmark suite.";
        }

        var sw = Stopwatch.StartNew();

        _state.ActiveTurnStartUtc = DateTime.UtcNow;
        _state.ActiveTurnSessionId = session.Id;
        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
        _state.StatusText = "Agent Team Active: Spawning Host + Remote Cluster Subagents...";
        _state.NotifyStateChanged();

        var remoteNode = _state.GetActiveRemoteNode();
        string hostUrl = $"http://127.0.0.1:{_launcherService?.DistributedHttpPort ?? 8080}/v1";
        string hostModel = !string.IsNullOrWhiteSpace(remoteNode?.ArchitectModel)
            ? remoteNode.ArchitectModel
            : "DeepSeek-R1-Distill-Qwen-14B-Q4_K_M";
        string remoteUrl = remoteNode?.EndpointUrl ?? _launcherService?.BeastEndpointUrl ?? GlacierStudioState.ResolveDefaultClusterEndpointUrl();
        string remoteModel = !string.IsNullOrWhiteSpace(remoteNode?.CoderModel)
            ? remoteNode.CoderModel
            : (!string.IsNullOrWhiteSpace(remoteNode?.DefaultModel) ? remoteNode.DefaultModel : "qwen2.5-coder-14b-instruct-q3_k_m");
        string remoteLabel = !string.IsNullOrWhiteSpace(remoteNode?.Name) ? remoteNode.Name : "Remote Cluster Node";

        var teamMsg = new ChatMessage
        {
            Role = "assistant",
            Content = $"### 🚀 Heterogeneous Agent Team Initialized\n\n" +
                      $"- 🧠 **Architect Subagent**: Host `{hostModel}` (`{hostUrl}`)\n" +
                      $"- ⚡ **Coder Subagent**: {remoteLabel} `{remoteModel}` (`{remoteUrl}`)\n" +
                      $"- **Objective**: *\"{objective}\"*\n\n" +
                      $"*Phase 1: Concurrently dispatching tasks to both cluster nodes in parallel...*",
            Timestamp = DateTime.Now
        };
        session.Messages.Add(teamMsg);
        _state.NotifyStateChanged();

        _consoleService.AddLog("TEAM", $"Starting heterogeneous cluster subagents for objective: {objective}");

        try
        {
            var architectPrompt = new List<JsonObject>
            {
                new()
                {
                    ["role"] = "system",
                    ["content"] = "You are the Lead Systems Architect & Concurrency Specialist in an autonomous agent team. Your role is to deeply analyze the objective and define the formal data structures, cache-line false sharing padding ([StructLayout(LayoutKind.Explicit)]), memory barrier semantics (Volatile, Interlocked, MemoryBarrier), and API interface contract."
                },
                new()
                {
                    ["role"] = "user",
                    ["content"] = $"Objective: {objective}\n\nPlease provide the formal architectural blueprint, memory layouts, invariants, and interface contracts."
                }
            };

            var harnessPrompt = new List<JsonObject>
            {
                new()
                {
                    ["role"] = "system",
                    ["content"] = "You are the Performance & Benchmark Engineer in an autonomous agent team. Your role is to construct a production BenchmarkDotNet harness and multi-threaded stress verification suite for the given objective."
                },
                new()
                {
                    ["role"] = "user",
                    ["content"] = $"Objective: {objective}\n\nPlease write the complete BenchmarkDotNet harness and multi-threaded stress test runner."
                }
            };

            _state.StatusText = $"Agent Team: Host (Architect) & {remoteLabel} (Benchmark) running concurrently in parallel...";
            _state.NotifyStateChanged();

            var taskArchitect = SafeQueryNodeAsync(
                hostUrl, hostModel, _state.EndpointUrl, _state.SelectedModel, architectPrompt, "Host-Architect", ct);

            var taskHarness = SafeQueryNodeAsync(
                remoteUrl, remoteModel, _state.EndpointUrl, _state.SelectedModel, harnessPrompt, "Remote-Harness", ct);

            await Task.WhenAll(taskArchitect, taskHarness).ConfigureAwait(false);

            var architectResult = await taskArchitect.ConfigureAwait(false);
            var harnessResult = await taskHarness.ConfigureAwait(false);

            _consoleService.AddLog("TEAM", $"Phase 1 complete. Architect: {architectResult.CompletionTokens} tokens, Harness: {harnessResult.CompletionTokens} tokens.");

            teamMsg.Content += $"\n\n✓ **Phase 1 Concurrent Execution Succeeded**:\n" +
                               $"- Architect generated **{architectResult.CompletionTokens} tokens**.\n" +
                               $"- Test Lead generated **{harnessResult.CompletionTokens} tokens**.\n\n" +
                               $"*Phase 2: Handing architectural blueprint to {remoteLabel} for full C# implementation...*";
            _state.StatusText = $"Agent Team: {remoteLabel} generating production C# implementation...";
            _state.NotifyStateChanged();

            string cleanBlueprint = CleanThinkingTags(architectResult.Content);
            string cleanHarness = CleanThinkingTags(harnessResult.Content);

            var implPrompt = new List<JsonObject>
            {
                new()
                {
                    ["role"] = "system",
                    ["content"] = "You are the Lead Implementation Engineer in an autonomous agent team. Implement the complete, production-grade, zero-allocation C# solution adhering strictly to the Architect's specification and compatible with the test harness. Always specify target file paths clearly using headers or comments (e.g. // File: src/Glacier.RingBuffer/SpscQueue.cs)."
                },
                new()
                {
                    ["role"] = "user",
                    ["content"] = $"Objective: {objective}\n\n" +
                                  $"=== ARCHITECTURAL BLUEPRINT (from Host Architect) ===\n{cleanBlueprint}\n\n" +
                                  $"=== BENCHMARK HARNESS ===\n{cleanHarness}\n\n" +
                                  $"Now write the complete, optimized C# implementation code. For every file, indicate the target file path clearly."
                }
            };

            var implResult = await SafeQueryNodeAsync(
                remoteUrl, remoteModel, _state.EndpointUrl, _state.SelectedModel, implPrompt, "Remote-Implementation", ct).ConfigureAwait(false);

            var savedFiles = new List<string>();
            bool allowArtifactWrite = true;
            if (_state.RequireDestructiveApproval && _state.HasUiApprovalSubscriber)
            {
                allowArtifactWrite = await _state.RequestToolApprovalAsync(
                    "write_file",
                    "Write generated team implementation artifacts to workspace",
                    null,
                    ct).ConfigureAwait(false);
            }
            if (allowArtifactWrite)
            {
                savedFiles.AddRange(PersistExtractedCodeArtifacts(session, workspaceRoot, implResult.Content));
                savedFiles.AddRange(PersistExtractedCodeArtifacts(session, workspaceRoot, harnessResult.Content));
                savedFiles = savedFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            string filesSection = "";
            if (savedFiles.Count > 0)
            {
                var sbFiles = new StringBuilder("\n\n### 📁 Files Written to Workspace\n");
                foreach (var f in savedFiles)
                {
                    sbFiles.AppendLine($"- ✓ `{f}`");
                }
                filesSection = sbFiles.ToString();
            }

            sw.Stop();
            double totalSec = sw.Elapsed.TotalSeconds;
            int totalTokens = architectResult.CompletionTokens + harnessResult.CompletionTokens + implResult.CompletionTokens;
            double combinedTps = totalSec > 0 ? totalTokens / totalSec : 0;

            _state.LastTurnDuration = sw.Elapsed;
            _state.LastTokensPerSecond = combinedTps;
            teamMsg.DurationSeconds = totalSec;
            teamMsg.TokensPerSecond = combinedTps;

            teamMsg.Content =
$@"## 🚀 Heterogeneous Agent Team Synthesis

> **Team Execution Telemetry**:
> - 🧠 **Lead Architect**: Host `{hostModel}`
> - ⚡ **Implementation & Benchmark Lead**: {remoteLabel} (`{remoteModel}`)
> - ⏱️ **Total Wall-Clock Time**: {totalSec:F2}s · **Total Tokens**: {totalTokens} (~{combinedTps:F1} aggregate tok/s)
> - 🔄 **Transit**: Zero-copy LAN RPC machine-to-machine handoff
{filesSection}

---

### 🧠 Phase 1: Formal Architecture & Invariants
<details open>
<summary>Architectural Blueprint &amp; Concurrency Model</summary>

{architectResult.Content}
</details>

---

### ⚡ Phase 2: Production Implementation ({remoteLabel})
{implResult.Content}

---

### 📊 Phase 3: Benchmark & Stress Harness ({remoteLabel})
<details>
<summary>BenchmarkDotNet &amp; Fuzz Harness</summary>

{harnessResult.Content}
</details>";

            _state.ExecutionStatus = AgentExecutionStatus.Completed;
            _state.StatusText = $"Agent Team Complete in {totalSec:F2}s ({combinedTps:F1} tok/s across cluster)";
        }
        catch (OperationCanceledException)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
            _state.StatusText = "Cancelled by user";
            teamMsg.IsCancelled = true;
            teamMsg.Content += "\n\n*(Agent team execution was cancelled)*";
        }
        catch (Exception ex)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Error;
            _state.LastErrorCategory = "Cluster";
            _state.StatusText = $"Team Execution Error: {ex.Message}";
            teamMsg.IsError = true;
            teamMsg.Content += $"\n\n⚠️ **Agent Team Error**: `{ex.Message}`";
            _consoleService.AddLog("TEAM", $"Agent team failed: {ex.Message}", isError: true);
        }
        finally
        {
            _state.IsCancelling = false;
            _state.ActiveTurnSessionId = null;
            _state.ActiveTurnStartUtc = null;
            if (_state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            _state.NotifyStateChanged();
        }
    }

    private async Task<LlmStreamResult> SafeQueryNodeAsync(
        string nodeUrl,
        string nodeModel,
        string fallbackUrl,
        string fallbackModel,
        List<JsonObject> messages,
        string nodeName,
        CancellationToken ct)
    {
        try
        {
            return await StreamWithGpuBusyTrackingAsync(
                nodeUrl, nodeModel, null, messages, new JsonArray(), null, null, ct);
        }
        catch (Exception ex)
        {
            _consoleService.AddLog("TEAM", $"Node '{nodeName}' ({nodeUrl}) error: {ex.Message}. Falling back to default studio endpoint ({fallbackUrl}).", isError: true);
            return await StreamWithGpuBusyTrackingAsync(
                fallbackUrl, fallbackModel, _state.ApiKey, messages, new JsonArray(), null, null, ct);
        }
    }

    private async Task<LlmStreamResult> StreamWithGpuBusyTrackingAsync(
        string endpointUrl,
        string modelName,
        string? apiKey,
        List<JsonObject> messages,
        JsonArray tools,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct)
    {
        bool targetsLocalGpu = _launcherService != null && _launcherService.IsLocalGpuEndpoint(endpointUrl);
        if (targetsLocalGpu)
        {
            _launcherService!.BeginLocalGpuTurn();
        }
        try
        {
            return await StreamModelEndpointCoreAsync(
                endpointUrl,
                modelName,
                apiKey,
                messages,
                tools,
                onContentDelta,
                onReasoningDelta,
                ct);
        }
        finally
        {
            if (targetsLocalGpu)
            {
                _launcherService!.EndLocalGpuTurn();
            }
        }
    }

    private static string CleanThinkingTags(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string text = raw;
        int start = text.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        int end = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (start >= 0 && end > start)
        {
            text = (text[..start] + text[(end + 8)..]).Trim();
        }
        else if (end >= 0 && start < 0)
        {
            text = text[(end + 8)..].Trim();
        }
        text = Regex.Replace(text, @"<｜[^>]+｜>", "").Trim();
        return text.Trim();
    }

    private List<string> PersistExtractedCodeArtifacts(StudioSession session, string workspaceRoot, string? text)
    {
        var writtenFiles = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return writtenFiles;

        // Pattern 1: Explicit <write_file path="...">content</write_file>
        var xmlMatches = Regex.Matches(text, @"<write_file\s+path=[""']([^""']+)[""']\s*>(.*?)</write_file>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in xmlMatches)
        {
            string p = m.Groups[1].Value.Trim();
            string content = m.Groups[2].Value.Trim();
            if (TrySaveArtifact(session, workspaceRoot, p, content, out string savedRel))
            {
                if (!writtenFiles.Contains(savedRel)) writtenFiles.Add(savedRel);
            }
        }

        // Pattern 2: Markdown headers with file paths right before code blocks
        var splitPathMatches = Regex.Matches(text, @"create (?:the )?[`""']([a-zA-Z0-9_\-]+\.[a-zA-Z0-9]+)[`""'] (?:file )?in [`""']([a-zA-Z0-9_\-\./\\]+)[`""'][^\n\r]*[\r\n]+[^\n\r`]*```(?:csharp|cs|dotnet)?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in splitPathMatches)
        {
            string fileName = m.Groups[1].Value.Trim();
            string dirName = m.Groups[2].Value.Trim();
            string fullRel = Path.Combine(dirName, fileName).Replace('\\', '/');
            string content = m.Groups[3].Value.Trim();
            if (TrySaveArtifact(session, workspaceRoot, fullRel, content, out string savedRel))
            {
                if (!writtenFiles.Contains(savedRel)) writtenFiles.Add(savedRel);
            }
        }

        // Pattern 3: Direct file paths in text before code blocks
        var codeBlockMatches = Regex.Matches(text, @"(?:in|at|file|path|to)\s*[`""']([a-zA-Z0-9_\-\./\\]+\.[a-zA-Z0-9]+)[`""'][^\n\r]*[\r\n]+[^\n\r`]*```(?:csharp|cs|dotnet)?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in codeBlockMatches)
        {
            string p = m.Groups[1].Value.Trim();
            string content = m.Groups[2].Value.Trim();
            if (TrySaveArtifact(session, workspaceRoot, p, content, out string savedRel))
            {
                if (!writtenFiles.Contains(savedRel)) writtenFiles.Add(savedRel);
            }
        }

        // Pattern 4: In-code comment header "// File: <path>"
        var commentMatches = Regex.Matches(text, @"```(?:csharp|cs|dotnet)?\s*[\r\n]+(?://|#)\s*(?:File|Path|filepath):\s*[`""']?([a-zA-Z0-9_\-\./\\]+\.[a-zA-Z0-9]+)[`""']?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match m in commentMatches)
        {
            string p = m.Groups[1].Value.Trim();
            string content = m.Groups[2].Value.Trim();
            if (TrySaveArtifact(session, workspaceRoot, p, content, out string savedRel))
            {
                if (!writtenFiles.Contains(savedRel)) writtenFiles.Add(savedRel);
            }
        }

        return writtenFiles;
    }

    private bool TrySaveArtifact(StudioSession session, string workspaceRoot, string rawPath, string content, out string savedRelPath)
    {
        savedRelPath = "";
        try
        {
            rawPath = rawPath.Trim().Trim('`', '"', '\'');
            if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(content)) return false;

            if (!TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out _))
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(fullPath, content, Encoding.UTF8);
            _docPreviewService.LoadFile(fullPath);
            _graphService.IngestFileContent(fullPath, content);
            savedRelPath = _graphService.NormalizeRelativePath(fullPath);
            session.WorkingMemory.RecordFact($"Created file '{savedRelPath}' ({content.Length} chars)");
            _consoleService.AddLog("TEAM", $"Auto-persisted artifact to disk: {savedRelPath} ({content.Length} chars)");
            return true;
        }
        catch (Exception ex)
        {
            _consoleService.AddLog("TEAM", $"Failed to auto-persist artifact '{rawPath}': {ex.Message}", isError: true);
            return false;
        }
    }

    private async Task CompactSessionHistoryAsync(StudioSession session, CancellationToken ct)
    {
        if (session.Messages.Count <= 2)
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Conversation is already compact (2 or fewer messages).",
                Timestamp = DateTime.Now
            });
            return;
        }

        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
        _state.StatusText = "Compacting conversation history...";
        _state.NotifyStateChanged();

        try
        {
            var textToSummarize = new StringBuilder();
            foreach (var m in session.Messages)
            {
                if (m.Role == "user") textToSummarize.AppendLine($"User: {m.Content}");
                else if (m.Role == "assistant")
                {
                    var (clean, _) = ExtractThinkingFromText(m.Content ?? "");
                    if (!string.IsNullOrWhiteSpace(clean))
                    {
                        textToSummarize.AppendLine($"Assistant: {clean}");
                    }
                }
            }

            var promptMsgs = new List<JsonObject>
            {
                new()
                {
                    ["role"] = "system",
                    ["content"] = "You are an expert conversation summarizer. Distill the following conversation into a concise, high-density structured markdown summary covering key architectural decisions, goals, code changes, and open items."
                },
                new()
                {
                    ["role"] = "user",
                    ["content"] = textToSummarize.ToString()
                }
            };

            var summaryRes = await SafeQueryNodeAsync(_state.EndpointUrl, _state.SelectedModel, _state.EndpointUrl, _state.SelectedModel, promptMsgs, "Compactor", ct).ConfigureAwait(false);
            string summary = summaryRes.Content;

            session.Messages.Clear();
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"### 🗜️ Conversation History Compacted\n*Previous message context was compressed to free up the context window.*\n\n**Structured Session Summary:**\n\n{summary}",
                Timestamp = DateTime.Now
            });
            _state.ExecutionStatus = AgentExecutionStatus.Idle;
            _state.StatusText = "Ready";
        }
        catch (OperationCanceledException)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
            _state.StatusText = "Cancelled by user";
        }
        catch (Exception ex)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Error;
            _state.StatusText = $"Compaction Error: {ex.Message}";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                IsError = true,
                Content = $"Error compacting conversation: {ex.Message}",
                Timestamp = DateTime.Now
            });
        }
        finally
        {
            _state.NotifyStateChanged();
        }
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

    private static readonly StringComparison WorkspacePathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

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

    internal static string ResolveCanonicalPath(string path)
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

    internal bool TryResolveWorkspacePath(string rawPath, bool allowEmptyAsRoot, out string fullPath, out string error)
        => TryResolveWorkspacePath(rawPath, ActiveWorkspaceRoot, allowEmptyAsRoot, out fullPath, out error);

    internal static bool TryResolveWorkspacePath(string rawPath, string workspaceRoot, bool allowEmptyAsRoot, out string fullPath, out string error)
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

        try
        {
            string normalizedWorkspace = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(workspaceRoot));
            string rawCandidate = Path.IsPathRooted(rawPath)
                ? Path.GetFullPath(rawPath)
                : Path.GetFullPath(Path.Combine(normalizedWorkspace, rawPath));

            string canonicalCandidate = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(rawCandidate));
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

    private async Task<bool> ConfirmDestructiveToolIfNeededAsync(string toolName, string summary, string? diffPreview, CancellationToken ct)
    {
        if (!_state.RequireDestructiveApproval || !_state.HasUiApprovalSubscriber)
        {
            return true;
        }
        return await _state.RequestToolApprovalAsync(toolName, summary, diffPreview, ct).ConfigureAwait(false);
    }

    private async Task<(bool IsSuccess, string Output)> ExecuteToolAsync(
        StudioSession session,
        string workspaceRoot,
        string toolName,
        string argumentsJson,
        CancellationToken ct)
    {
        _consoleService.AddLog("AGENT", $"Tool Call: {toolName}({argumentsJson})");
        var memory = session.WorkingMemory;

        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);

            switch (toolName.ToLowerInvariant())
            {
                case "run_command":
                    string cmd = root.TryGetProperty("command", out var cmdProp) ? cmdProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(cmd) && root.TryGetProperty("raw", out var rawCmdProp))
                    {
                        cmd = rawCmdProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(cmd)) return (false, "Error: 'command' argument is required.");
                    if (GlacierConsoleService.ContainsDisallowedAgentShellConstruct(cmd, out string cmdRejectReason))
                    {
                        return (false, $"Error: {cmdRejectReason}");
                    }
                    if (!await ConfirmDestructiveToolIfNeededAsync("run_command", cmd, null, ct).ConfigureAwait(false))
                    {
                        return (false, "Error: Command execution was denied by user.");
                    }

                    var (exitCode, output) = await _consoleService.ExecuteCommandAsync(cmd, "AGENT", ct).ConfigureAwait(false);
                    memory.AddTrace($"Ran command '{cmd}' (Exit: {exitCode})");
                    return (exitCode == 0, $"Exit Code: {exitCode}\nOutput:\n{output}");

                case "read_file":
                    string path = root.TryGetProperty("path", out var pProp) ? pProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(path) && root.TryGetProperty("raw", out var rawPathProp))
                    {
                        path = rawPathProp.GetString() ?? "";
                    }
                    if (!TryResolveWorkspacePath(path, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out string readErr))
                    {
                        return (false, readErr);
                    }
                    if (!File.Exists(fullPath))
                    {
                        string? resolvedCandidate = _graphService.TryResolveFilePath(path);
                        if (!string.IsNullOrEmpty(resolvedCandidate) &&
                            TryResolveWorkspacePath(resolvedCandidate, workspaceRoot, allowEmptyAsRoot: false, out string safeResolved, out _) &&
                            File.Exists(safeResolved))
                        {
                            fullPath = safeResolved;
                        }
                        else
                        {
                            return (false, $"Error: File '{path}' does not exist.");
                        }
                    }

                    string content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
                    await _docPreviewService.LoadFileAsync(fullPath, ct).ConfigureAwait(false);

                    var discoveredSymbols = _graphService.IngestFileContent(fullPath, content);
                    await _graphService.IngestFileContentAsync(fullPath, content, ct).ConfigureAwait(false);
                    string relReadPath = _graphService.NormalizeRelativePath(fullPath);
                    memory.RecordFileInspection(relReadPath, content.Length, discoveredSymbols);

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

                    return (true, content.Length > 8000 ? content[..8000] + "\n...(truncated)" : content);

                case "write_file":
                    string wPath = root.TryGetProperty("path", out var wpProp) ? wpProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(wPath) && root.TryGetProperty("raw", out var rawWPathProp))
                    {
                        wPath = rawWPathProp.GetString() ?? "";
                    }
                    if (!TryResolveWorkspacePath(wPath, workspaceRoot, allowEmptyAsRoot: false, out string fullWPath, out string writeErr))
                    {
                        return (false, writeErr);
                    }
                    string wContent = root.TryGetProperty("content", out var wcProp) ? wcProp.GetString() ?? "" : "";
                    string previewSnippet = wContent.Length > 800 ? wContent[..800] + "\n...(truncated preview)" : wContent;
                    if (!await ConfirmDestructiveToolIfNeededAsync("write_file", $"{wPath} ({wContent.Length} chars)", previewSnippet, ct).ConfigureAwait(false))
                    {
                        return (false, $"Error: Writing '{wPath}' was denied by user.");
                    }

                    string? dir = Path.GetDirectoryName(fullWPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    await File.WriteAllTextAsync(fullWPath, wContent, ct).ConfigureAwait(false);
                    await _docPreviewService.LoadFileAsync(fullWPath, ct).ConfigureAwait(false);

                    var writtenSymbols = _graphService.IngestFileContent(fullWPath, wContent);
                    await _graphService.IngestFileContentAsync(fullWPath, wContent, ct).ConfigureAwait(false);
                    string relWritePath = _graphService.NormalizeRelativePath(fullWPath);
                    memory.RecordFileInspection(relWritePath, wContent.Length, writtenSymbols);
                    memory.RecordFact($"Wrote {wContent.Length} chars to '{relWritePath}'");

                    _consoleService.AddLog("AGENT", $"File created/updated: {wPath} ({wContent.Length} chars)");
                    return (true, $"Successfully wrote {wContent.Length} characters to '{wPath}'.");

                case "delete_file":
                    string dPath = root.TryGetProperty("path", out var dpDelProp) ? dpDelProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(dPath) && root.TryGetProperty("raw", out var rawDPathProp))
                    {
                        dPath = rawDPathProp.GetString() ?? "";
                    }
                    if (!TryResolveWorkspacePath(dPath, workspaceRoot, allowEmptyAsRoot: false, out string fullDPath, out string delErr))
                    {
                        return (false, delErr);
                    }
                    if (!File.Exists(fullDPath))
                    {
                        return (false, $"Error: File '{dPath}' does not exist.");
                    }
                    if (!await ConfirmDestructiveToolIfNeededAsync("delete_file", dPath, null, ct).ConfigureAwait(false))
                    {
                        return (false, $"Error: Deleting '{dPath}' was denied by user.");
                    }
                    File.Delete(fullDPath);
                    string relDelPath = _graphService.NormalizeRelativePath(fullDPath);
                    memory.RecordFact($"Deleted file '{relDelPath}'");
                    _consoleService.AddLog("AGENT", $"File deleted: {relDelPath}");
                    return (true, $"Successfully deleted '{relDelPath}'.");

                case "list_directory":
                    string dirPath = root.TryGetProperty("path", out var dpProp) ? dpProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(dirPath) && root.TryGetProperty("raw", out var rawDirProp))
                    {
                        dirPath = rawDirProp.GetString() ?? "";
                    }
                    if (!TryResolveWorkspacePath(dirPath, workspaceRoot, allowEmptyAsRoot: true, out string targetDir, out string dirErr))
                    {
                        return (false, dirErr);
                    }
                    if (!Directory.Exists(targetDir))
                    {
                        string leaf = Path.GetFileName(dirPath.TrimEnd('/', '\\'));
                        string candSub = Path.Combine(workspaceRoot, leaf, "src", leaf);
                        string candRoot = Path.Combine(workspaceRoot, leaf);
                        string? safeCand = null;
                        if (Directory.Exists(candSub) && TryResolveWorkspacePath(candSub, workspaceRoot, allowEmptyAsRoot: false, out string s1, out _))
                        {
                            safeCand = s1;
                        }
                        else if (Directory.Exists(candRoot) && TryResolveWorkspacePath(candRoot, workspaceRoot, allowEmptyAsRoot: false, out string s2, out _))
                        {
                            safeCand = s2;
                        }
                        else
                        {
                            var matchingDir = Directory.GetDirectories(workspaceRoot, leaf, SearchOption.TopDirectoryOnly).FirstOrDefault();
                            if (matchingDir != null && TryResolveWorkspacePath(matchingDir, workspaceRoot, allowEmptyAsRoot: false, out string s3, out _))
                            {
                                safeCand = s3;
                            }
                        }

                        if (safeCand != null)
                        {
                            targetDir = safeCand;
                        }
                        else
                        {
                            return (false, $"Error: Directory '{dirPath}' not found.");
                        }
                    }

                    var (formattedEntries, subDirs, fileNames, dirListingText) = await Task.Run(() =>
                    {
                        var entries = Directory.GetFileSystemEntries(targetDir);
                        var subs = new List<string>();
                        var files = new List<string>();
                        var formattedList = new List<string>();
                        var dirSb = new StringBuilder();
                        const int maxEntries = 500;
                        int count = 0;

                        foreach (var f in entries)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (count++ >= maxEntries)
                            {
                                dirSb.AppendLine($"... (truncated after {maxEntries} entries)");
                                break;
                            }
                            string name = Path.GetFileName(f);
                            bool isDir = Directory.Exists(f);
                            if (isDir) subs.Add(name);
                            else files.Add(name);

                            string formatted = name + (isDir ? "/" : "");
                            formattedList.Add(formatted);
                            dirSb.AppendLine(formatted);
                        }

                        return (formattedList, subs, files, dirSb.ToString());
                    }, ct).ConfigureAwait(false);

                    string relDir = _graphService.NormalizeRelativePath(targetDir);
                    _graphService.IngestDirectory(relDir, subDirs, fileNames);
                    memory.RecordDirectoryListing(relDir, formattedEntries);

                    return (true, dirListingText);

                case "search_workspace":
                    string searchQuery = root.TryGetProperty("query", out var sqProp) ? sqProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(searchQuery) && root.TryGetProperty("path", out var spProp))
                        searchQuery = spProp.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(searchQuery) && root.TryGetProperty("raw", out var srProp))
                        searchQuery = srProp.GetString() ?? "";

                    string? scopePath = root.TryGetProperty("scope", out var scProp) ? scProp.GetString() : null;
                    string searchOutput = await _graphService.SearchWorkspaceAsync(searchQuery, scopePath, cancellationToken: ct).ConfigureAwait(false);
                    memory.AddTrace($"Searched workspace for '{searchQuery}'");
                    return (true, searchOutput);

                case "query_knowledge_graph":
                    string kgEntity = root.TryGetProperty("entity", out var kgProp) ? kgProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(kgEntity) && root.TryGetProperty("query", out var kgqProp))
                        kgEntity = kgqProp.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(kgEntity) && root.TryGetProperty("path", out var kgpProp))
                        kgEntity = kgpProp.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(kgEntity) && root.TryGetProperty("raw", out var kgrProp))
                        kgEntity = kgrProp.GetString() ?? "";

                    if (string.IsNullOrWhiteSpace(kgEntity)) kgEntity = "Workspace";
                    string kgResult = await _graphService.QueryNeighborhoodSummaryAsync(kgEntity, maxEdges: 30, cancellationToken: ct).ConfigureAwait(false);
                    memory.AddTrace($"Queried Knowledge Graph for '{kgEntity}'");
                    return (true, kgResult);

                case "inspect_document":
                    string docFile = root.TryGetProperty("path", out var dfProp) ? dfProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(docFile) && root.TryGetProperty("raw", out var rawDocProp))
                    {
                        docFile = rawDocProp.GetString() ?? "";
                    }
                    if (!TryResolveWorkspacePath(docFile, workspaceRoot, allowEmptyAsRoot: false, out string fullDocPath, out string docErr))
                    {
                        return (false, docErr);
                    }
                    if (!File.Exists(fullDocPath)) return (false, $"Error: File '{docFile}' does not exist.");

                    await _docPreviewService.LoadFileAsync(fullDocPath, ct).ConfigureAwait(false);
                    _state.ActiveRightTab = "doc";
                    memory.AddTrace($"Inspected document AST for '{docFile}'");
                    return (true, $"Document '{docFile}' loaded into DocTree Preview. Word Count: {_docPreviewService.ActiveDocument.WordCount}, Outline items: {_docPreviewService.ActiveDocument.Outline.Count}.");

                case "call_mcp_tool":
                    string server = root.TryGetProperty("server", out var sProp) ? sProp.GetString() ?? "" : "SharpTools";
                    string mcpTool = root.TryGetProperty("tool", out var tProp) ? tProp.GetString() ?? "" : "query";
                    string mcpArgs = root.TryGetProperty("arguments", out var aProp) ? aProp.ToString() : "{}";
                    string mcpResult = await _mcpManager.ExecuteMcpToolAsync(server, mcpTool, mcpArgs, ct).ConfigureAwait(false);
                    bool mcpSuccess = !mcpResult.Contains("\"error\": true", StringComparison.OrdinalIgnoreCase) &&
                                      !mcpResult.StartsWith("Error:", StringComparison.OrdinalIgnoreCase);
                    memory.AddTrace($"Called MCP {server}.{mcpTool} (Success: {mcpSuccess})");
                    return (mcpSuccess, mcpResult);

                case "fetch_web_url":
                    string webUrl = root.TryGetProperty("url", out var uProp) ? uProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(webUrl) && root.TryGetProperty("path", out var pPropUrl))
                    {
                        webUrl = pPropUrl.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webUrl) && root.TryGetProperty("link", out var lProp))
                    {
                        webUrl = lProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webUrl) && root.TryGetProperty("target", out var tPropUrl))
                    {
                        webUrl = tPropUrl.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webUrl) && root.TryGetProperty("raw", out var rawUProp))
                    {
                        webUrl = rawUProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webUrl)) return (false, "Error: 'url' parameter is required.");
                    var webContent = await FetchWebUrlContentAsync(webUrl, ct).ConfigureAwait(false);
                    memory.AddTrace($"Fetched web URL '{webUrl}' ({webContent.Length} chars)");
                    return (true, webContent);

                case "search_web":
                    string webQuery = root.TryGetProperty("query", out var wqProp) ? wqProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(webQuery) && root.TryGetProperty("q", out var qProp))
                    {
                        webQuery = qProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webQuery) && root.TryGetProperty("search", out var sPropSearch))
                    {
                        webQuery = sPropSearch.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webQuery) && root.TryGetProperty("topic", out var topProp))
                    {
                        webQuery = topProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webQuery) && root.TryGetProperty("path", out var pPropSearch))
                    {
                        webQuery = pPropSearch.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webQuery) && root.TryGetProperty("raw", out var rawWqProp))
                    {
                        webQuery = rawWqProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(webQuery)) return (false, "Error: 'query' parameter is required.");
                    var searchResult = await SearchWebAsync(webQuery, ct).ConfigureAwait(false);
                    memory.AddTrace($"Searched web for '{webQuery}'");
                    return (true, searchResult);

                default:
                    return (false, $"Error: Unknown tool '{toolName}'.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, $"Tool Execution Exception: {ex.Message}");
        }
    }

    private static HttpRequestMessage CreateBrowserLikeHttpRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8");
        req.Headers.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        req.Headers.Add("Sec-Ch-Ua", "\"Chromium\";v=\"124\", \"Google Chrome\";v=\"124\", \"Not-A.Brand\";v=\"99\"");
        req.Headers.Add("Sec-Ch-Ua-Mobile", "?0");
        req.Headers.Add("Sec-Ch-Ua-Platform", "\"Windows\"");
        req.Headers.Add("Sec-Fetch-Dest", "document");
        req.Headers.Add("Sec-Fetch-Mode", "navigate");
        req.Headers.Add("Sec-Fetch-Site", "none");
        req.Headers.Add("Sec-Fetch-User", "?1");
        req.Headers.Add("Upgrade-Insecure-Requests", "1");
        req.Headers.Add("Cookie", "CONSENT=YES+; SOCS=CAESHAgBEhJnd3NfMjAyMzA4MTAtMF9SQzIaAmVuIAEaBgiA_LymBg; 1P_JAR=2024-04-01-00;");
        return req;
    }

    internal const int MaxWebResponseBytes = 2 * 1024 * 1024;
    private const int MaxWebRedirects = 5;

    private static readonly HttpMessageInvoker s_ssrfHardenedWebInvoker = CreateSsrfHardenedWebInvoker();

    private static HttpMessageInvoker CreateSsrfHardenedWebInvoker()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (context, ct) =>
            {
                IPAddress[] addrs = await ValidateAndResolvePublicHostAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addrs[0], context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
        return new HttpMessageInvoker(handler, disposeHandler: true);
    }

    internal static bool IsBlockedIpAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.Equals(IPAddress.None) ||
            address.Equals(IPAddress.IPv6Loopback))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b = stackalloc byte[4];
            if (!address.TryWriteBytes(b, out _))
                return true;

            byte b0 = b[0], b1 = b[1];
            if (b0 == 0) return true;                                  // 0.0.0.0/8
            if (b0 == 10) return true;                                 // 10.0.0.0/8
            if (b0 == 100 && b1 >= 64 && b1 <= 127) return true;       // 100.64.0.0/10 (CGNAT)
            if (b0 == 127) return true;                                // 127.0.0.0/8
            if (b0 == 169 && b1 == 254) return true;                   // 169.254.0.0/16 (link-local / metadata)
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return true;        // 172.16.0.0/12
            if (b0 == 192 && b1 == 168) return true;                   // 192.168.0.0/16
            if (b0 >= 224) return true;                                // 224.0.0.0/4 multicast + reserved
            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                return true;

            Span<byte> b = stackalloc byte[16];
            if (!address.TryWriteBytes(b, out _))
                return true;

            // fc00::/7 Unique Local Addresses (ULA)
            if ((b[0] & 0xFE) == 0xFC)
                return true;

            // :: unspecified
            bool allZero = true;
            for (int i = 0; i < 16; i++)
            {
                if (b[i] != 0) { allZero = false; break; }
            }
            return allZero;
        }

        return true;
    }

    internal static async Task<IPAddress[]> ValidateAndResolvePublicHostAsync(string host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new InvalidOperationException("Blocked empty host.");

        if (IPAddress.TryParse(host, out IPAddress? literalIp))
        {
            if (IsBlockedIpAddress(literalIp))
                throw new InvalidOperationException($"SSRF guard blocked non-public IP address '{literalIp}'.");
            return [literalIp];
        }

        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"SSRF guard blocked local host '{host}'.");
        }

        IPAddress[] addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0)
            throw new InvalidOperationException($"DNS resolution returned no addresses for '{host}'.");

        foreach (IPAddress addr in addresses)
        {
            if (IsBlockedIpAddress(addr))
                throw new InvalidOperationException($"SSRF guard blocked non-public resolved IP '{addr}' for host '{host}'.");
        }

        return addresses;
    }

    internal static Uri ValidateWebFetchUri(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            throw new InvalidOperationException("Invalid URL.");

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"SSRF guard blocked disallowed URI scheme '{uri.Scheme}'.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidOperationException("SSRF guard blocked URI containing embedded userinfo credentials.");

        return uri;
    }

    private static async Task<string> ReadResponseTextCappedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is long cl && cl > MaxWebResponseBytes)
            throw new InvalidOperationException($"Response Content-Length ({cl} bytes) exceeds 2 MiB safety cap.");

        await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        long total = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
                break;

            total += read;
            if (total > MaxWebResponseBytes)
                throw new InvalidOperationException($"Response body exceeded {MaxWebResponseBytes} byte safety cap.");

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private Task<string> FetchWebUrlContentAsync(string url, CancellationToken ct)
        => FetchWebUrlCoreAsync(url, s_ssrfHardenedWebInvoker, skipDnsCheckForTestInvoker: false, ct);

    internal static async Task<string> FetchWebUrlCoreAsync(
        string url,
        HttpMessageInvoker invoker,
        bool skipDnsCheckForTestInvoker,
        CancellationToken ct)
    {
        try
        {
            string targetUrl = url.Trim();

            // Intelligent rewrite: If user requested news.google.com without specific RSS path,
            // route directly to Google News RSS feed to bypass JavaScript client render & consent wall
            if (targetUrl.Contains("news.google.com", StringComparison.OrdinalIgnoreCase) &&
                !targetUrl.Contains("/rss", StringComparison.OrdinalIgnoreCase))
            {
                targetUrl = "https://news.google.com/rss?hl=en-US&gl=US&ceid=US:en";
            }

            Uri currentUri = ValidateWebFetchUri(targetUrl);
            if (!skipDnsCheckForTestInvoker)
            {
                await ValidateAndResolvePublicHostAsync(currentUri.IdnHost, ct).ConfigureAwait(false);
            }

            HttpResponseMessage? resp = null;
            try
            {
                for (int hop = 0; hop <= MaxWebRedirects; hop++)
                {
                    using var req = CreateBrowserLikeHttpRequest(currentUri.AbsoluteUri);
                    resp = await invoker.SendAsync(req, ct).ConfigureAwait(false);

                    int status = (int)resp.StatusCode;
                    if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
                    {
                        Uri nextUri = resp.Headers.Location.IsAbsoluteUri
                            ? resp.Headers.Location
                            : new Uri(currentUri, resp.Headers.Location);
                        resp.Dispose();
                        resp = null;

                        if (hop == MaxWebRedirects)
                            return "Error: Maximum redirect limit exceeded.";

                        currentUri = ValidateWebFetchUri(nextUri.AbsoluteUri);
                        if (!skipDnsCheckForTestInvoker)
                        {
                            await ValidateAndResolvePublicHostAsync(currentUri.IdnHost, ct).ConfigureAwait(false);
                        }
                        continue;
                    }
                    break;
                }

                if (resp == null)
                    return "Error: No HTTP response received.";

                if (!resp.IsSuccessStatusCode)
                {
                    return $"HTTP Error {(int)resp.StatusCode}: {resp.ReasonPhrase}";
                }

                string raw = await ReadResponseTextCappedAsync(resp, ct).ConfigureAwait(false);

                // If a consent barrier was returned anyway (e.g. EU/UK IP), fall back to Google News RSS feed
                if ((raw.Contains("Before you continue to Google", StringComparison.OrdinalIgnoreCase) ||
                     raw.Contains("consent.google.com", StringComparison.OrdinalIgnoreCase)) &&
                    !currentUri.AbsoluteUri.Contains("/rss", StringComparison.OrdinalIgnoreCase))
                {
                    Uri fallbackUri = ValidateWebFetchUri("https://news.google.com/rss?hl=en-US&gl=US&ceid=US:en");
                    if (!skipDnsCheckForTestInvoker)
                    {
                        await ValidateAndResolvePublicHostAsync(fallbackUri.IdnHost, ct).ConfigureAwait(false);
                    }
                    using var fallbackReq = CreateBrowserLikeHttpRequest(fallbackUri.AbsoluteUri);
                    using var fallbackResp = await invoker.SendAsync(fallbackReq, ct).ConfigureAwait(false);
                    if (fallbackResp.IsSuccessStatusCode)
                    {
                        string rssXml = await ReadResponseTextCappedAsync(fallbackResp, ct).ConfigureAwait(false);
                        return ParseRssFeed(rssXml, maxItems: 12);
                    }
                }

                // If RSS / XML feed (e.g. Google News RSS, blog feeds)
                if (raw.Contains("<rss", StringComparison.OrdinalIgnoreCase) ||
                    raw.Contains("<feed", StringComparison.OrdinalIgnoreCase) ||
                    currentUri.AbsoluteUri.EndsWith(".rss", StringComparison.OrdinalIgnoreCase) ||
                    currentUri.AbsoluteUri.Contains("/rss", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseRssFeed(raw, maxItems: 12);
                }

                return CleanHtmlToMarkdown(raw, maxChars: 6000);
            }
            finally
            {
                resp?.Dispose();
            }
        }
        catch (Exception ex)
        {
            return $"Error fetching URL '{url}': {ex.Message}";
        }
    }

    private async Task<string> SearchWebAsync(string query, CancellationToken ct)
    {
        try
        {
            // Google News RSS Search routed through SSRF-hardened, redirect/size-capped invoker
            string newsUrl = $"https://news.google.com/rss/search?q={Uri.EscapeDataString(query)}&hl=en-US&gl=US&ceid=US:en";
            string newsBody = await FetchRawCappedAsync(newsUrl, s_ssrfHardenedWebInvoker, skipDnsCheckForTestInvoker: false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(newsBody))
            {
                string parsedNews = ParseRssFeed(newsBody, maxItems: 10);
                if (!string.IsNullOrWhiteSpace(parsedNews) && !parsedNews.Contains("No items found", StringComparison.Ordinal))
                {
                    return $"### 🌐 Google News Results for: \"{query}\"\n\n{parsedNews}";
                }
            }

            // Fallback: DuckDuckGo HTML Instant Search
            string ddgUrl = $"https://html.duckduckgo.com/html/?q={Uri.EscapeDataString(query)}";
            string ddgBody = await FetchRawCappedAsync(ddgUrl, s_ssrfHardenedWebInvoker, skipDnsCheckForTestInvoker: false, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ddgBody))
            {
                return CleanHtmlToMarkdown(ddgBody, maxChars: 5000);
            }

            return $"No search results found for: \"{query}\"";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return $"Web search exception: {ex.Message}";
        }
    }

    private static async Task<string> FetchRawCappedAsync(
        string url,
        HttpMessageInvoker invoker,
        bool skipDnsCheckForTestInvoker,
        CancellationToken ct)
    {
        Uri currentUri = ValidateWebFetchUri(url);
        if (!skipDnsCheckForTestInvoker)
        {
            await ValidateAndResolvePublicHostAsync(currentUri.IdnHost, ct).ConfigureAwait(false);
        }

        for (int hop = 0; hop <= MaxWebRedirects; hop++)
        {
            using var req = CreateBrowserLikeHttpRequest(currentUri.AbsoluteUri);
            using var resp = await invoker.SendAsync(req, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location != null)
            {
                if (hop == MaxWebRedirects)
                    return "";

                Uri nextUri = resp.Headers.Location.IsAbsoluteUri
                    ? resp.Headers.Location
                    : new Uri(currentUri, resp.Headers.Location);
                currentUri = ValidateWebFetchUri(nextUri.AbsoluteUri);
                if (!skipDnsCheckForTestInvoker)
                {
                    await ValidateAndResolvePublicHostAsync(currentUri.IdnHost, ct).ConfigureAwait(false);
                }
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                return "";

            return await ReadResponseTextCappedAsync(resp, ct).ConfigureAwait(false);
        }
        return "";
    }

    private static string ParseRssFeed(string xml, int maxItems)
    {
        var sb = new StringBuilder();
        var itemMatches = Regex.Matches(xml, @"<item>(.*?)</item>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        int count = 0;
        foreach (Match m in itemMatches)
        {
            if (count++ >= maxItems) break;
            string itemXml = m.Groups[1].Value;

            string title = Regex.Match(itemXml, @"<title>(.*?)</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value;
            string link = Regex.Match(itemXml, @"<link>(.*?)</link>", RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value;
            string pubDate = Regex.Match(itemXml, @"<pubDate>(.*?)</pubDate>", RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value;
            string source = Regex.Match(itemXml, @"<source[^>]*>(.*?)</source>", RegexOptions.Singleline | RegexOptions.IgnoreCase).Groups[1].Value;

            title = System.Net.WebUtility.HtmlDecode(Regex.Replace(title, @"<!\[CDATA\[(.*?)\]\]>", "$1", RegexOptions.Singleline))
                .Replace("[", "(").Replace("]", ")").Replace("\r", " ").Replace("\n", " ").Trim();
            link = Regex.Replace(link, @"<!\[CDATA\[(.*?)\]\]>", "$1", RegexOptions.Singleline).Trim();
            source = System.Net.WebUtility.HtmlDecode(Regex.Replace(source, @"<!\[CDATA\[(.*?)\]\]>", "$1", RegexOptions.Singleline))
                .Replace("\r", " ").Replace("\n", " ").Trim();
            pubDate = pubDate.Replace("\r", " ").Replace("\n", " ").Trim();

            sb.AppendLine($"{count}. **{title}**");
            if (!string.IsNullOrEmpty(source) || !string.IsNullOrEmpty(pubDate))
            {
                sb.AppendLine($"   *Source: {source} | Date: {pubDate}*");
            }
            if (Uri.TryCreate(link, UriKind.Absolute, out var safeLink) &&
                (safeLink.Scheme == Uri.UriSchemeHttp || safeLink.Scheme == Uri.UriSchemeHttps))
            {
                sb.AppendLine($"   [Read Article]({safeLink.AbsoluteUri})");
            }
            sb.AppendLine();
        }

        if (sb.Length == 0)
        {
            return "No items found in feed.";
        }
        return sb.ToString().Trim();
    }

    private static string CleanHtmlToMarkdown(string html, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";

        // Remove script, style, head, nav, footer, noscript tags
        html = Regex.Replace(html, @"<(script|style|head|nav|footer|noscript)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);

        // Convert common block elements to newlines
        html = Regex.Replace(html, @"<(?:h[1-6]|p|div|br|li)[^>]*>", "\n", RegexOptions.IgnoreCase);

        // Strip remaining HTML tags
        html = Regex.Replace(html, @"<[^>]+>", " ", RegexOptions.Singleline);

        // Decode HTML entities
        html = System.Net.WebUtility.HtmlDecode(html);

        // Collapse whitespace and multiple newlines
        html = Regex.Replace(html, @"[ \t]+", " ");
        html = Regex.Replace(html, @"\n\s*\n+", "\n\n");

        html = html.Trim();
        if (html.Length > maxChars)
        {
            html = html[..maxChars] + "\n...(truncated)";
        }
        return html;
    }

    private Task<LlmStreamResult> StreamModelEndpointAsync(
        List<JsonObject> messages,
        JsonArray tools,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct)
    {
        return StreamModelEndpointCoreAsync(
            _state.EndpointUrl,
            _state.SelectedModel,
            _state.ApiKey,
            messages,
            tools,
            onContentDelta,
            onReasoningDelta,
            ct);
    }

    private async Task<LlmStreamResult> StreamModelEndpointCoreAsync(
        string endpointUrl,
        string modelName,
        string? apiKey,
        List<JsonObject> messages,
        JsonArray tools,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct)
    {
        string url = NormalizeChatCompletionsUrl(endpointUrl ?? _state.EndpointUrl);

        var payload = new JsonObject
        {
            ["model"] = modelName ?? _state.SelectedModel,
            ["messages"] = new JsonArray(messages.Select(m => (JsonObject)m.DeepClone()).ToArray()),
            ["temperature"] = _state.Temperature,
            ["repetition_penalty"] = _state.RepetitionPenalty,
            ["max_tokens"] = _state.MaxTokens,
            ["stream"] = true
        };

        if (_state.IsAgentMode && tools.Count > 0)
        {
            payload["tools"] = (JsonArray)tools.DeepClone();
            payload["tool_choice"] = "auto";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        string effectiveKey = !string.IsNullOrEmpty(apiKey) ? apiKey : _state.ApiKey;
        if (!string.IsNullOrEmpty(effectiveKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", effectiveKey);
        }

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            string err = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new HttpRequestException($"Model API error {(int)response.StatusCode}: {err}");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            string responseJson = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseNonStreamingResponse(responseJson, onContentDelta, onReasoningDelta);
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var toolAccumulators = new Dictionary<int, StreamingToolCallAccumulator>();
        var fullContent = new StringBuilder();
        var fullReasoning = new StringBuilder();
        var sseDataBuffer = new StringBuilder();
        int tokenCount = 0;
        int completionTokens = 0;
        int promptTokens = 0;
        int totalTokens = 0;
        bool inThinkBlock = false;
        string pendingTagBuffer = "";

        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (sseDataBuffer.Length > 0)
                {
                    TryProcessSsePayload(
                        sseDataBuffer.ToString(),
                        toolAccumulators,
                        fullContent,
                        fullReasoning,
                        onContentDelta,
                        onReasoningDelta,
                        ref tokenCount,
                        ref completionTokens,
                        ref promptTokens,
                        ref totalTokens,
                        ref inThinkBlock,
                        ref pendingTagBuffer);
                    sseDataBuffer.Clear();
                }
                continue;
            }
            if (line.StartsWith(":")) continue;

            string lineTrimmed = line.Trim();
            if (!lineTrimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;

            string data = lineTrimmed.Substring(5).Trim();
            if (data == "[DONE]")
            {
                if (sseDataBuffer.Length > 0)
                {
                    TryProcessSsePayload(
                        sseDataBuffer.ToString(),
                        toolAccumulators,
                        fullContent,
                        fullReasoning,
                        onContentDelta,
                        onReasoningDelta,
                        ref tokenCount,
                        ref completionTokens,
                        ref promptTokens,
                        ref totalTokens,
                        ref inThinkBlock,
                        ref pendingTagBuffer);
                    sseDataBuffer.Clear();
                }
                break;
            }
            if (string.IsNullOrEmpty(data)) continue;

            if (sseDataBuffer.Length > 0)
            {
                sseDataBuffer.Append('\n');
            }
            sseDataBuffer.Append(data);

            if (TryProcessSsePayload(
                    sseDataBuffer.ToString(),
                    toolAccumulators,
                    fullContent,
                    fullReasoning,
                    onContentDelta,
                    onReasoningDelta,
                    ref tokenCount,
                    ref completionTokens,
                    ref promptTokens,
                    ref totalTokens,
                    ref inThinkBlock,
                    ref pendingTagBuffer))
            {
                sseDataBuffer.Clear();
            }
        }

        if (sseDataBuffer.Length > 0)
        {
            TryProcessSsePayload(
                sseDataBuffer.ToString(),
                toolAccumulators,
                fullContent,
                fullReasoning,
                onContentDelta,
                onReasoningDelta,
                ref tokenCount,
                ref completionTokens,
                ref promptTokens,
                ref totalTokens,
                ref inThinkBlock,
                ref pendingTagBuffer);
            sseDataBuffer.Clear();
        }

        // Flush any remaining partial tag buffer at end of stream
        if (!string.IsNullOrEmpty(pendingTagBuffer))
        {
            if (inThinkBlock)
            {
                fullReasoning.Append(pendingTagBuffer);
                onReasoningDelta?.Invoke(pendingTagBuffer);
            }
            else
            {
                fullContent.Append(pendingTagBuffer);
                onContentDelta?.Invoke(pendingTagBuffer);
            }
        }

        var finalToolCalls = toolAccumulators.Values
            .OrderBy(a => a.Index)
            .Select(a =>
            {
                string rawArgs = a.ArgumentsBuilder.ToString().Trim();
                return new ToolCallItem
                {
                    Id = string.IsNullOrEmpty(a.Id) ? $"call_{Guid.NewGuid():N}"[..12] : a.Id,
                    Name = a.Name,
                    Arguments = string.IsNullOrEmpty(rawArgs) ? "{}" : rawArgs
                };
            })
            .Where(tc => !string.IsNullOrEmpty(tc.Name))
            .ToList();

        return new LlmStreamResult
        {
            Content = fullContent.ToString(),
            Reasoning = fullReasoning.ToString(),
            ToolCalls = finalToolCalls,
            TotalTokens = totalTokens > 0 ? totalTokens : tokenCount,
            CompletionTokens = completionTokens > 0 ? completionTokens : tokenCount,
            PromptTokens = promptTokens
        };
    }

    private static bool TryProcessSsePayload(
        string data,
        Dictionary<int, StreamingToolCallAccumulator> toolAccumulators,
        StringBuilder fullContent,
        StringBuilder fullReasoning,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        ref int tokenCount,
        ref int completionTokens,
        ref int promptTokens,
        ref int totalTokens,
        ref bool inThinkBlock,
        ref string pendingTagBuffer)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (root.TryGetProperty("error", out var errorElem))
            {
                string errMsg = errorElem.ValueKind == JsonValueKind.Object &&
                                errorElem.TryGetProperty("message", out var msgProp) &&
                                msgProp.ValueKind == JsonValueKind.String
                    ? msgProp.GetString() ?? errorElem.GetRawText()
                    : errorElem.ToString();
                throw new HttpRequestException($"Model API stream error: {errMsg}");
            }

            if (root.TryGetProperty("usage", out var usageElem) && usageElem.ValueKind == JsonValueKind.Object)
            {
                if (usageElem.TryGetProperty("completion_tokens", out var ctProp) && ctProp.ValueKind == JsonValueKind.Number && ctProp.TryGetInt32(out int ctVal))
                    completionTokens = ctVal;
                if (usageElem.TryGetProperty("prompt_tokens", out var ptProp) && ptProp.ValueKind == JsonValueKind.Number && ptProp.TryGetInt32(out int ptVal))
                    promptTokens = ptVal;
                if (usageElem.TryGetProperty("total_tokens", out var ttProp) && ttProp.ValueKind == JsonValueKind.Number && ttProp.TryGetInt32(out int ttVal))
                    totalTokens = ttVal;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return true;
            }

            var firstChoice = choices[0];
            if (firstChoice.ValueKind != JsonValueKind.Object ||
                !firstChoice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (delta.TryGetProperty("reasoning_content", out var rcProp) && rcProp.ValueKind == JsonValueKind.String)
            {
                string rToken = rcProp.GetString() ?? "";
                if (!string.IsNullOrEmpty(rToken))
                {
                    tokenCount++;
                    fullReasoning.Append(rToken);
                    onReasoningDelta?.Invoke(rToken);
                }
            }

            if (delta.TryGetProperty("content", out var cProp) && cProp.ValueKind == JsonValueKind.String)
            {
                string cToken = cProp.GetString() ?? "";
                if (!string.IsNullOrEmpty(cToken))
                {
                    tokenCount++;
                    ProcessStreamContentChunk(
                        cToken,
                        ref inThinkBlock,
                        ref pendingTagBuffer,
                        fullContent,
                        fullReasoning,
                        onContentDelta,
                        onReasoningDelta);
                }
            }

            if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var tc in toolCalls.EnumerateArray())
                {
                    if (tc.ValueKind != JsonValueKind.Object) continue;
                    int index = tc.TryGetProperty("index", out var idxProp) && idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out int idx) ? idx : 0;
                    if (!toolAccumulators.TryGetValue(index, out var acc))
                    {
                        acc = new StreamingToolCallAccumulator { Index = index };
                        toolAccumulators[index] = acc;
                    }

                    if (tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        string idVal = idProp.GetString() ?? "";
                        if (!string.IsNullOrEmpty(idVal)) acc.Id = idVal;
                    }

                    if (tc.TryGetProperty("function", out var fnProp) && fnProp.ValueKind == JsonValueKind.Object)
                    {
                        if (fnProp.TryGetProperty("name", out var nProp) && nProp.ValueKind == JsonValueKind.String)
                        {
                            string nVal = nProp.GetString() ?? "";
                            if (!string.IsNullOrEmpty(nVal)) acc.Name += nVal;
                        }
                        if (fnProp.TryGetProperty("arguments", out var aProp) && aProp.ValueKind == JsonValueKind.String)
                        {
                            string aVal = aProp.GetString() ?? "";
                            if (!string.IsNullOrEmpty(aVal)) acc.ArgumentsBuilder.Append(aVal);
                        }
                    }
                }
            }

            return true;
        }
    }

    private static void ProcessStreamContentChunk(
        string chunk,
        ref bool inThinkBlock,
        ref string pendingTagBuffer,
        StringBuilder fullContent,
        StringBuilder fullReasoning,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta)
    {
        string buffer = pendingTagBuffer + chunk;
        pendingTagBuffer = "";

        while (!string.IsNullOrEmpty(buffer))
        {
            if (!inThinkBlock)
            {
                int idx = buffer.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string before = buffer[..idx];
                    if (!string.IsNullOrEmpty(before))
                    {
                        fullContent.Append(before);
                        onContentDelta?.Invoke(before);
                    }
                    inThinkBlock = true;
                    buffer = buffer[(idx + 7)..];
                    continue;
                }

                int partialLen = GetTrailingPartialPrefixLength(buffer, "<think>");
                if (partialLen > 0)
                {
                    pendingTagBuffer = buffer[^partialLen..];
                    buffer = buffer[..^partialLen];
                }

                if (!string.IsNullOrEmpty(buffer))
                {
                    fullContent.Append(buffer);
                    onContentDelta?.Invoke(buffer);
                    buffer = "";
                }
            }
            else
            {
                int endIdx = buffer.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                if (endIdx >= 0)
                {
                    string thinkPart = buffer[..endIdx];
                    if (!string.IsNullOrEmpty(thinkPart))
                    {
                        fullReasoning.Append(thinkPart);
                        onReasoningDelta?.Invoke(thinkPart);
                    }
                    inThinkBlock = false;
                    buffer = buffer[(endIdx + 8)..];
                    continue;
                }

                int partialLen = GetTrailingPartialPrefixLength(buffer, "</think>");
                if (partialLen > 0)
                {
                    pendingTagBuffer = buffer[^partialLen..];
                    buffer = buffer[..^partialLen];
                }

                if (!string.IsNullOrEmpty(buffer))
                {
                    fullReasoning.Append(buffer);
                    onReasoningDelta?.Invoke(buffer);
                    buffer = "";
                }
            }
        }
    }

    private static int GetTrailingPartialPrefixLength(string text, string tag)
    {
        int maxLen = Math.Min(text.Length, tag.Length - 1);
        for (int len = maxLen; len >= 1; len--)
        {
            if (text.AsSpan(text.Length - len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
            {
                return len;
            }
        }
        return 0;
    }

    private static LlmStreamResult ParseNonStreamingResponse(
        string json,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta)
    {
        var result = new LlmStreamResult();
        if (string.IsNullOrWhiteSpace(json))
            return result;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return result;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            if (root.TryGetProperty("usage", out var usageElem) && usageElem.ValueKind == JsonValueKind.Object)
            {
                if (usageElem.TryGetProperty("completion_tokens", out var ctProp) && ctProp.ValueKind == JsonValueKind.Number && ctProp.TryGetInt32(out int ctVal))
                    result.CompletionTokens = ctVal;
                if (usageElem.TryGetProperty("prompt_tokens", out var ptProp) && ptProp.ValueKind == JsonValueKind.Number && ptProp.TryGetInt32(out int ptVal))
                    result.PromptTokens = ptVal;
                if (usageElem.TryGetProperty("total_tokens", out var ttProp) && ttProp.ValueKind == JsonValueKind.Number && ttProp.TryGetInt32(out int ttVal))
                    result.TotalTokens = ttVal;
            }

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var firstChoice = choices[0];
                if (firstChoice.ValueKind == JsonValueKind.Object &&
                    firstChoice.TryGetProperty("message", out var msg) &&
                    msg.ValueKind == JsonValueKind.Object)
                {
                    if (msg.TryGetProperty("reasoning_content", out var rProp) && rProp.ValueKind == JsonValueKind.String)
                    {
                        result.Reasoning = rProp.GetString() ?? "";
                        if (!string.IsNullOrEmpty(result.Reasoning))
                        {
                            onReasoningDelta?.Invoke(result.Reasoning);
                        }
                    }

                    if (msg.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
                    {
                        string raw = contentProp.GetString() ?? "";

                        while (true)
                        {
                            int thinkStart = raw.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                            int thinkEnd = thinkStart >= 0
                                ? raw.IndexOf("</think>", thinkStart + 7, StringComparison.OrdinalIgnoreCase)
                                : -1;
                            if (thinkStart < 0 || thinkEnd <= thinkStart) break;

                            string thinkPart = raw.Substring(thinkStart + 7, thinkEnd - (thinkStart + 7)).Trim();
                            if (!string.IsNullOrEmpty(thinkPart))
                            {
                                result.Reasoning = string.IsNullOrEmpty(result.Reasoning)
                                    ? thinkPart
                                    : result.Reasoning + "\n" + thinkPart;
                                onReasoningDelta?.Invoke(thinkPart);
                            }
                            raw = (raw[..thinkStart] + raw[(thinkEnd + 8)..]).Trim();
                        }

                        result.Content = raw;
                        if (!string.IsNullOrEmpty(raw))
                        {
                            onContentDelta?.Invoke(raw);
                        }
                    }

                    if (msg.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tc in toolCalls.EnumerateArray())
                        {
                            if (tc.ValueKind != JsonValueKind.Object) continue;
                            string id = tc.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String
                                ? idProp.GetString() ?? ""
                                : $"call_{Guid.NewGuid():N}"[..12];
                            if (tc.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.Object)
                            {
                                string fnName = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                                string fnArgs = fn.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? "{}" : "{}";

                                if (!string.IsNullOrEmpty(fnName))
                                {
                                    result.ToolCalls.Add(new ToolCallItem
                                    {
                                        Id = id,
                                        Name = fnName,
                                        Arguments = fnArgs
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }

        if (result.CompletionTokens == 0)
        {
            result.CompletionTokens = result.Content.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        }

        return result;
    }

    private Task<string?> GenerateStrategicPlanAsync(string prompt, CancellationToken ct)
    {
        var intent = GlacierIntentRouter.Analyze(prompt, ActiveWorkspaceRoot);
        _consoleService.AddLog("ARCHITECT", $"Strategic Mission Plan formulated: [{intent.Archetype}] on '{intent.Target}' ({intent.Confidence * 100f:F1}% conf, {intent.LatencyMs:F2}ms)");
        return Task.FromResult<string?>(intent.StrategicPlan);
    }

    private List<JsonObject> BuildMessagesPayload(
        StudioSession session,
        string workspaceRoot,
        string? strategicPlan = null,
        AnalyzedDeveloperIntent? intent = null,
        bool isSynthesisTurn = false)
    {
        var list = new List<JsonObject>();

        bool isLocalModel = _state.Provider is ModelServerProvider.LocalGlacierInference
            or ModelServerProvider.LocalGlacierDistributed
            or ModelServerProvider.LocalNpuSidecar
            or ModelServerProvider.LocalOllama
            or ModelServerProvider.LocalLMStudio;

        // System prompt instructing the Stage 4 Super Agent
        var sbSystem = new StringBuilder();
        sbSystem.AppendLine("You are the Glacier Antigravity Super Agent, an autonomous AI assistant and pair programmer embedded in the Glacier .NET 10 Ecosystem.");
        sbSystem.AppendLine($"Workspace Directory: {workspaceRoot}");
        sbSystem.AppendLine("Operating System: Windows (PowerShell)");
        sbSystem.AppendLine("Zero Secrets Policy: Strictly enforced. Never embed or emit credentials, API keys, or secrets.");

        if (_state.IsAgentMode)
        {
            string targetEntity = intent?.Target ?? "Workspace";

            if (!isLocalModel)
            {
                if (targetEntity != "Workspace" || intent?.Archetype is DeveloperIntentArchetype.ArchitectureReview or DeveloperIntentArchetype.CodeSearch)
                {
                    if (Directory.Exists(workspaceRoot))
                    {
                        var topDirs = Directory.GetDirectories(workspaceRoot)
                            .Select(Path.GetFileName)
                            .Where(d => !string.IsNullOrEmpty(d) && !d.StartsWith(".") && d != "bin" && d != "obj")
                            .Take(16);
                        sbSystem.AppendLine($"Available Projects in Workspace: {string.Join(", ", topDirs)}");
                    }

                    string kgSummary = _graphService.QueryNeighborhoodSummary(targetEntity, maxEdges: 14);
                    if (!string.IsNullOrWhiteSpace(kgSummary))
                    {
                        sbSystem.AppendLine();
                        sbSystem.AppendLine(kgSummary);
                    }
                }
            }
            else
            {
                if (targetEntity != "Workspace")
                {
                    string candSub = Path.Combine(workspaceRoot, targetEntity, "src", targetEntity);
                    string candRoot = Path.Combine(workspaceRoot, targetEntity);
                    if (Directory.Exists(candSub))
                    {
                        sbSystem.AppendLine($"Target Scope: `{targetEntity}` (Project Directory: `{targetEntity}/src/{targetEntity}`)");
                    }
                    else if (Directory.Exists(candRoot))
                    {
                        sbSystem.AppendLine($"Target Scope: `{targetEntity}` (Project Directory: `{targetEntity}`)");
                    }
                    else
                    {
                        sbSystem.AppendLine($"Target Scope: `{targetEntity}`");
                    }
                }
            }

            // Inject Session Working Memory if tools have been executed in this session
            string memorySummary = session.WorkingMemory.FormatPromptSummary();
            if (!string.IsNullOrWhiteSpace(memorySummary))
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine(memorySummary);
            }

            if (isSynthesisTurn)
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine("## PHASE 4: EXECUTIVE SYNTHESIS (ALL TOOLS COMPLETED — DO NOT CALL ANY MORE TOOLS):");
                sbSystem.AppendLine("1. All required directory, file, and Knowledge Graph inspections have now been executed.");
                sbSystem.AppendLine("2. Do NOT output any `<tool_call>` or `tool_call` blocks.");
                sbSystem.AppendLine("3. Deliver a comprehensive, structured Markdown response grounded strictly in observed tool outputs and facts.");
            }
            else
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine("## AUTONOMOUS DECISION & TOOL-USE GUIDELINES:");
                sbSystem.AppendLine("1. Decide autonomously how best to fulfill the user's request:");
                sbSystem.AppendLine("   - If the request does not require live disk or system state, respond directly and concisely without calling tools.");
                sbSystem.AppendLine("   - If the request requires inspecting/modifying workspace files or running tests/builds, invoke the appropriate tool first.");
                sbSystem.AppendLine("2. Never fabricate file contents, command outputs, or system state.");

                var allowedTools = intent?.AllowedTools;
                bool hasTools = allowedTools == null || allowedTools.Count > 0;
                if (hasTools)
                {
                    sbSystem.AppendLine();
                    sbSystem.AppendLine("## AVAILABLE TOOLS:");

                    if (isLocalModel)
                    {
                        sbSystem.AppendLine("- `run_command`: Run PowerShell/CLI. Args: `{\"command\": \"...\"}`");
                        sbSystem.AppendLine("- `read_file`: Read workspace file. Args: `{\"path\": \"...\"}`");
                        sbSystem.AppendLine("- `write_file`: Write workspace file. Args: `{\"path\": \"...\", \"content\": \"...\"}`");
                        sbSystem.AppendLine("- `list_directory`: List directory contents. Args: `{\"path\": \"...\"}`");
                        sbSystem.AppendLine("- `search_workspace`: Search workspace files. Args: `{\"query\": \"...\"}`");
                        sbSystem.AppendLine("- `query_knowledge_graph`: Query in-process AST/ontology. Args: `{\"entity\": \"...\"}`");
                    }
                    else
                    {
                        var allToolDescriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["run_command"] = "- `run_command`: Executes a PowerShell / CLI command on the local machine (e.g. `Get-Date`, `dotnet test`, `git status`). Args: `{\"command\": \"<command>\"}`.",
                            ["read_file"] = "- `read_file`: Reads file content from the workspace. Args: `{\"path\": \"<file_path>\"}`.",
                            ["write_file"] = "- `write_file`: Creates or updates a file in the workspace. Args: `{\"path\": \"<file_path>\", \"content\": \"<text>\"}`.",
                            ["delete_file"] = "- `delete_file`: Deletes a file within the workspace. Args: `{\"path\": \"<file_path>\"}`.",
                            ["list_directory"] = "- `list_directory`: Lists directory contents. Args: `{\"path\": \"<dir_path>\"}` (use \"\" for workspace root).",
                            ["search_workspace"] = "- `search_workspace`: Searches workspace files for symbols or text. Args: `{\"query\": \"<symbol_or_text>\", \"scope\": \"<optional_dir>\"}`.",
                            ["query_knowledge_graph"] = "- `query_knowledge_graph`: Queries in-process Glacier.Graph ontology for symbol/project relationships. Args: `{\"entity\": \"<project_or_type_name>\"}`.",
                            ["inspect_document"] = "- `inspect_document`: Inspects AST structure of Markdown or code file. Args: `{\"path\": \"<file_path>\"}`.",
                            ["call_mcp_tool"] = "- `call_mcp_tool`: Calls an MCP tool. Args: `{\"server\": \"<server>\", \"tool\": \"<tool>\", \"arguments\": {}}`.",
                            ["fetch_web_url"] = "- `fetch_web_url`: Fetches web page or RSS feed content via HTTP, strips HTML, and returns readable markdown text. Args: `{\"url\": \"<http_url>\"}`.",
                            ["search_web"] = "- `search_web`: Searches live web, Google News, and online articles. Args: `{\"query\": \"<keywords_or_news_topic>\"}`."
                        };

                        if (allowedTools != null && allowedTools.Count > 0)
                        {
                            foreach (var toolName in allowedTools)
                            {
                                if (allToolDescriptions.TryGetValue(toolName, out var desc))
                                    sbSystem.AppendLine(desc);
                            }
                        }
                        else
                        {
                            foreach (var desc in allToolDescriptions.Values)
                                sbSystem.AppendLine(desc);
                        }
                    }

                    sbSystem.AppendLine();
                    sbSystem.AppendLine("## HOW TO CALL A TOOL:");
                    sbSystem.AppendLine("Invoke the registered tool functions directly via the API tool_calls interface. Only if native tool_calls are unavailable, output:");
                    sbSystem.AppendLine("<tool_call>");
                    sbSystem.AppendLine("{\"name\": \"<tool_name>\", \"arguments\": {\"<arg_name>\": \"<value>\"}}");
                    sbSystem.AppendLine("</tool_call>");
                    sbSystem.AppendLine("If no tool is needed, reply directly to the user in plain Markdown.");
                }
            }
        }

        list.Add(new JsonObject
        {
            ["role"] = "system",
            ["content"] = sbSystem.ToString().Trim()
        });

        // 1. Clean out welcome banner, error cards, empty/cancelled assistant turns, and orphaned user turns
        var cleanedHistory = new List<ChatMessage>(session.Messages.Count);
        for (int idx = 0; idx < session.Messages.Count; idx++)
        {
            var msg = session.Messages[idx];
            if (msg.Role == "assistant")
            {
                if (idx == 0 && msg.Content != null && msg.Content.StartsWith("### Glacier Studio", StringComparison.Ordinal))
                    continue;
                if (msg.IsError)
                    continue;
                if (msg.ToolCalls.Count == 0 &&
                    (string.IsNullOrWhiteSpace(msg.Content) ||
                     msg.Content.Trim() == "*(Execution was cancelled)*"))
                    continue;
            }
            else if (msg.Role == "user" && idx < session.Messages.Count - 1)
            {
                var nextMsg = session.Messages[idx + 1];
                if (nextMsg.Role == "assistant" &&
                    (nextMsg.IsError ||
                     (nextMsg.ToolCalls.Count == 0 &&
                      (string.IsNullOrWhiteSpace(nextMsg.Content) || nextMsg.Content.Trim() == "*(Execution was cancelled)*"))))
                {
                    continue;
                }
            }
            cleanedHistory.Add(msg);
        }

        // 2. Context budgeting & turn-boundary slicing (never slice off the assistant message before a tool result)
        int maxTotalChars = isLocalModel ? 6000 : 48000;
        int maxMessageCount = isLocalModel ? 6 : cleanedHistory.Count;
        int startIndex = 0;

        if (cleanedHistory.Count > 0)
        {
            int runningChars = 0;
            int keptCount = 0;
            startIndex = cleanedHistory.Count;

            for (int k = cleanedHistory.Count - 1; k >= 0; k--)
            {
                int msgChars = (cleanedHistory[k].Content?.Length ?? 0) + 128;
                if (keptCount > 0 && (keptCount >= maxMessageCount || runningChars + msgChars > maxTotalChars))
                {
                    break;
                }
                runningChars += msgChars;
                keptCount++;
                startIndex = k;
            }

            // Walk backward if startIndex landed on a "tool" message so its parent assistant(tool_calls) is never orphaned
            while (startIndex > 0 && cleanedHistory[startIndex].Role == "tool")
            {
                startIndex--;
            }
            // If we stepped back to an assistant message that still has an earlier user prompt right before it, include the user prompt too
            if (startIndex > 0 && cleanedHistory[startIndex].Role == "assistant" && cleanedHistory[startIndex - 1].Role == "user")
            {
                startIndex--;
            }
        }

        var activeMessages = cleanedHistory.Skip(startIndex).ToList();
        int recentMaxChars = isLocalModel ? 1000 : 6000;
        var toolMessages = activeMessages.Where(m => m.Role == "tool").ToList();
        int totalToolMessages = toolMessages.Count;
        int currentToolIdx = 0;
        var activeToolCallIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < activeMessages.Count; i++)
        {
            var msg = activeMessages[i];

            if (msg.Role == "tool")
            {
                currentToolIdx++;
                string tcId = msg.ToolCallId ?? "call_0";
                if (activeToolCallIds.Count == 0 || !activeToolCallIds.Contains(tcId))
                {
                    // Skip orphaned tool message that has no matching preceding assistant tool_call
                    continue;
                }

                bool isRecentTool = (totalToolMessages - currentToolIdx) < 2;
                string rawToolContent = msg.Content ?? "";
                if (!isRecentTool && rawToolContent.Length > 1000)
                {
                    rawToolContent = rawToolContent[..500] +
                        $"\n... [Compacted {rawToolContent.Length - 500} chars from older turn; AST symbols & facts preserved in Session Working Memory & Knowledge Graph]";
                }
                else if (isRecentTool && rawToolContent.Length > recentMaxChars)
                {
                    rawToolContent = rawToolContent[..recentMaxChars] +
                        $"\n... [Compacted {rawToolContent.Length - recentMaxChars} chars to fit active context window; AST symbols & facts indexed in Knowledge Graph]";
                }

                list.Add(new JsonObject
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = tcId,
                    ["content"] = string.IsNullOrEmpty(msg.ToolName)
                        ? rawToolContent
                        : $"[Tool Result for {msg.ToolName}]:\n{rawToolContent}"
                });
            }
            else if (msg.Role == "assistant")
            {
                activeToolCallIds.Clear();
                string assistantContent = (msg.Content ?? "").Replace("\n\n*(Execution was cancelled)*", "").Trim();

                if (msg.ToolCalls.Count > 0)
                {
                    if (isSynthesisTurn)
                    {
                        var summaryLines = string.Join(", ", msg.ToolCalls.Select(tc => $"{tc.ToolName}({tc.ArgumentsJson})"));
                        if (string.IsNullOrWhiteSpace(assistantContent))
                        {
                            assistantContent = $"[Executed: {summaryLines}]";
                        }
                    }
                    else
                    {
                        var tcBlocks = string.Join("\n", msg.ToolCalls.Select(tc =>
                            $"<tool_call>\n{{\"name\": \"{tc.ToolName}\", \"arguments\": {tc.ArgumentsJson}}}\n</tool_call>"));

                        if (string.IsNullOrWhiteSpace(assistantContent))
                        {
                            assistantContent = tcBlocks;
                        }
                        else if (!assistantContent.Contains("<tool_call>") && !assistantContent.Contains("```tool_call"))
                        {
                            assistantContent = (assistantContent.Trim() + "\n\n" + tcBlocks).Trim();
                        }
                    }
                }

                var assistantObj = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(assistantContent) ? null : assistantContent
                };

                if (msg.ToolCalls.Count > 0 && !isSynthesisTurn)
                {
                    var toolCallsArray = new JsonArray();
                    foreach (var tc in msg.ToolCalls)
                    {
                        string tcId = string.IsNullOrEmpty(tc.Id) ? $"call_{Guid.NewGuid():N}"[..12] : tc.Id;
                        activeToolCallIds.Add(tcId);
                        toolCallsArray.Add(new JsonObject
                        {
                            ["id"] = tcId,
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = tc.ToolName,
                                ["arguments"] = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                            }
                        });
                    }
                    assistantObj["tool_calls"] = toolCallsArray;
                }

                list.Add(assistantObj);
            }
            else
            {
                activeToolCallIds.Clear();
                list.Add(new JsonObject
                {
                    ["role"] = msg.Role,
                    ["content"] = msg.Content ?? ""
                });
            }
        }

        if (isSynthesisTurn)
        {
            list.Add(new JsonObject
            {
                ["role"] = "user",
                ["content"] = "All tool executions are now complete. Do NOT call any more tools. Provide your clear, complete response to the user based on the tool outputs above."
            });
        }

        return list;
    }

    private string SynthesizeGroundTruthReport(StudioSession session, AnalyzedDeveloperIntent? intent)
    {
        string target = intent?.Target ?? "Workspace";
        var sb = new StringBuilder();

        // 1. Include highlights from the most recent tool observations in this turn
        var recentTools = session.Messages.Where(m => m.Role == "tool" && !string.IsNullOrWhiteSpace(m.Content)).TakeLast(2).ToList();
        if (recentTools.Count > 0)
        {
            foreach (var tm in recentTools)
            {
                string snippet = tm.Content.Trim();
                if (snippet.Length > 1800)
                {
                    snippet = snippet[..1800] + "\n... (see tool telemetry card above for full output)";
                }
                if (tm.ToolName is "fetch_web_url" or "search_web")
                {
                    sb.AppendLine("### 📰 Web & News Synthesis");
                    sb.AppendLine(snippet);
                    sb.AppendLine();
                }
                else
                {
                    sb.AppendLine($"**Tool Output (`{tm.ToolName ?? "observation"}`)**:");
                    sb.AppendLine("```text");
                    sb.AppendLine(snippet);
                    sb.AppendLine("```");
                    sb.AppendLine();
                }
            }
        }

        // 2. Include Working Memory summary if files/directories were inspected
        string memSummary = session.WorkingMemory.FormatPromptSummary();
        if (!string.IsNullOrWhiteSpace(memSummary))
        {
            sb.AppendLine(memSummary.Trim());
            sb.AppendLine();
        }

        return sb.ToString().Trim();
    }

    private static (List<ToolCallItem> ToolCalls, string CleanedContent) ExtractToolCallsFromContent(string content)
    {
        var toolCalls = new List<ToolCallItem>();
        if (string.IsNullOrWhiteSpace(content)) return (toolCalls, content);

        string working = content;

        // 1. Match <tool_call>...</tool_call> blocks (JSON or Qwen3.5/3.6 <function=name><parameter=k>v</parameter></function>)
        var xmlMatches = Regex.Matches(working, @"<tool_call>\s*(.*?)\s*</tool_call>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match match in xmlMatches)
        {
            string raw = match.Groups[1].Value.Trim();
            var tc = TryParseToolCallJson(raw) ?? TryParseQwenXmlFunctionCall(raw);
            if (tc != null)
            {
                toolCalls.Add(tc);
                working = working.Replace(match.Value, "");
            }
        }

        // 2. Match ```tool_call ... ``` or ```tool ... ``` blocks
        var codeBlockMatches = Regex.Matches(working, @"```(?:tool_call|tool|action|json)?\s*(\{\s*""(?:name|tool|function|action)""\s*:.*?\}?)\s*```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match match in codeBlockMatches)
        {
            string raw = match.Groups[1].Value.Trim();
            var tc = TryParseToolCallJson(raw);
            if (tc != null)
            {
                toolCalls.Add(tc);
                working = working.Replace(match.Value, "");
            }
        }

        // 3. Match classic ReAct "Action: <tool>\nAction Input: <json or string>"
        var reactMatches = Regex.Matches(working, @"(?:Action|Tool):\s*([a-zA-Z0-9_\-\.]+)\s*(?:\r?\n)+(?:Action Input|Arguments|Parameters):\s*(\{[^\r\n]*\}|""[^""\r\n]*""|'[^'\r\n]*'|[^\r\n]+)", RegexOptions.IgnoreCase);
        foreach (Match match in reactMatches)
        {
            string toolName = match.Groups[1].Value.Trim();
            string rawArgs = match.Groups[2].Value.Trim();
            string argsJson = NormalizeArgumentsJson(toolName, rawArgs);
            toolCalls.Add(new ToolCallItem
            {
                Id = $"call_{Guid.NewGuid():N}"[..12],
                Name = toolName,
                Arguments = argsJson
            });
            working = working.Replace(match.Value, "");
        }

        // 4. Match direct function call syntax: list_directory("Glacier.Gpu") or read_file("path")
        var directCallMatches = Regex.Matches(working, @"\b(run_command|read_file|write_file|delete_file|list_directory|search_workspace|query_knowledge_graph|inspect_document|call_mcp_tool|fetch_web_url|search_web)\s*\(\s*(?:(?:path|command|file|query|entity|url)\s*=\s*)?[""']([^""']*)[""']\s*\)", RegexOptions.IgnoreCase);
        foreach (Match match in directCallMatches)
        {
            string fn = match.Groups[1].Value.Trim();
            string argVal = match.Groups[2].Value.Trim();
            string argKey = fn switch
            {
                "run_command" => "command",
                "search_workspace" or "search_web" => "query",
                "query_knowledge_graph" => "entity",
                "fetch_web_url" => "url",
                _ => "path"
            };
            toolCalls.Add(new ToolCallItem
            {
                Id = $"call_{Guid.NewGuid():N}"[..12],
                Name = fn,
                Arguments = JsonSerializer.Serialize(new Dictionary<string, string> { [argKey] = argVal }, StudioJsonContext.Default.DictionaryStringString)
            });
            working = working.Replace(match.Value, "");
        }

        return (toolCalls, working.Trim());
    }

    private static ToolCallItem? TryParseToolCallJson(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            string toolName = "";

            if (root.TryGetProperty("name", out var nProp)) toolName = nProp.GetString() ?? "";
            else if (root.TryGetProperty("tool", out var tProp)) toolName = tProp.GetString() ?? "";
            else if (root.TryGetProperty("function", out var fProp))
            {
                if (fProp.ValueKind == JsonValueKind.Object && fProp.TryGetProperty("name", out var fnName))
                    toolName = fnName.GetString() ?? "";
                else if (fProp.ValueKind == JsonValueKind.String)
                    toolName = fProp.GetString() ?? "";
            }
            else if (root.TryGetProperty("action", out var aProp)) toolName = aProp.GetString() ?? "";

            if (string.IsNullOrWhiteSpace(toolName)) return null;

            string argsJson = "{}";
            if (root.TryGetProperty("arguments", out var argsProp))
            {
                if (argsProp.ValueKind == JsonValueKind.Object)
                    argsJson = argsProp.GetRawText();
                else if (argsProp.ValueKind == JsonValueKind.String)
                {
                    string str = argsProp.GetString() ?? "{}";
                    argsJson = str.StartsWith("{") ? str : JsonSerializer.Serialize(new RawToolArgsDto { Raw = str }, StudioJsonContext.Default.RawToolArgsDto);
                }
            }
            else if (root.TryGetProperty("parameters", out var paramProp))
            {
                if (paramProp.ValueKind == JsonValueKind.Object)
                    argsJson = paramProp.GetRawText();
                else if (paramProp.ValueKind == JsonValueKind.String)
                {
                    string str = paramProp.GetString() ?? "{}";
                    argsJson = str.StartsWith("{") ? str : JsonSerializer.Serialize(new RawToolArgsDto { Raw = str }, StudioJsonContext.Default.RawToolArgsDto);
                }
            }
            else
            {
                // Fallback: Check if arguments were placed as top-level fields (e.g. {"name": "list_directory", "path": "Glacier.Gpu"})
                var fallbackObj = new JsonObject();
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.NameEquals("name") || prop.NameEquals("tool") || prop.NameEquals("action") || prop.NameEquals("function"))
                        continue;
                    fallbackObj[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => JsonValue.Create(prop.Value.GetString()),
                        JsonValueKind.Number when prop.Value.TryGetInt64(out long l) => JsonValue.Create(l),
                        JsonValueKind.Number when prop.Value.TryGetDouble(out double d) => JsonValue.Create(d),
                        JsonValueKind.True => JsonValue.Create(true),
                        JsonValueKind.False => JsonValue.Create(false),
                        _ => JsonValue.Create(prop.Value.GetRawText())
                    };
                }
                if (fallbackObj.Count > 0)
                {
                    argsJson = fallbackObj.ToJsonString();
                }
            }

            return new ToolCallItem
            {
                Id = $"call_{Guid.NewGuid():N}"[..12],
                Name = toolName,
                Arguments = argsJson
            };
        }
        catch
        {
            return null;
        }
    }

    private static ToolCallItem? TryParseQwenXmlFunctionCall(string raw)
    {
        var fnMatch = Regex.Match(raw, @"<function=([a-zA-Z0-9_\-\.]+)>\s*(.*?)\s*</function>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!fnMatch.Success) return null;

        string toolName = fnMatch.Groups[1].Value.Trim();
        string body = fnMatch.Groups[2].Value;
        var argsObj = new JsonObject();

        var paramMatches = Regex.Matches(body, @"<parameter=([a-zA-Z0-9_\-\.]+)>\s*(.*?)\s*</parameter>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match pm in paramMatches)
        {
            string key = pm.Groups[1].Value.Trim();
            string val = pm.Groups[2].Value.Trim();
            argsObj[key] = val;
        }

        return new ToolCallItem
        {
            Id = $"call_{Guid.NewGuid():N}"[..12],
            Name = toolName,
            Arguments = argsObj.ToJsonString()
        };
    }

    private static string NormalizeArgumentsJson(string toolName, string rawArgs)
    {
        rawArgs = rawArgs.Trim();
        if (rawArgs.StartsWith("{") && rawArgs.EndsWith("}"))
        {
            return rawArgs;
        }
        if ((rawArgs.StartsWith("\"") && rawArgs.EndsWith("\"")) || (rawArgs.StartsWith("'") && rawArgs.EndsWith("'")))
        {
            rawArgs = rawArgs[1..^1];
        }

        string key = toolName.ToLowerInvariant() switch
        {
            "run_command" => "command",
            "search_workspace" or "search_web" => "query",
            "query_knowledge_graph" => "entity",
            "fetch_web_url" => "url",
            _ => "path"
        };
        return JsonSerializer.Serialize(new Dictionary<string, string> { [key] = rawArgs }, StudioJsonContext.Default.DictionaryStringString);
    }

    private static JsonArray GetToolsSchema(AnalyzedDeveloperIntent? intent = null)
    {
        var tools = new JsonArray();
        var allowed = intent?.AllowedTools;

        // If Dynamic Skill Gating explicitly specifies 0 tools (e.g. GeneralInquiry), return empty array
        if (allowed != null && allowed.Count == 0)
        {
            return tools;
        }

        bool IsAllowed(string name) =>
            allowed == null || allowed.Contains(name, StringComparer.OrdinalIgnoreCase);

        // 1. run_command
        if (IsAllowed("run_command"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "run_command",
                    ["description"] = "Executes a shell or terminal command in the workspace and streams output to console.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["command"] = new JsonObject { ["type"] = "string", ["description"] = "Command line string to execute." }
                        },
                        ["required"] = new JsonArray { "command" }
                    }
                }
            });
        }

        // 2. read_file
        if (IsAllowed("read_file"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "read_file",
                    ["description"] = "Reads file content from workspace, loads it into Document Preview, and indexes AST into Knowledge Graph.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative or absolute file path." }
                        },
                        ["required"] = new JsonArray { "path" }
                    }
                }
            });
        }

        // 3. write_file
        if (IsAllowed("write_file"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "write_file",
                    ["description"] = "Writes or overwrites file content in workspace and updates Knowledge Graph.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Target file path." },
                            ["content"] = new JsonObject { ["type"] = "string", ["description"] = "Text content to write." }
                        },
                        ["required"] = new JsonArray { "path", "content" }
                    }
                }
            });
        }

        // 3b. delete_file
        if (IsAllowed("delete_file") || IsAllowed("write_file"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "delete_file",
                    ["description"] = "Deletes a file within the workspace boundary and updates Knowledge Graph.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative path of file to delete." }
                        },
                        ["required"] = new JsonArray { "path" }
                    }
                }
            });
        }

        // 4. list_directory
        if (IsAllowed("list_directory"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "list_directory",
                    ["description"] = "Lists files and subdirectories in workspace and records topology in Knowledge Graph.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Directory path (leave empty for root)." }
                        }
                    }
                }
            });
        }

        // 5. search_workspace
        if (IsAllowed("search_workspace"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "search_workspace",
                    ["description"] = "Searches workspace source files for symbols, type names, or concise keywords (e.g. 'GpuBuffer', 'PersistentRingBuffer', 'IGpuEngine', 'SASS'). Prefer concise identifiers rather than long natural language sentences.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Symbol, class name, or concise keyword to search for." },
                            ["scope"] = new JsonObject { ["type"] = "string", ["description"] = "Optional subdirectory scope (e.g. 'Glacier.Gpu/src')." }
                        },
                        ["required"] = new JsonArray { "query" }
                    }
                }
            });
        }

        // 6. query_knowledge_graph
        if (IsAllowed("query_knowledge_graph"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "query_knowledge_graph",
                    ["description"] = "Queries the in-process Glacier.Graph Knowledge Graph for project dependencies, declared types, and relationships.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["entity"] = new JsonObject { ["type"] = "string", ["description"] = "Project, file, or symbol name to query." }
                        },
                        ["required"] = new JsonArray { "entity" }
                    }
                }
            });
        }

        // 7. inspect_document
        if (IsAllowed("inspect_document"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "inspect_document",
                    ["description"] = "Parses Markdown or source file using Glacier.DocTree and displays outline in preview pane.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "File path to inspect." }
                        },
                        ["required"] = new JsonArray { "path" }
                    }
                }
            });
        }

        // 8. call_mcp_tool
        if (IsAllowed("call_mcp_tool"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "call_mcp_tool",
                    ["description"] = "Calls an MCP tool on an ecosystem server (e.g. SharpTools, GlacierVectorEngine, GlacierGraphEngine).",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["server"] = new JsonObject { ["type"] = "string", ["description"] = "MCP server name." },
                            ["tool"] = new JsonObject { ["type"] = "string", ["description"] = "Tool name." },
                            ["arguments"] = new JsonObject { ["type"] = "object", ["description"] = "Tool arguments." }
                        },
                        ["required"] = new JsonArray { "server", "tool" }
                    }
                }
            });
        }

        // 9. fetch_web_url
        if (IsAllowed("fetch_web_url"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "fetch_web_url",
                    ["description"] = "Fetches web page or RSS feed content via HTTP, strips HTML, and returns readable markdown text.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["url"] = new JsonObject { ["type"] = "string", ["description"] = "Full HTTP/HTTPS URL to fetch." }
                        },
                        ["required"] = new JsonArray { "url" }
                    }
                }
            });
        }

        // 10. search_web
        if (IsAllowed("search_web"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "search_web",
                    ["description"] = "Searches the live web and Google News for current events, topics, or documentation.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Search keywords or news topic." }
                        },
                        ["required"] = new JsonArray { "query" }
                    }
                }
            });
        }

        return tools;
    }

    internal static string NormalizeChatCompletionsUrl(string? rawEndpoint)
    {
        string raw = (rawEndpoint ?? "").Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return "/v1/chat/completions";
        }

        int suffixIdx = raw.IndexOfAny(['?', '#']);
        string pathPart = (suffixIdx >= 0 ? raw[..suffixIdx] : raw).TrimEnd('/');
        string suffix = suffixIdx >= 0 ? raw[suffixIdx..] : string.Empty;

        if (pathPart.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return $"{pathPart}{suffix}";
        }

        if (pathPart.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return $"{pathPart}/chat/completions{suffix}";
        }

        return $"{pathPart}/v1/chat/completions{suffix}";
    }
}
