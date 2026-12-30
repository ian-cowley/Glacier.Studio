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
using Glacier.Agent;
using Glacier.Agent.Llm;
using Glacier.Agent.Tools;
using Glacier.Studio.Components.Shared;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public class GlacierAgentEngine : IDisposable
{
    internal static readonly ActivitySource StudioActivitySource = new("Glacier.Studio");

    private readonly HttpClient _httpClient;
    private readonly GlacierStudioState _state;
    private readonly GlacierConsoleService _consoleService;
    private readonly GlacierDocTreePreviewService _docPreviewService;
    private readonly GlacierMcpManager _mcpManager;
    private readonly GlacierWorkspaceGraphService _graphService;
    private readonly StudioFileToolExecutor _fileToolExecutor;
    private readonly OtlpHttpTraceExporter? _otlpExporter;
    private GlacierRuntimeLauncherService? _launcherService;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly object _ctsLock = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _scheduledTimers = new();
    private readonly CancellationTokenSource _routineRunnerCts = new();
    private CancellationTokenSource? _currentCts;
    private bool _disposed;

    private string ActiveWorkspaceRoot =>
        !string.IsNullOrWhiteSpace(_state.ActiveWorkspaceRoot)
            ? _state.ActiveWorkspaceRoot
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

    public GlacierWorkspaceGraphService GraphService => _graphService;
    public OtlpHttpTraceExporter? OtlpExporter => _otlpExporter;
    public GlacierRuntimeLauncherService? LauncherService
    {
        get => _launcherService;
        set => _launcherService = value;
    }

    public event Action<string, string>? OnToolCallStarted;
    public event Action<AgentToolCallRecord>? OnToolCallCompleted;

    public GlacierAgentEngine(
        HttpClient httpClient,
        GlacierStudioState state,
        GlacierConsoleService consoleService,
        GlacierDocTreePreviewService docPreviewService,
        GlacierMcpManager mcpManager,
        GlacierWorkspaceGraphService? graphService = null,
        GlacierRuntimeLauncherService? launcherService = null,
        StudioFileToolExecutor? fileToolExecutor = null,
        bool enableRoutineRunner = true)
    {
        _httpClient = httpClient;
        _state = state;
        _consoleService = consoleService;
        _docPreviewService = docPreviewService;
        _mcpManager = mcpManager;
        _graphService = graphService ?? new GlacierWorkspaceGraphService(ActiveWorkspaceRoot);
        _launcherService = launcherService;
        _fileToolExecutor = fileToolExecutor ?? new StudioFileToolExecutor(_state, _consoleService, _docPreviewService, _graphService);
        _otlpExporter = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"))
            ? OtlpHttpTraceExporter.CreateFromEnvironment(
                new OtlpTraceExporterOptions
                {
                    ServiceName = "glacier-studio",
                    ActivitySources = ["Glacier.Studio", "Glacier.Agent"]
                })
            : null;
        if (enableRoutineRunner && _state.EnableRoutines)
        {
            StartRoutineRunnerLoop();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _routineRunnerCts.Cancel(); } catch { }
        _routineRunnerCts.Dispose();
        CancelAllScheduledTimers();
        lock (_ctsLock)
        {
            try { _currentCts?.Cancel(); } catch { }
            _currentCts?.Dispose();
            _currentCts = null;
        }
        _otlpExporter?.Dispose();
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

            if (StudioUiHelpers.IsDefaultSessionTitle(session.Title) &&
                StudioUiHelpers.TryGenerateSessionTitleFromPrompt(prompt, out string generatedTitle))
            {
                session.Title = generatedTitle;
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

            string previousContent = session.Messages[idx].Content;
            bool isFirstUserMessage = session.Messages.FindIndex(m => m.Role == "user") == idx;
            string trimmed = newContent.Trim();
            session.Messages[idx].Content = trimmed;
            session.Messages[idx].Timestamp = DateTime.Now;
            if (isFirstUserMessage &&
                (StudioUiHelpers.IsDefaultSessionTitle(session.Title) ||
                 (StudioUiHelpers.TryGenerateSessionTitleFromPrompt(previousContent, out string prevGenerated) &&
                  string.Equals(session.Title, prevGenerated, StringComparison.Ordinal))) &&
                StudioUiHelpers.TryGenerateSessionTitleFromPrompt(trimmed, out string updatedTitle))
            {
                session.Title = updatedTitle;
            }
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
            if (_state.PersistSessions && _state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }

        if (!isScheduled &&
            _state.IsAgentMode &&
            _state.PreferTeamDispatchMode &&
            _state.StrixTeamEnabled &&
            _state.OnlineTeamNodeCount > 0)
        {
            await RunStrixTeamSlashCommandAsync(session, prompt, ct).ConfigureAwait(false);
            if (_state.PersistSessions && _state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }

        await RunAgentLoopAsync(session, workspaceRoot, prompt, ct, isScheduled).ConfigureAwait(false);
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
                    Content = @"### Glacier Studio Slash Commands
- `/help`: Show available studio slash commands and usage guide.
- `/team [prompt|status|probe|reload]`: Dispatch parallel subtasks across the 4-node Glacier.Strix Team (with Neuralese) or inspect/probe/reload cluster workers.
- `/memory [curated|traces|sessions|skills]`: Open the inspectable Memory & Knowledge modal (`USER.md`, `MEMORY.md`, `Glacier.MemEx`, past sessions, skills).
- `/routines`: Open the persistent Routines & Schedules manager.
- `/schedule <delay|every|daily|weekdays|Mon,Wed,Fri|list|pause|resume|run|delete> ...`: Schedule one-shot or recurring routines.
- `/skill:<name> [prompt]`: Invoke a discovered `SKILL.md` workflow explicitly.
- `/learn [topic]`: Draft a reusable `SKILL.md` from this session for review and approval.
- `/terminal <command>`: Run a shell command directly in the **Output** tab.
- `/inspect <filepath>`: Load and preview any workspace file in the **Files** (`Glacier.DocTree`) inspector.
- `/graph [entity]`: Query the in-process `Glacier.Graph` Knowledge Graph ontology.
- `/runtimes`: Open the **System** runtime cockpit (`glacier-ai`, `glacier-cluster`, NPU sidecar).
- `/browser <query>`: Run a web research query via the SSRF-hardened web invoker.
- `/btw <question>`: Ask a quick side question without altering the main plan.
- `/compact`: Summarize older conversation turns to free context window budget.
- `/grill-me`: Start an interactive design alignment interview.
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
                InvalidateSessionReadCache(session.Id);
                session.Messages.Clear();
                session.WorkingMemory = new StudioWorkingMemory();
                _state.ActiveContextTokens = 0;
                _state.DiffService.ClearSessionBaselines();
                _state.ClearTouchedFiles();
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "Conversation history and session working memory cleared. Ready for your instructions.",
                    Timestamp = DateTime.Now
                });
                break;

            case "/status":
                var activeModel = _state.SelectedModel ?? "Default";
                var statusReport = $"### Glacier Studio Status\n" +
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
                    if (ContainsSensitiveSecretTarget(args, out string termSecretErr))
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"⚠️ `/terminal` command rejected: {termSecretErr}",
                            IsError = true,
                            Timestamp = DateTime.Now
                        });
                        break;
                    }
                    if ((isScheduled || _state.EnforceReadOnlyMode) &&
                        !GlacierConsoleService.TryParseReadOnlyAllowlistedCommand(args, out _, out _, out string rejectReason))
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"⚠️ Scheduled/read-only `/terminal` command rejected: {rejectReason}",
                            IsError = true,
                            Timestamp = DateTime.Now
                        });
                        break;
                    }
                    _state.ActiveRightTab = "console";
                    _state.NotifyStateChanged();
                    var (exitCode, output) = await _consoleService.ExecuteCommandAsync(
                        args,
                        isScheduled ? "AGENT" : "USER",
                        ct,
                        readOnlyAllowlistOnly: isScheduled || _state.EnforceReadOnlyMode).ConfigureAwait(false);
                    session.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        Content = $"```powershell\n$ {args}\n# Exit code: {exitCode}\n{StudioMemoryService.RedactSecrets(output)}\n```",
                        Timestamp = DateTime.Now
                    });
                }
                break;

            case "/inspect":
                if (!string.IsNullOrWhiteSpace(args))
                {
                    if (ContainsSensitiveSecretTarget(args, out string inspectSecretErr))
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"Error: {inspectSecretErr}",
                            IsError = true,
                            Timestamp = DateTime.Now
                        });
                    }
                    else if (TryResolveWorkspacePath(args, workspaceRoot, allowEmptyAsRoot: false, out string safeInspectPath, out string inspectErr))
                    {
                        if (ContainsSensitiveSecretTarget(safeInspectPath, out inspectSecretErr))
                        {
                            session.Messages.Add(new ChatMessage
                            {
                                Role = "assistant",
                                Content = $"Error: {inspectSecretErr}",
                                IsError = true,
                                Timestamp = DateTime.Now
                            });
                            break;
                        }
                        await _docPreviewService.LoadFileAsync(safeInspectPath, ct).ConfigureAwait(false);
                        _state.RecordTouchedFile(_graphService.NormalizeRelativePath(safeInspectPath));
                        _state.OpenRightPanel("doc");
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
                await RunAgentLoopAsync(session, workspaceRoot, $"[FAST DIRECT ANSWER]: {args}", ct, isScheduled).ConfigureAwait(false);
                break;

            case "/compact":
                await CompactSessionHistoryAsync(session, ct).ConfigureAwait(false);
                _state.ActiveContextTokens = 0;
                break;

            case "/memory":
                string memTab = args.Trim().ToLowerInvariant();
                if (memTab is not ("curated" or "traces" or "sessions" or "skills")) memTab = "curated";
                _state.OpenMemoryModal(memTab);
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"Opened **Memory & Knowledge** inspector (`{memTab}`).",
                    Timestamp = DateTime.Now
                });
                break;

            case "/routines":
                _state.OpenRoutinesModal();
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = "Opened **Routines & Schedules** manager.",
                    Timestamp = DateTime.Now
                });
                break;

            case "/learn":
                await HandleLearnCommandAsync(session, args, isScheduled, ct).ConfigureAwait(false);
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
                await RunAgentLoopAsync(session, workspaceRoot, $"Please search the web or inspect online references for: {args}", ct, isScheduled).ConfigureAwait(false);
                break;

            case "/schedule":
                await HandleScheduleCommandAsync(session, workspaceRoot, args, ct).ConfigureAwait(false);
                break;

            case "/grill-me":
                await RunAgentLoopAsync(session, workspaceRoot, $"Please interview me thoroughly and ask probing questions to align on technical requirements and design decisions for: {args}", ct, isScheduled).ConfigureAwait(false);
                break;

            case "/plan":
            case "/goal":
                await RunAgentLoopAsync(session, workspaceRoot, $"Please formulate and execute a step-by-step plan for: {args}", ct, isScheduled).ConfigureAwait(false);
                break;

            case "/team":
                if (isScheduled)
                {
                    string teamSub = args.Trim();
                    if (_state.StrixTeamEnabled &&
                        (string.IsNullOrEmpty(teamSub) ||
                         teamSub.Equals("status", StringComparison.OrdinalIgnoreCase) ||
                         teamSub.Equals("probe", StringComparison.OrdinalIgnoreCase)))
                    {
                        await RunStrixTeamSlashCommandAsync(session, args, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            IsError = true,
                            Content = "⚠️ Scheduled runs cannot execute mutating `/team` dispatches or file-writing team workflows.",
                            Timestamp = DateTime.Now
                        });
                    }
                }
                else if (_state.StrixTeamEnabled)
                {
                    await RunStrixTeamSlashCommandAsync(session, args, ct).ConfigureAwait(false);
                }
                else
                {
                    await RunHeterogeneousTeamWorkflowAsync(session, workspaceRoot, args, ct).ConfigureAwait(false);
                }
                break;

            case "/teamwork":
            case "/cluster":
                if (isScheduled)
                {
                    session.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        IsError = true,
                        Content = $"⚠️ Scheduled runs cannot execute mutating `{cmd}` workflows.",
                        Timestamp = DateTime.Now
                    });
                    break;
                }
                await RunHeterogeneousTeamWorkflowAsync(session, workspaceRoot, args, ct).ConfigureAwait(false);
                break;

            default:
                if (cmd.StartsWith("/skill:", StringComparison.OrdinalIgnoreCase))
                {
                    string skillName = cmd.Substring(7).Trim();
                    var skill = _state.SkillsService.FindSkill(skillName);
                    if (skill == null)
                    {
                        string available = _state.SkillsService.Skills.Count > 0
                            ? string.Join(", ", _state.SkillsService.Skills.Select(s => $"`/skill:{s.Name}`"))
                            : "none discovered in `~/.glacier/skills` or `.glacier/skills`";
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            IsError = true,
                            Content = $"Skill `{skillName}` not found. Available skills: {available}.",
                            Timestamp = DateTime.Now
                        });
                        break;
                    }

                    string skillPrompt = string.IsNullOrWhiteSpace(args)
                        ? $"Use the `{skill.Name}` skill to inspect and summarize the current objective."
                        : args.Trim();
                    await RunAgentLoopAsync(session, workspaceRoot, skillPrompt, ct, isScheduled, explicitSkill: skill).ConfigureAwait(false);
                    break;
                }
                if (cmd.StartsWith("/mcp:", StringComparison.OrdinalIgnoreCase))
                {
                    var segs = cmd.Substring(5).Split(':', 2);
                    if (segs.Length == 2)
                    {
                        string sName = segs[0];
                        string tName = segs[1];
                        string callArgs = string.IsNullOrWhiteSpace(args) ? "{}" : args;
                        if (isScheduled || _state.EnforceReadOnlyMode)
                        {
                            session.Messages.Add(new ChatMessage
                            {
                                Role = "assistant",
                                IsError = true,
                                Content = $"⚠️ MCP tool `{sName}:{tName}` is blocked during scheduled or read-only runs.",
                                Timestamp = DateTime.Now
                            });
                            break;
                        }
                        if (ContainsSensitiveSecretTarget(callArgs, out string mcpSecretErr))
                        {
                            session.Messages.Add(new ChatMessage
                            {
                                Role = "assistant",
                                IsError = true,
                                Content = $"⚠️ MCP tool `{sName}:{tName}` rejected: {mcpSecretErr}",
                                Timestamp = DateTime.Now
                            });
                            break;
                        }
                        if (!await ConfirmDestructiveToolIfNeededAsync("call_mcp_tool", $"{sName}:{tName} {callArgs}", null, ct, isScheduled).ConfigureAwait(false))
                        {
                            session.Messages.Add(new ChatMessage
                            {
                                Role = "assistant",
                                IsError = true,
                                Content = $"⚠️ MCP tool `{sName}:{tName}` was denied by approval policy.",
                                Timestamp = DateTime.Now
                            });
                            break;
                        }
                        string mcpOut = await _mcpManager.ExecuteMcpToolAsync(sName, tName, callArgs, ct).ConfigureAwait(false);
                        string redactedMcpOut = StudioMemoryService.RedactSecrets(mcpOut);
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "assistant",
                            Content = $"### 🛠️ MCP Result: `{sName}:{tName}`\n```json\n{redactedMcpOut}\n```",
                            Timestamp = DateTime.Now
                        });
                        break;
                    }
                }
                await RunAgentLoopAsync(session, workspaceRoot, prompt, ct, isScheduled).ConfigureAwait(false);
                break;
        }

        _state.NotifyStateChanged();
    }

    private async Task HandleLearnCommandAsync(StudioSession session, string rawArgs, bool isScheduled, CancellationToken ct)
    {
        if (isScheduled)
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                IsError = true,
                Content = "⚠️ Scheduled runs cannot author or persist skills (`/learn` requires interactive approval).",
                Timestamp = DateTime.Now
            });
            return;
        }

        var draft = StudioSkillsService.BuildLearnSkillDraft(session, rawArgs);
        string redactionNote = draft.HadRedactedSecrets
            ? "\n\n> 🔒 *Potential secret patterns were automatically redacted from the draft.*"
            : "";

        bool approved = await ConfirmDestructiveToolIfNeededAsync(
            "save_skill",
            $"Save skill '{draft.SuggestedName}' to .glacier/skills/{draft.SuggestedName}/SKILL.md",
            draft.MarkdownContent,
            ct,
            isScheduled: false).ConfigureAwait(false);

        if (!approved)
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"### 🧩 Skill Draft (`{draft.SuggestedName}`) — Not Saved\nSave was cancelled.{redactionNote}\n\n```markdown\n{draft.MarkdownContent}\n```",
                Timestamp = DateTime.Now
            });
            return;
        }

        if (_state.SkillsService.TrySaveSkillDraft(
                draft.SuggestedName,
                draft.MarkdownContent,
                SkillScope.Workspace,
                out string savedPath,
                out bool savedRedacted,
                out string saveError))
        {
            string relPath = _graphService.NormalizeRelativePath(savedPath);
            _state.RecordTouchedFile(relPath);
            session.WorkingMemory.RecordFact($"Saved skill '/skill:{draft.SuggestedName}' at '{relPath}'");
            string secNote = (draft.HadRedactedSecrets || savedRedacted)
                ? " (potential secrets redacted)"
                : "";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"### 🧩 Saved Skill `/skill:{draft.SuggestedName}`{secNote}\nPersisted to `{relPath}`.\n\n```markdown\n{draft.MarkdownContent}\n```",
                Timestamp = DateTime.Now
            });
        }
        else
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                IsError = true,
                Content = $"Failed to save skill draft `{draft.SuggestedName}`: {saveError}",
                Timestamp = DateTime.Now
            });
        }
    }

    private void StartRoutineRunnerLoop()
    {
        CancellationToken runnerCt = _routineRunnerCts.Token;
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            try
            {
                while (await timer.WaitForNextTickAsync(runnerCt).ConfigureAwait(false))
                {
                    if (_disposed) break;
                    var due = _state.RoutinesService.GetDueRoutines(DateTimeOffset.UtcNow, ActiveWorkspaceRoot);
                    foreach (var routine in due)
                    {
                        if (_disposed || runnerCt.IsCancellationRequested) break;
                        await RunRoutineNowAsync(routine.Id, isManualRunNow: false, runnerCt).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException) when (_disposed)
            {
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    _consoleService.AddLog("SCHEDULE", $"Routine runner loop error: {ex.Message}", isError: true);
                }
            }
        });
    }

    public async Task<bool> RunRoutineNowAsync(string routineId, bool isManualRunNow = true, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(routineId)) return false;

        var routine = _state.RoutinesService.GetById(routineId);
        if (routine == null) return false;

        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed) return false;
            return await RunRoutineUnlockedAsync(routine, isManualRunNow, ct).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task<bool> RunRoutineUnlockedAsync(RoutineDefinition routine, bool isManualRunNow, CancellationToken ct)
    {
        if (!_state.RoutinesService.MarkRunStarted(routine.Id, force: isManualRunNow))
        {
            return false;
        }

        _state.NotifyStateChanged();
        bool success = false;
        string? runError = null;
        StudioSession targetSession = _state.Sessions.FirstOrDefault(s =>
            string.Equals(s.Id, routine.SessionId, StringComparison.OrdinalIgnoreCase)) ?? _state.ActiveSession;

        string targetWorkspace = !string.IsNullOrWhiteSpace(routine.WorkspaceRoot) && Directory.Exists(routine.WorkspaceRoot)
            ? routine.WorkspaceRoot
            : ActiveWorkspaceRoot;

        try
        {
            CancellationTokenSource turnCts;
            lock (_ctsLock)
            {
                _currentCts?.Dispose();
                _currentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                turnCts = _currentCts;
            }

            _state.IsCancelling = false;
            _state.LastErrorCategory = null;
            targetSession.Messages.Add(new ChatMessage
            {
                Role = "user",
                Content = routine.Instruction,
                Timestamp = DateTime.Now
            });
            targetSession.UpdatedAt = DateTime.Now;
            _state.NotifyStateChanged();

            await ExecutePromptCoreAsync(targetSession, targetWorkspace, routine.Instruction, isScheduled: true, turnCts.Token).ConfigureAwait(false);
            success = _state.ExecutionStatus != AgentExecutionStatus.Error;
            if (!success)
            {
                runError = _state.StatusText;
            }
        }
        catch (OperationCanceledException)
        {
            runError = "Cancelled";
            success = false;
        }
        catch (Exception ex)
        {
            runError = ex.Message;
            success = false;
            _consoleService.AddLog("SCHEDULE", $"Routine '{routine.Id}' failed: {ex.Message}", isError: true);
        }
        finally
        {
            _state.RoutinesService.MarkRunCompleted(routine.Id, success, runError);
            if (_state.PersistSessions && _state.Sessions.Contains(targetSession))
            {
                await _state.SaveSessionToDiskAsync(targetSession, CancellationToken.None).ConfigureAwait(false);
            }
            string toastTitle = success
                ? $"Routine completed ({routine.ScheduleExpression})"
                : $"Routine failed ({routine.ScheduleExpression})";
            string toastMessage = success
                ? routine.Instruction
                : (!string.IsNullOrWhiteSpace(runError) ? $"{routine.Instruction} — {runError}" : routine.Instruction);
            _state.PushNotification(toastTitle, toastMessage, isError: !success, routineId: routine.Id, sessionId: targetSession.Id);
            _state.NotifyStateChanged();
        }

        return success;
    }

    private async Task HandleScheduleCommandAsync(StudioSession session, string workspaceRoot, string rawArgs, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            var existing = _state.RoutinesService.List(workspaceRoot);
            string listSummary = existing.Count > 0
                ? $"\n\n**Active/Saved Routines ({existing.Count})**: Use `/schedule list` or `/routines` to inspect."
                : "";
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Usage: `/schedule <delay> <cmd>`, `/schedule every <interval> <cmd>`, `/schedule daily <HH:mm> <cmd>`, `/schedule weekdays <HH:mm> <cmd>`, `/schedule Mon,Wed,Fri <HH:mm> <cmd>`, or `/schedule list|pause <id>|resume <id>|run <id>|delete <id>`." + listSummary,
                Timestamp = DateTime.Now
            });
            return;
        }

        string trimmed = rawArgs.Trim();
        var subTokens = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string subCmd = subTokens[0].ToLowerInvariant();
        string subArg = subTokens.Length > 1 ? subTokens[1].Trim() : "";

        switch (subCmd)
        {
            case "list":
            {
                var routines = _state.RoutinesService.List(workspaceRoot);
                if (routines.Count == 0)
                {
                    session.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        Content = "No persisted routines for this workspace. Use `/schedule every 5m /status` or `/schedule daily 09:30 /status`.",
                        Timestamp = DateTime.Now
                    });
                    return;
                }

                var sb = new StringBuilder("### ⏱ Persisted Workspace Routines\n\n");
                foreach (var r in routines)
                {
                    string nextStr = r.NextRunUtc.HasValue ? r.NextRunUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "—";
                    sb.AppendLine($"- `{r.Id}` · **{r.ScheduleExpression}** · {(r.IsEnabled ? "Enabled" : "Paused")} · `{r.LastStatus}` · Next: `{nextStr}` — `{r.Instruction}`");
                }
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = sb.ToString().TrimEnd(),
                    Timestamp = DateTime.Now
                });
                return;
            }

            case "pause":
            {
                bool ok = _state.RoutinesService.Pause(subArg);
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = !ok,
                    Content = ok ? $"⏸ Paused routine `{subArg}`." : $"Routine `{subArg}` not found.",
                    Timestamp = DateTime.Now
                });
                return;
            }

            case "resume":
            {
                bool ok = _state.RoutinesService.Resume(subArg);
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = !ok,
                    Content = ok ? $"▶ Resumed routine `{subArg}`." : $"Routine `{subArg}` not found.",
                    Timestamp = DateTime.Now
                });
                return;
            }

            case "delete":
            case "remove":
            {
                bool ok = _state.RoutinesService.Delete(subArg);
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = !ok,
                    Content = ok ? $"🗑 Deleted routine `{subArg}`." : $"Routine `{subArg}` not found.",
                    Timestamp = DateTime.Now
                });
                return;
            }

            case "run":
            {
                var routine = _state.RoutinesService.GetById(subArg);
                if (routine == null)
                {
                    session.Messages.Add(new ChatMessage
                    {
                        Role = "assistant",
                        IsError = true,
                        Content = $"Routine `{subArg}` not found.",
                        Timestamp = DateTime.Now
                    });
                    return;
                }
                await RunRoutineUnlockedAsync(routine, isManualRunNow: true, ct).ConfigureAwait(false);
                return;
            }
        }

        if (StudioRoutinesService.TryParseScheduleAndInstruction(trimmed, out var schedule, out string instruction, out string parseError))
        {
            if (!StudioRoutinesService.ValidateInstruction(instruction, out string validationError))
            {
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = true,
                    Content = $"⚠️ Schedule rejected: {validationError}",
                    Timestamp = DateTime.Now
                });
                return;
            }

            var routine = _state.RoutinesService.Add(workspaceRoot, session.Id, schedule, instruction);

            if (schedule.Kind == RoutineScheduleKind.OneShot)
            {
                TimeSpan delay = schedule.Interval;
                DateTime fireAt = DateTime.Now.Add(delay);
                session.WorkingMemory.RecordFact($"Scheduled ({fireAt:HH:mm:ss}): {instruction}");
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    Content = $"⏱ **Timer Armed** (`{routine.Id}`): Will execute `{instruction}` in **{delay.TotalSeconds:F2}s** (at `{fireAt:HH:mm:ss}`).",
                    Timestamp = DateTime.Now
                });

                if (delay < TimeSpan.FromSeconds(5))
                {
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
                                await RunRoutineNowAsync(routine.Id, isManualRunNow: false).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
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
                }
                return;
            }

            string nextLocal = routine.NextRunUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "pending";
            session.WorkingMemory.RecordFact($"Scheduled routine '{routine.Id}' ({schedule.Expression}): {instruction}");
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = $"⏱ **Routine Saved** (`{routine.Id}` · `{schedule.Expression}`): `{instruction}` (next run: `{nextLocal}`).",
                Timestamp = DateTime.Now
            });
            return;
        }

        // Emit parse error if user explicitly attempted every/daily/weekdays/day-list syntax
        if (IsExplicitScheduleAttempt(trimmed))
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                IsError = true,
                Content = parseError,
                Timestamp = DateTime.Now
            });
            return;
        }

        session.WorkingMemory.RecordFact($"Scheduled reminder: {trimmed}");
        session.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Content = $"⏱ **Reminder Recorded** in session working memory: *\"{trimmed}\"* (tip: prefix with a duration such as `30s`, `every 5m`, `daily 09:30`, or `weekdays 09:00` to arm a persisted routine).",
            Timestamp = DateTime.Now
        });
    }

    private static bool IsExplicitScheduleAttempt(string trimmed)
    {
        if (trimmed.StartsWith("every ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("daily ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("daily@", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("weekdays ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("weekdays@", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        int sepIdx = trimmed.IndexOfAny([' ', '@']);
        if (sepIdx <= 0) return false;
        string head = trimmed[..sepIdx].Trim();
        return StudioRoutinesService.TryParseDaysOfWeek(head, out _);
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

    internal static bool IsLocalModelProvider(ModelServerProvider provider) =>
        provider is ModelServerProvider.LocalGlacierInference
            or ModelServerProvider.LocalGlacierDistributed
            or ModelServerProvider.LocalNpuSidecar
            or ModelServerProvider.LocalOllama
            or ModelServerProvider.LocalLMStudio
            or ModelServerProvider.LocalCustom
            or ModelServerProvider.ClusterBeastCoder;

    private async Task RunAgentLoopAsync(
        StudioSession session,
        string workspaceRoot,
        string initialPrompt,
        CancellationToken ct,
        bool isScheduled = false,
        StudioSkillDescriptor? explicitSkill = null)
    {
        using Activity? turnActivity = StartStudioActivity("studio.agent.turn", session.Id, _state.SelectedModel);
        _state.ActiveTurnStartUtc = DateTime.UtcNow;
        _state.ActiveTurnSessionId = session.Id;
        _state.LastStreamChunkUtc = null;
        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
        _state.StatusText = _state.IsAgentMode ? "Architect: Formulating Strategic Plan..." : "Thinking...";
        _state.NotifyStateChanged();

        var stopwatch = Stopwatch.StartNew();

        int maxTurns = _state.IsAgentMode ? Math.Clamp(_state.MaxAgentTurns, 1, 250) : 1;
        int currentTurn = 0;
        int totalCompletionTokens = 0;
        ChatMessage? currentAssistantMsg = null;
        bool isLocalModel = IsLocalModelProvider(_state.Provider);

        // Stage 1: Architect Cognitive Expansion Step via System-1 Intent Router + Hybrid SKILL.md Gating
        AnalyzedDeveloperIntent? analyzedIntent = null;
        string? strategicPlan = null;
        if (_state.IsAgentMode && !_state.BypassIntentRouter)
        {
            analyzedIntent = GlacierIntentRouter.Analyze(initialPrompt, workspaceRoot, _state.SkillsService, explicitSkill);
            strategicPlan = analyzedIntent.StrategicPlan;
            _consoleService.AddLog("ARCHITECT", $"Strategic Plan formulated: [{analyzedIntent.Archetype}] Target: '{analyzedIntent.Target}' ({analyzedIntent.Confidence * 100f:F1}% conf, {analyzedIntent.LatencyMs:F2}ms)");
        }

        // Turn-1 persistent memory injection (USER.md + MEMORY.md + Glacier.MemEx)
        MemoryContextInjection memoryInjection = MemoryContextInjection.Empty;
        if (_state.IsAgentMode && _state.EnableMemory)
        {
            try
            {
                memoryInjection = await _state.MemoryService
                    .BuildTurnOneMemoryContextAsync(initialPrompt, isLocalModel, session.Messages.Count, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[GlacierAgentEngine] Turn-1 memory recall warning: {ex.Message}");
            }
        }

        string skillPromptContext = (_state.IsAgentMode && _state.EnableSkills)
            ? BuildSkillPromptContext(isLocalModel, analyzedIntent, explicitSkill)
            : string.Empty;
        string mentionedFilesContext = _state.IsAgentMode
            ? ResolveAtFileMentions(session, initialPrompt, workspaceRoot, isLocalModel)
            : string.Empty;

        int turnToolCallsExecuted = 0;
        int thinkingLoopNudgeCount = 0;
        string lastToolSignature = "";
        int consecutiveDuplicateToolCalls = 0;
        var executedReadOnlyToolSignatures = new HashSet<string>(StringComparer.Ordinal);
        int consecutiveDuplicateToolCycles = 0;
        var recentExecutedToolSignatures = new List<string>();
        int toolCycleNudgeCount = 0;
        bool forceCycleBreakSynthesis = false;
        string? lastFailingRunCommandSig = null;
        int consecutiveSameFailingCommandWithoutEdit = 0;
        int cumulativeFailingCommandsWithoutEdit = 0;
        int toolsSinceLastEditWhileFailing = 0;
        bool activeBuildOrTestFailure = StudioContextCompactor.HasUnresolvedBuildOrTestFailure(session.Messages);
        int postCompactionHighEffortTurns = activeBuildOrTestFailure ? 3 : 0;
        bool wasAdaptiveEffortEscalated = false;
        int lastTurnPromptTokens = 0;
        int lastHardCompactTurn = -100;
        Task<string?>? pendingBackgroundSummaryTask = null;
        int pendingSummaryMsgCount = 0;
        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var latestEditedFileHash = new Dictionary<string, string>(pathComparer);
        var failedBuildFileHashes = new HashSet<string>(pathComparer);
        int fileOscillationCount = 0;
        bool useRecoveryTemperatureNextTurn = false;
        var turnToolNames = new List<string>();
        string lastToolSummary = "";

        int maxToolTurnsBeforeSynthesis = (analyzedIntent?.Archetype is DeveloperIntentArchetype.ArchitectureReview
            or DeveloperIntentArchetype.CodeSearch
            or DeveloperIntentArchetype.DocumentationAndSpecs)
            ? Math.Min(6, Math.Max(1, maxTurns - 1))
            : Math.Max(1, maxTurns - 1);

        string? pinnedTurnSystemPrompt = null;

        try
        {
            while (currentTurn < maxTurns && !ct.IsCancellationRequested)
            {
                currentTurn++;
                bool isSynthesisTurn = _state.IsAgentMode && maxTurns > 1 &&
                    (currentTurn >= maxTurns ||
                     consecutiveDuplicateToolCalls >= 3 ||
                     consecutiveDuplicateToolCycles >= 3 ||
                     forceCycleBreakSynthesis ||
                     (turnToolCallsExecuted >= maxToolTurnsBeforeSynthesis && currentTurn > maxToolTurnsBeforeSynthesis));

                if (_state.IsAgentMode && !_state.SuppressDefaultSystemPrompt)
                {
                    int estimatedChars = StudioContextCompactor.EstimateHistoryChars(session.Messages);
                    bool betweenStageCompact = currentTurn == 1 &&
                        (estimatedChars >= 160_000 || lastTurnPromptTokens >= 48_000) &&
                        session.Messages.Count >= 10;
                    bool midTurnCompact = (estimatedChars >= 240_000 || lastTurnPromptTokens >= 72_000) &&
                        session.Messages.Count >= 10 &&
                        (currentTurn - lastHardCompactTurn >= 10);

                    if (betweenStageCompact || midTurnCompact)
                    {
                        string? precomputedSummary = null;
                        if (pendingBackgroundSummaryTask != null &&
                            Math.Abs(session.Messages.Count - pendingSummaryMsgCount) <= 2)
                        {
                            try
                            {
                                if (pendingBackgroundSummaryTask.IsCompleted)
                                {
                                    precomputedSummary = await pendingBackgroundSummaryTask.ConfigureAwait(false);
                                }
                                else
                                {
                                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    waitCts.CancelAfter(TimeSpan.FromSeconds(3));
                                    var completedTask = await Task.WhenAny(
                                        pendingBackgroundSummaryTask,
                                        Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
                                    if (completedTask == pendingBackgroundSummaryTask)
                                    {
                                        precomputedSummary = await pendingBackgroundSummaryTask.ConfigureAwait(false);
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch
                            {
                                precomputedSummary = null;
                            }
                        }

                        pendingBackgroundSummaryTask = null;
                        pendingSummaryMsgCount = 0;

                        await CompactSessionHistoryAsync(
                            session,
                            ct,
                            workspaceRoot,
                            isAutoCompaction: true,
                            precomputedLlmSummary: precomputedSummary).ConfigureAwait(false);

                        lastHardCompactTurn = currentTurn;
                        postCompactionHighEffortTurns = Math.Max(postCompactionHighEffortTurns, 3);
                        pinnedTurnSystemPrompt = null;
                        lastTurnPromptTokens = 0;
                        int postCompactChars = StudioContextCompactor.EstimateHistoryChars(session.Messages);
                        _consoleService.AddLog("CLAVIER", $"[Compact/Hard] Hard-shrunk conversation history at turn {currentTurn} ({estimatedChars} -> {postCompactChars} chars); active tail preserved.");
                    }
                    else
                    {
                        var prewarmTarget = ResolveFastCompactorTarget();
                        if (pendingBackgroundSummaryTask == null &&
                            (estimatedChars >= 180_000 || lastTurnPromptTokens >= 56_000) &&
                            session.Messages.Count >= 12 &&
                            prewarmTarget.IsPeerOffload)
                        {
                            int prewarmTailStart = StudioContextCompactor.FindSafeTailStart(session.Messages, keepTailMessages: 6);
                            var prewarmOlder = session.Messages.Take(prewarmTailStart).ToList();
                            if (prewarmOlder.Count > 0)
                            {
                                string prewarmQuery = StudioContextCompactor.BuildActiveQueryText(session.Messages, prewarmTailStart);
                                string prewarmDigest = StudioContextCompactor.SelectHighInformationDigest(
                                    prewarmOlder,
                                    prewarmQuery,
                                    maxDigestChars: 8_000);
                                if (!string.IsNullOrWhiteSpace(prewarmDigest))
                                {
                                    pendingSummaryMsgCount = session.Messages.Count;
                                    var prewarmMsgs = new List<JsonObject>
                                    {
                                        new()
                                        {
                                            ["role"] = "system",
                                            ["content"] = StudioContextCompactor.StrictHandoffSystemPrompt
                                        },
                                        new()
                                        {
                                            ["role"] = "user",
                                            ["content"] = prewarmDigest
                                        }
                                    };
                                    string peerUrl = prewarmTarget.EndpointUrl;
                                    string peerModel = prewarmTarget.ModelName;
                                    pendingBackgroundSummaryTask = Task.Run(async () =>
                                    {
                                        try
                                        {
                                            using var bgCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                            bgCts.CancelAfter(TimeSpan.FromSeconds(65));
                                            var bgResult = await StreamModelEndpointCoreAsync(
                                                peerUrl,
                                                peerModel,
                                                null,
                                                prewarmMsgs,
                                                new JsonArray(),
                                                null,
                                                null,
                                                bgCts.Token,
                                                temperatureOverride: 0.1f,
                                                enableThinkingOverride: false,
                                                reasoningEffortOverride: "off",
                                                maxTokensOverride: 1024).ConfigureAwait(false);
                                            return string.IsNullOrWhiteSpace(bgResult.Content) ? null : bgResult.Content.Trim();
                                        }
                                        catch
                                        {
                                            return null;
                                        }
                                    }, CancellationToken.None);
                                    _consoleService.AddLog("CLAVIER", $"[Compact/PreWarm] Offloaded async BM25/MMR summary pre-warm to peer '{peerModel}' ({estimatedChars} chars).");
                                }
                            }
                        }
                    }
                }

                _state.StatusText = isSynthesisTurn
                    ? "Phase 4: Synthesizing Ground-Truth Review..."
                    : $"Agent Cycle {currentTurn}/{maxTurns}...";
                _state.NotifyStateChanged();

                // Prepare OpenAI-compatible chat messages payload
                var messagesPayload = BuildMessagesPayload(
                    session,
                    workspaceRoot,
                    strategicPlan,
                    analyzedIntent,
                    isSynthesisTurn,
                    memoryInjection,
                    skillPromptContext,
                    mentionedFilesContext,
                    pinnedSystemPrompt: isSynthesisTurn ? null : pinnedTurnSystemPrompt);
                if (!isSynthesisTurn &&
                    pinnedTurnSystemPrompt == null &&
                    messagesPayload.Count > 0 &&
                    string.Equals(messagesPayload[0]["role"]?.GetValue<string>(), "system", StringComparison.Ordinal))
                {
                    pinnedTurnSystemPrompt = messagesPayload[0]["content"]?.GetValue<string>();
                }
                var toolsPayload = isSynthesisTurn ? new JsonArray() : GetToolsSchema(analyzedIntent);

                // Dual-tier routing resolution
                string targetEndpoint;
                string targetModel;
                AgentTurnTier turnTier = AgentTurnTier.LocalFastTool;

                if (_state.UseExplicitEndpointOnly)
                {
                    targetEndpoint = _state.EndpointUrl;
                    targetModel = _state.SelectedModel;
                }
                else if (_state.Provider == ModelServerProvider.LocalNpuSidecar)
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

                // Auto-route primary chat to the live Strix Team coordinator when the local
                // standalone :5055 server is not running and Strix Team already has online nodes.
                if (!_state.UseExplicitEndpointOnly &&
                    _state.Provider == ModelServerProvider.LocalGlacierInference &&
                    _launcherService?.InferenceState != RuntimeHealthState.Online &&
                    _state.StrixTeamEnabled &&
                    _state.TeamStatus != null &&
                    _state.OnlineTeamNodeCount > 0 &&
                    !string.IsNullOrWhiteSpace(_state.StrixTeamEndpoint) &&
                    string.Equals(
                        GlacierRuntimeLauncherService.NormalizeOpenAiV1Endpoint(targetEndpoint),
                        "http://127.0.0.1:5055/v1",
                        StringComparison.OrdinalIgnoreCase))
                {
                    targetEndpoint = GlacierRuntimeLauncherService.NormalizeOpenAiV1Endpoint(_state.StrixTeamEndpoint);
                    targetModel = "lead";
                    _consoleService.AddLog("TEAM", $"Auto-routing chat turn {currentTurn} to online Strix Team lead ({targetEndpoint}).");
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
                var turnSw = Stopwatch.StartNew();
                float? turnTemperatureOverride = useRecoveryTemperatureNextTurn
                    ? Math.Max(_state.Temperature, 0.6f)
                    : null;
                useRecoveryTemperatureNextTurn = false;

                bool baseIsLowOrDraft =
                    string.Equals(_state.ReasoningEffort, "draft", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(_state.ReasoningEffort, "low", StringComparison.OrdinalIgnoreCase);
                bool shouldEscalateEffort = _state.IsAgentMode &&
                    baseIsLowOrDraft &&
                    (activeBuildOrTestFailure ||
                     cumulativeFailingCommandsWithoutEdit > 0 ||
                     fileOscillationCount > 0 ||
                     postCompactionHighEffortTurns > 0);
                string? turnReasoningEffortOverride = shouldEscalateEffort ? "high" : null;
                if (shouldEscalateEffort && !wasAdaptiveEffortEscalated)
                {
                    wasAdaptiveEffortEscalated = true;
                    _consoleService.AddLog("CLAVIER", $"[AdaptiveEffort] Escalated reasoning_effort '{_state.ReasoningEffort}' -> 'high' (failingBuild={activeBuildOrTestFailure}, stallCount={cumulativeFailingCommandsWithoutEdit}, oscillation={fileOscillationCount}, postCompactTurns={postCompactionHighEffortTurns}).");
                }
                else if (!shouldEscalateEffort && wasAdaptiveEffortEscalated)
                {
                    wasAdaptiveEffortEscalated = false;
                    _consoleService.AddLog("CLAVIER", $"[AdaptiveEffort] Restored reasoning_effort 'high' -> '{_state.ReasoningEffort}' after clean build/test.");
                }

                try
                {
                    string? primaryApiKey = ResolveOriginBoundApiKey(targetEndpoint, _state.ApiKey);
                    streamResult = await StreamWithGpuBusyTrackingAsync(
                        targetEndpoint,
                        targetModel,
                        primaryApiKey,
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
                        ct,
                        temperatureOverride: turnTemperatureOverride,
                        reasoningEffortOverride: turnReasoningEffortOverride).ConfigureAwait(false);

                    if (postCompactionHighEffortTurns > 0)
                    {
                        postCompactionHighEffortTurns--;
                    }

                    if (turnTier == AgentTurnTier.RemoteDeepReasoning && targetEndpoint == _launcherService?.BeastEndpointUrl)
                    {
                        _launcherService?.RecordRemoteSuccess();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (!_state.DisableLocalFallback && (targetEndpoint == _launcherService?.BeastEndpointUrl || turnTier == AgentTurnTier.RemoteDeepReasoning))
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
                            apiKey: null,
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
                            ct,
                            temperatureOverride: turnTemperatureOverride,
                            reasoningEffortOverride: turnReasoningEffortOverride).ConfigureAwait(false);

                        if (postCompactionHighEffortTurns > 0)
                        {
                            postCompactionHighEffortTurns--;
                        }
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
                turnSw.Stop();

                if (!string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                {
                    currentAssistantMsg.Content = CleanStreamControlTokens(currentAssistantMsg.Content).TrimEnd();
                }

                totalCompletionTokens += streamResult.CompletionTokens;
                currentAssistantMsg.PromptTokens = streamResult.PromptTokens;
                currentAssistantMsg.CompletionTokens = streamResult.CompletionTokens;
                currentAssistantMsg.CachedTokens = streamResult.CachedTokens;
                currentAssistantMsg.FinishReason = streamResult.FinishReason;
                currentAssistantMsg.StrixMember = streamResult.StrixMember;
                currentAssistantMsg.PromptMs = streamResult.PromptMs;
                currentAssistantMsg.DecodeMs = streamResult.DecodeMs;
                currentAssistantMsg.ApiTokensPerSecond = streamResult.ApiTokensPerSecond;
                currentAssistantMsg.DurationSeconds = turnSw.Elapsed.TotalSeconds;
                currentAssistantMsg.TokensPerSecond = streamResult.ApiTokensPerSecond
                    ?? (streamResult.CompletionTokens > 0 && turnSw.Elapsed.TotalSeconds > 0
                        ? streamResult.CompletionTokens / turnSw.Elapsed.TotalSeconds
                        : null);
                if (streamResult.TotalTokens > 0)
                {
                    session.TotalTokensUsed += streamResult.TotalTokens;
                    _state.ActiveContextTokens = streamResult.TotalTokens;
                }
                if (streamResult.PromptTokens > 0)
                {
                    lastTurnPromptTokens = streamResult.PromptTokens;
                }

                // Fallback text-based tool call extraction from Content only when agent mode is active
                // (never execute tool calls from internal ReasoningContent, and never alter raw <tool_call> text in --chat-only mode)
                if (_state.IsAgentMode)
                {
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
                        else
                        {
                            string stripped = StripLeakedToolCallMarkup(currentAssistantMsg.Content);
                            if (!string.Equals(stripped, currentAssistantMsg.Content, StringComparison.Ordinal))
                            {
                                currentAssistantMsg.Content = stripped;
                                _state.NotifyStateChanged();
                            }
                        }
                    }
                    else if (streamResult.ToolCalls.Count > 0 && !string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
                    {
                        string stripped = StripLeakedToolCallMarkup(currentAssistantMsg.Content);
                        if (!string.Equals(stripped, currentAssistantMsg.Content, StringComparison.Ordinal))
                        {
                            currentAssistantMsg.Content = stripped;
                            _state.NotifyStateChanged();
                        }
                    }
                }

                // Clavier Autonomous Auto-Bootstrapping for Turn 1 WebResearchAndNews
                if (streamResult.ToolCalls.Count == 0 && currentTurn == 1 && !isSynthesisTurn && _state.IsAgentMode && !_state.BypassIntentRouter)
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
                    int cycleNewToolCalls = 0;
                    int cycleDuplicateToolCalls = 0;
                    var sameTurnToolSignatures = new HashSet<string>(StringComparer.Ordinal);

                    for (int tcIdx = 0; tcIdx < streamResult.ToolCalls.Count; tcIdx++)
                    {
                        var toolCall = streamResult.ToolCalls[tcIdx];
                        if (ct.IsCancellationRequested)
                        {
                            break;
                        }

                        string normalizedToolName = (toolCall.Name ?? string.Empty).Trim();
                        string sig = NormalizeToolSignature(normalizedToolName, toolCall.Arguments);
                        bool isReadOnly = IsReadOnlyCacheableTool(normalizedToolName);
                        bool isSameTurnDuplicate = !sameTurnToolSignatures.Add(sig);
                        StudioSkillDescriptor? activeSkill = explicitSkill ?? analyzedIntent?.AutoActiveSkill;
                        bool isReadOnlySkillActive = activeSkill is { ReadOnly: true } &&
                            !GlacierIntentRouter.PromptExplicitlyRequestsMutation(initialPrompt);
                        bool isDisallowedByPolicy =
                            (_state.EnforceReadOnlyMode && StudioSkillsService.IsMutatingTool(normalizedToolName)) ||
                            (isReadOnlySkillActive && StudioSkillsService.IsMutatingTool(normalizedToolName)) ||
                            (analyzedIntent?.AllowedTools is { } allowed &&
                             (allowed.Count == 0 ||
                              (!string.Equals(normalizedToolName, "team_dispatch", StringComparison.OrdinalIgnoreCase) &&
                               !allowed.Any(a => string.Equals(a.Trim(), normalizedToolName, StringComparison.OrdinalIgnoreCase)))));

                        var toolRecord = new AgentToolCallRecord
                        {
                            Id = toolCall.Id,
                            ToolName = normalizedToolName,
                            ArgumentsJson = toolCall.Arguments
                        };
                        currentAssistantMsg.ToolCalls.Add(toolRecord);
                        OnToolCallStarted?.Invoke(normalizedToolName, toolCall.Arguments);

                        bool isToolSuccess;
                        string toolResult;

                        if (isDisallowedByPolicy)
                        {
                            cycleDuplicateToolCalls++;
                            isToolSuccess = false;
                            toolRecord.IsPending = false;
                            toolRecord.IsSuccess = false;
                            toolRecord.Duration = TimeSpan.Zero;
                            string policyScope = _state.EnforceReadOnlyMode
                                ? "read-only mode"
                                : (isReadOnlySkillActive && activeSkill != null
                                    ? $"read-only skill `{activeSkill.Name}`"
                                    : $"read-only `{analyzedIntent?.Archetype}` request");
                            toolResult = $"[Blocked by read-only policy] `{normalizedToolName}` is disabled for this {policyScope}. Do not modify files — provide your analysis/review directly.";
                            toolRecord.ResultOutput = toolResult;
                            _consoleService.AddLog("CLAVIER", $"Blocked disallowed tool call '{normalizedToolName}' under {policyScope} policy.");
                            OnToolCallCompleted?.Invoke(toolRecord);
                        }
                        else if (isSameTurnDuplicate || (isReadOnly && executedReadOnlyToolSignatures.Contains(sig)))
                        {
                            cycleDuplicateToolCalls++;
                            isToolSuccess = true;
                            toolRecord.IsPending = false;
                            toolRecord.IsSuccess = true;
                            toolRecord.Duration = TimeSpan.Zero;
                            toolResult = isSameTurnDuplicate && !isReadOnly
                                ? $"[Duplicate call skipped] Exact duplicate `{normalizedToolName}` call within this turn was already executed above."
                                : $"[Duplicate call skipped] `{normalizedToolName}` with these exact arguments was already executed earlier in this turn and its full output is already in your context. Do not repeat it — inspect different files/paths or provide your final answer now.";
                            toolRecord.ResultOutput = toolResult;
                            _consoleService.AddLog("CLAVIER", $"Short-circuited duplicate tool call: {normalizedToolName}");
                            OnToolCallCompleted?.Invoke(toolRecord);
                        }
                        else
                        {
                            if (!isReadOnly)
                            {
                                if (sig == lastToolSignature)
                                {
                                    consecutiveDuplicateToolCalls++;
                                }
                                else
                                {
                                    lastToolSignature = sig;
                                    consecutiveDuplicateToolCalls = 0;
                                }
                                executedReadOnlyToolSignatures.Clear();
                            }
                            else
                            {
                                lastToolSignature = sig;
                                consecutiveDuplicateToolCalls = 0;
                            }

                            toolRecord.IsPending = true;
                            _state.StatusText = $"Executing {normalizedToolName}...";
                            _state.NotifyStateChanged();

                            var toolSw = Stopwatch.StartNew();
                            try
                            {
                                (isToolSuccess, toolResult) = await ExecuteToolAsync(session, workspaceRoot, normalizedToolName, toolCall.Arguments, ct, isScheduled).ConfigureAwait(false);
                                turnToolCallsExecuted++;
                                cycleNewToolCalls++;
                                turnToolNames.Add(normalizedToolName);
                                recentExecutedToolSignatures.Add(sig);
                                if (!string.IsNullOrWhiteSpace(toolResult))
                                {
                                    lastToolSummary = toolResult.Length > 180 ? toolResult[..180] : toolResult;
                                }

                                if (isReadOnly && isToolSuccess)
                                {
                                    executedReadOnlyToolSignatures.Add(sig);
                                }

                                // Stage 4 Clavier Post-Tool Supervision (Error Recovery & Graph Path Resolution)
                                string? recoveryHint = !_state.BypassIntentRouter
                                    ? GlacierIntentRouter.SuperviseToolExecution(
                                        normalizedToolName,
                                        toolCall.Arguments,
                                        toolResult,
                                        _graphService)
                                    : null;

                                if (!string.IsNullOrEmpty(recoveryHint))
                                {
                                    _consoleService.AddLog("CLAVIER", recoveryHint);
                                    toolResult = $"{toolResult}\n\n{recoveryHint}";
                                }

                                bool trackNonEditRecoveryTool = false;
                                if (isToolSuccess &&
                                    (string.Equals(normalizedToolName, "write_file", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(normalizedToolName, "edit_file", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(normalizedToolName, "delete_file", StringComparison.OrdinalIgnoreCase)))
                                {
                                    lastFailingRunCommandSig = null;
                                    consecutiveSameFailingCommandWithoutEdit = 0;
                                    cumulativeFailingCommandsWithoutEdit = 0;
                                    toolsSinceLastEditWhileFailing = 0;

                                    if (string.Equals(normalizedToolName, "write_file", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(normalizedToolName, "edit_file", StringComparison.OrdinalIgnoreCase))
                                    {
                                        string? editedRelPath = TryComputeEditedFileHash(workspaceRoot, toolCall.Arguments, out string editedHash);
                                        if (!string.IsNullOrEmpty(editedRelPath) && !string.IsNullOrEmpty(editedHash))
                                        {
                                            bool fileHashChanged = !latestEditedFileHash.TryGetValue(editedRelPath, out string? previousFileHash) ||
                                                !string.Equals(previousFileHash, editedHash, StringComparison.Ordinal);
                                            if (fileHashChanged && failedBuildFileHashes.Contains($"{editedRelPath}|{editedHash}"))
                                            {
                                                fileOscillationCount++;
                                                useRecoveryTemperatureNextTurn = true;
                                                if (fileOscillationCount is 1 or 2)
                                                {
                                                    toolResult = $"{toolResult}\n\n[Oscillation detected] You just reverted '{editedRelPath}' back to an exact earlier content state that already failed build/tests. Stop toggling between those two versions — inspect both the failing test assertion and implementation with read_file(path, start_line, end_line) and apply a genuinely different fix.";
                                                    _consoleService.AddLog("CLAVIER", $"[Oscillation] File '{editedRelPath}' reverted to previously failed state (count={fileOscillationCount}); injecting corrective directive and bumping recovery temperature.");
                                                }
                                                else
                                                {
                                                    forceCycleBreakSynthesis = true;
                                                    _consoleService.AddLog("CLAVIER", $"[Oscillation] Repeated revert of '{editedRelPath}' to previously failed state (count={fileOscillationCount}); forcing final synthesis turn.");
                                                }
                                            }
                                            latestEditedFileHash[editedRelPath] = editedHash;
                                        }
                                    }
                                    else
                                    {
                                        string? deletedRelPath = TryNormalizeWorkspaceRelPath(workspaceRoot, toolCall.Arguments);
                                        if (!string.IsNullOrEmpty(deletedRelPath))
                                        {
                                            latestEditedFileHash.Remove(deletedRelPath);
                                        }
                                    }
                                }
                                else if (isToolSuccess &&
                                         string.Equals(normalizedToolName, "run_command", StringComparison.OrdinalIgnoreCase))
                                {
                                    string executedCmd = StudioContextCompactor.ExtractCommandString(toolCall.Arguments);
                                    if (StudioContextCompactor.MatchesBuildOrTestCommand(executedCmd) &&
                                        !StudioContextCompactor.HasNonZeroExitCode(toolResult))
                                    {
                                        activeBuildOrTestFailure = false;
                                        cumulativeFailingCommandsWithoutEdit = 0;
                                        toolsSinceLastEditWhileFailing = 0;
                                        lastFailingRunCommandSig = null;
                                        consecutiveSameFailingCommandWithoutEdit = 0;
                                    }
                                    else
                                    {
                                        trackNonEditRecoveryTool = cumulativeFailingCommandsWithoutEdit > 0;
                                    }
                                }
                                else if (!isToolSuccess &&
                                         string.Equals(normalizedToolName, "run_command", StringComparison.OrdinalIgnoreCase))
                                {
                                    foreach (var kvp in latestEditedFileHash)
                                    {
                                        failedBuildFileHashes.Add($"{kvp.Key}|{kvp.Value}");
                                    }

                                    cumulativeFailingCommandsWithoutEdit++;
                                    toolsSinceLastEditWhileFailing++;
                                    activeBuildOrTestFailure = true;

                                    if (string.Equals(sig, lastFailingRunCommandSig, StringComparison.Ordinal))
                                    {
                                        consecutiveSameFailingCommandWithoutEdit++;
                                    }
                                    else
                                    {
                                        lastFailingRunCommandSig = sig;
                                        consecutiveSameFailingCommandWithoutEdit = 1;
                                    }

                                    if (consecutiveSameFailingCommandWithoutEdit is 2 or 3)
                                    {
                                        useRecoveryTemperatureNextTurn = true;
                                        toolResult = $"{toolResult}\n\n[Stall detected] You ran this exact failing command multiple times with zero intervening file edits. Re-running a failing build/test without editing code cannot fix the error. Use read_file(path, start_line, end_line) to inspect the exact 1-based line and apply an edit_file fix now.";
                                        _consoleService.AddLog("CLAVIER", $"Zero-edit failing run_command stall detected (#{consecutiveSameFailingCommandWithoutEdit}); injecting corrective directive.");
                                    }
                                    else if (consecutiveSameFailingCommandWithoutEdit >= 4)
                                    {
                                        forceCycleBreakSynthesis = true;
                                        _consoleService.AddLog("CLAVIER", "Zero-edit failing run_command stall persisted; forcing final synthesis turn.");
                                    }
                                    else if (consecutiveSameFailingCommandWithoutEdit == 1 && cumulativeFailingCommandsWithoutEdit is >= 2 and <= 5)
                                    {
                                        useRecoveryTemperatureNextTurn = true;
                                        toolResult = $"{toolResult}\n\n[Multi-command failure stall #{cumulativeFailingCommandsWithoutEdit}] You have executed {cumulativeFailingCommandsWithoutEdit} failing commands with zero file edits in between. Stop rotating test filters — inspect the full implementation method and return initializer with read_file(path, start_line, end_line) and apply an edit_file fix now.";
                                        _consoleService.AddLog("CLAVIER", $"Multi-command failing run_command stall detected (#{cumulativeFailingCommandsWithoutEdit}); injecting corrective directive.");
                                    }
                                    else if (cumulativeFailingCommandsWithoutEdit >= 6)
                                    {
                                        forceCycleBreakSynthesis = true;
                                        _consoleService.AddLog("CLAVIER", "Cumulative zero-edit failing run_command limit (#6) reached; forcing final synthesis turn.");
                                    }
                                }
                                else
                                {
                                    trackNonEditRecoveryTool = cumulativeFailingCommandsWithoutEdit > 0;
                                }

                                if (trackNonEditRecoveryTool)
                                {
                                    toolsSinceLastEditWhileFailing++;
                                    if (toolsSinceLastEditWhileFailing == 8)
                                    {
                                        toolResult = $"{toolResult}\n\n[Recovery stall warning] You have run {toolsSinceLastEditWhileFailing} non-edit tools since the last build/test failure. Stop browsing and apply a surgical edit_file fix now.";
                                        _consoleService.AddLog("CLAVIER", $"Non-mutating recovery stall warning (#{toolsSinceLastEditWhileFailing} tools since last edit while failing).");
                                    }
                                    else if (toolsSinceLastEditWhileFailing >= 14)
                                    {
                                        forceCycleBreakSynthesis = true;
                                        _consoleService.AddLog("CLAVIER", $"Non-mutating recovery stall limit (#{toolsSinceLastEditWhileFailing} tools) reached; forcing final synthesis turn.");
                                    }
                                }

                                toolRecord.IsSuccess = isToolSuccess;
                                toolRecord.Duration = toolSw.Elapsed;
                                toolRecord.ResultOutput = toolResult;
                            }
                            catch (Exception toolEx)
                            {
                                toolSw.Stop();
                                toolRecord.IsSuccess = false;
                                toolRecord.Duration = toolSw.Elapsed;
                                toolRecord.ResultOutput = toolEx.Message;
                                throw;
                            }
                            finally
                            {
                                toolRecord.IsPending = false;
                                _state.NotifyStateChanged();
                                OnToolCallCompleted?.Invoke(toolRecord);
                            }
                        }

                        // Add tool message to session history for next turn
                        session.Messages.Add(new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = toolCall.Id,
                            ToolName = normalizedToolName,
                            Content = toolResult,
                            IsError = !isToolSuccess,
                            Timestamp = DateTime.Now
                        });
                    }

                    if (cycleNewToolCalls == 0 && cycleDuplicateToolCalls > 0)
                    {
                        consecutiveDuplicateToolCycles++;
                        if (consecutiveDuplicateToolCycles == 2)
                        {
                            useRecoveryTemperatureNextTurn = true;
                            _consoleService.AddLog("CLAVIER", $"Duplicate tool-call cycle #{consecutiveDuplicateToolCycles} detected; keeping tools enabled with recovery temperature next turn before synthesis guard.");
                        }
                    }
                    else if (cycleNewToolCalls > 0)
                    {
                        consecutiveDuplicateToolCycles = 0;
                        if (HasRepeatingToolCycle(recentExecutedToolSignatures))
                        {
                            if (toolCycleNudgeCount < 2)
                            {
                                toolCycleNudgeCount++;
                                useRecoveryTemperatureNextTurn = true;
                                _consoleService.AddLog("CLAVIER", "Detected repeating multi-step tool cycle; injecting recovery directive.");
                                var lastToolMsg = session.Messages.LastOrDefault(m => m.Role == "tool");
                                if (lastToolMsg != null && !lastToolMsg.Content.Contains("[Loop detected]", StringComparison.Ordinal))
                                {
                                    lastToolMsg.Content = $"{lastToolMsg.Content}\n\n[Loop detected] You repeated the exact same sequence of tool calls without making progress. Do NOT repeat those commands — switch to a different approach (for example, edit or write the file directly instead of retrying a failing CLI command) or summarize the blocker and stop.";
                                }
                            }
                            else
                            {
                                forceCycleBreakSynthesis = true;
                                _consoleService.AddLog("CLAVIER", "Repeating tool cycle persisted after recovery directive; forcing final synthesis turn.");
                            }
                        }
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
                        if (!string.IsNullOrWhiteSpace(currentAssistantMsg.ThinkingContent) &&
                            _state.IsAgentMode &&
                            !_state.BypassIntentRouter &&
                            !isSynthesisTurn &&
                            currentTurn < maxTurns &&
                            thinkingLoopNudgeCount == 0)
                        {
                            thinkingLoopNudgeCount++;
                            _consoleService.AddLog("CLAVIER", "Thinking-loop breaker triggered: nudging model to emit a tool call or concise final answer.");
                            session.Messages.Add(new ChatMessage
                            {
                                Role = "user",
                                Content = "Proceed directly: call the appropriate tool or provide your concise final answer now.",
                                Timestamp = DateTime.Now
                            });
                            continue;
                        }
                        if (sessionToolCount > 0 && _state.IsAgentMode)
                        {
                            _consoleService.AddLog("CLAVIER", "Local model returned empty completion after tool execution; synthesizing ground-truth report from Working Memory & Knowledge Graph.");
                            currentAssistantMsg.Content = SynthesizeGroundTruthReport(session, analyzedIntent);
                            _state.NotifyStateChanged();
                            break;
                        }
                        else if (!_state.HeadlessNonInteractive && _state.IsAgentMode)
                        {
                            currentAssistantMsg.Content = $"*(Model `{_state.SelectedModel}` returned an empty response. Try toggling Fast mode or clearing the thread with `/clear`.)*";
                            _state.NotifyStateChanged();
                            break;
                        }
                        else
                        {
                            break;
                        }
                    }

                    // Stage 4 Clavier In-Flight Step Supervision: evaluate whether the turn stalled or asked a timid question
                    if (_state.IsAgentMode && !_state.BypassIntentRouter && currentTurn < maxTurns && currentAssistantMsg != null && !string.IsNullOrWhiteSpace(currentAssistantMsg.Content))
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
                currentAssistantMsg.DurationSeconds ??= elapsedSeconds;
                currentAssistantMsg.TokensPerSecond ??= _state.LastTokensPerSecond;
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

                if (_state.IsAgentMode && _state.EnableMemory && currentAssistantMsg != null && !currentAssistantMsg.IsError && !currentAssistantMsg.IsCancelled)
                {
                    string capturedAssistant = currentAssistantMsg.Content ?? "";
                    var capturedTools = turnToolNames.ToArray();
                    string capturedToolSummary = lastToolSummary;
                    string capturedSessionId = session.Id;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (!_disposed)
                            {
                                await _state.MemoryService.CaptureTurnAsync(
                                    capturedSessionId,
                                    initialPrompt,
                                    capturedAssistant,
                                    capturedTools,
                                    capturedToolSummary,
                                    CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (Exception ex)
                        {
                            Trace.TraceWarning($"[GlacierAgentEngine] Post-turn memory capture skipped: {ex.Message}");
                        }
                    });
                }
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
            // Stop and enqueue the root turn span before flushing OTLP so the full trace ships promptly.
            turnActivity?.Dispose();
            if (_otlpExporter is not null && !_disposed && _otlpExporter.QueuedSpanCount > 0)
            {
                try
                {
                    await _otlpExporter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort telemetry flush must never disrupt agent turns.
                }
            }

            _state.IsCancelling = false;
            _state.ActiveTurnSessionId = null;
            _state.ActiveTurnStartUtc = null;
            _state.LastStreamChunkUtc = null;
            if (_state.PersistSessions && _state.Sessions.Contains(session))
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

    private async Task RunStrixTeamSlashCommandAsync(StudioSession session, string rawArgs, CancellationToken ct)
    {
        string trimmed = (rawArgs ?? "").Trim();

        // Status / probe shortcut
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.Equals("status", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("probe", StringComparison.OrdinalIgnoreCase))
        {
            bool probe = trimmed.Equals("probe", StringComparison.OrdinalIgnoreCase);
            var status = await _state.RefreshStrixTeamAsync(probe, ct).ConfigureAwait(false);
            if (status == null || !status.Ok)
            {
                string err = _state.LastTeamError ?? status?.Error ?? "Coordinator unreachable.";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = true,
                    Content = $"### Strix Team Status\n\nCould not reach Strix coordinator at `{_state.StrixTeamEndpoint}`: `{err}`",
                    Timestamp = DateTime.Now
                });
                return;
            }

            var sb = new StringBuilder();
            string pqLabel = status.HasPostQuantumTransport ? " · `X25519+ML-KEM-768 PQ`" : "";
            sb.AppendLine($"### Strix Team · `{status.TeamName}`");
            sb.AppendLine();
            sb.AppendLine($"> **Nodes**: {status.HealthyCount}/{status.EnabledCount} healthy{pqLabel} · **Strategy**: `{status.DefaultStrategy}` · **Neuralese**: `{_state.StrixNeuraleseMode}` · **Wire Saved**: `{status.WireBytesSavedPct:F1}%`");
            sb.AppendLine();
            sb.AppendLine("| Node | Role | Model | Transport | EWMA tok/s | Status |");
            sb.AppendLine("| :--- | :--- | :--- | :--- | ---: | :--- |");
            foreach (var m in status.Members)
            {
                string health = !m.Enabled ? "Disabled" : (m.Healthy ? "Online" : "Offline");
                string transport = m.IsPostQuantum ? "PQ (`strixs`)" : (string.IsNullOrWhiteSpace(m.Transport) ? m.Backend : m.Transport);
                string tps = m.EwmaTokS > 0 ? $"{m.EwmaTokS:F1}" : "—";
                sb.AppendLine($"| `{m.Id}` | {m.Role} | `{m.Model}` | {transport} | {tps} | {health} |");
            }

            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = sb.ToString().TrimEnd(),
                Timestamp = DateTime.Now
            });
            return;
        }

        // Hot-reload team.json shortcut
        if (trimmed.Equals("reload", StringComparison.OrdinalIgnoreCase))
        {
            bool ok = await _state.ReloadStrixTeamAsync(ct).ConfigureAwait(false);
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                IsError = !ok,
                Content = ok
                    ? $"Reloaded `team.json` on `{_state.StrixTeamEndpoint}` — **{_state.OnlineTeamNodeCount}/{_state.TotalTeamNodeCount}** worker nodes online."
                    : $"Failed to reload Strix Team at `{_state.StrixTeamEndpoint}`: `{_state.LastTeamError ?? "unknown error"}`",
                Timestamp = DateTime.Now
            });
            return;
        }

        // Parallel team dispatch for objective
        var sw = Stopwatch.StartNew();
        _state.ActiveTurnStartUtc = DateTime.UtcNow;
        _state.ActiveTurnSessionId = session.Id;
        _state.ExecutionStatus = AgentExecutionStatus.ExecutingTools;
        _state.StatusText = $"Strix Team: dispatching parallel workers ({_state.StrixNeuraleseMode})...";
        _state.NotifyStateChanged();

        string workspaceContext = BuildWorkspaceContextSnapshot(ActiveWorkspaceRoot, trimmed, _state.TouchedFiles, _graphService);
        string? diverseRisksMember = ResolveDiverseRisksMember(_state.TeamStatus);
        var tasks = BuildParallelTasksForTeamPrompt(trimmed, workspaceContext, diverseRisksMember);
        string workspaceLabel = Path.GetFileName(ActiveWorkspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(workspaceLabel)) workspaceLabel = ActiveWorkspaceRoot;
        string synthesisPrompt =
            $"Synthesize all specialist worker findings into one clear, concise, actionable engineering response (under 400 words) for workspace '{workspaceLabel}' and objective: {trimmed}. Base every point strictly on the provided workspace files and worker outputs.";

        _consoleService.AddLog("TEAM", $"Strix Team /team dispatch ({tasks.Count} subtasks, neuralese={_state.StrixNeuraleseMode}, synth={_state.StrixSynthesizer})");

        try
        {
            var response = await _state.RunManualTeamDispatchAsync(tasks, synthesisPrompt, ct).ConfigureAwait(false);
            sw.Stop();
            double elapsedSec = sw.Elapsed.TotalSeconds;
            _state.LastTurnDuration = sw.Elapsed;

            if (response == null || !response.Ok)
            {
                string err = _state.LastTeamError ?? response?.Error ?? "Strix Team dispatch failed.";
                _state.ExecutionStatus = AgentExecutionStatus.Error;
                _state.LastErrorCategory = "Cluster";
                _state.StatusText = $"Strix Team Error: {err}";
                session.Messages.Add(new ChatMessage
                {
                    Role = "assistant",
                    IsError = true,
                    DurationSeconds = elapsedSec,
                    Content = $"### Strix Team Dispatch Error\n\nCould not dispatch to `{_state.StrixTeamEndpoint}`: `{err}`",
                    Timestamp = DateTime.Now
                });
                return;
            }

            string formatted = FormatStrixTeamDispatchMarkdown(response);
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                ModelUsed = response.Synthesis?.Member ?? "strix-team",
                DurationSeconds = elapsedSec,
                Content = formatted,
                Timestamp = DateTime.Now
            });

            _state.ExecutionStatus = AgentExecutionStatus.Completed;
            _state.StatusText = $"Strix Team completed in {response.TotalWallMs / 1000.0:F2}s ({response.Speedup:F2}x speedup)";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
            _state.StatusText = "Cancelled by user";
        }
        finally
        {
            _state.IsCancelling = false;
            _state.ActiveTurnSessionId = null;
            _state.ActiveTurnStartUtc = null;
            _state.NotifyStateChanged();
        }
    }

    internal static string NormalizeModelFamily(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "";
        string trimmed = model.Trim().ToLowerInvariant();
        int sep = trimmed.IndexOfAny(['-', '_', '/', ':']);
        string head = sep > 0 ? trimmed[..sep] : trimmed;
        int i = head.Length;
        while (i > 0 && (char.IsDigit(head[i - 1]) || head[i - 1] == '.'))
        {
            i--;
        }
        return i > 0 ? head[..i] : head;
    }

    internal static string? ResolveDiverseRisksMember(Glacier.Agent.Llm.StrixTeamStatus? teamStatus)
    {
        if (teamStatus?.Members == null || teamStatus.Members.Count == 0) return null;

        var healthy = teamStatus.Members
            .Where(m => m.Enabled && m.Healthy && !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Model))
            .ToList();
        if (healthy.Count < 2) return null;

        var primary = healthy.FirstOrDefault(m => string.Equals(m.Id, "lead", StringComparison.OrdinalIgnoreCase)) ?? healthy[0];
        string primaryFamily = NormalizeModelFamily(primary.Model);

        var diverse = healthy.FirstOrDefault(m =>
            !string.Equals(m.Id, primary.Id, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(NormalizeModelFamily(m.Model)) &&
            !string.Equals(NormalizeModelFamily(m.Model), primaryFamily, StringComparison.OrdinalIgnoreCase));
        return diverse?.Id;
    }

    private static List<StrixTeamTaskInput> BuildParallelTasksForTeamPrompt(
        string prompt,
        string workspaceContext = "",
        string? diverseRisksMember = null)
    {
        // Place identical shared workspace context BEFORE each task directive so .200 / .101 hit
        // shared-prefix coalescing & --cache-disk KV reuse across all concurrent workers!
        string contextPrefix = string.IsNullOrWhiteSpace(workspaceContext)
            ? ""
            : $"Active Workspace Snapshot:\n{workspaceContext}\n\n---\nTask:\n";
        const string groundingRule =
            "Base your analysis directly on the provided Active Workspace Snapshot and user objective. Cite real file names and components; do not ask for missing artifacts.";

        var explicitParts = prompt
            .Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => p.Length >= 4)
            .ToList();

        if (explicitParts.Count >= 2)
        {
            var explicitTasks = new List<StrixTeamTaskInput>(Math.Min(explicitParts.Count, 8));
            for (int i = 0; i < Math.Min(explicitParts.Count, 8); i++)
            {
                explicitTasks.Add(new StrixTeamTaskInput
                {
                    Id = $"task_{i + 1}",
                    SystemPrompt = $"Be concise and concrete. {groundingRule}",
                    Prompt = $"{contextPrefix}{explicitParts[i]}",
                    Member = "auto",
                    MaxTokens = 220
                });
            }
            return explicitTasks;
        }

        return
        [
            new StrixTeamTaskInput
            {
                Id = "architecture",
                SystemPrompt = $"Focus on clean architecture, interfaces, data flow, and design trade-offs. Be concise and concrete. {groundingRule}",
                Prompt = $"{contextPrefix}Analyze the architecture and core design for: {prompt}",
                Member = "auto",
                MaxTokens = 220
            },
            new StrixTeamTaskInput
            {
                Id = "implementation",
                SystemPrompt = $"Focus on concrete implementation steps, algorithms, and key code structures. Be concise and concrete. {groundingRule}",
                Prompt = $"{contextPrefix}Propose concrete implementation details for: {prompt}",
                Member = "auto",
                MaxTokens = 220
            },
            new StrixTeamTaskInput
            {
                Id = "risks",
                SystemPrompt = $"Focus on edge cases, failure modes, concurrency/security hazards, and mitigations. Be concise and concrete. {groundingRule}",
                Prompt = $"{contextPrefix}Identify edge cases, pitfalls, and failure modes for: {prompt}",
                Member = "auto",
                PreferMember = string.IsNullOrWhiteSpace(diverseRisksMember) ? null : diverseRisksMember,
                MaxTokens = 220
            },
            new StrixTeamTaskInput
            {
                Id = "verification",
                SystemPrompt = $"Focus on performance bottlenecks, benchmarks, and verification/test strategy. Be concise and concrete. {groundingRule}",
                Prompt = $"{contextPrefix}Define performance targets and a verification/test plan for: {prompt}",
                Member = "auto",
                MaxTokens = 220
            }
        ];
    }

    internal static string BuildWorkspaceContextSnapshot(
        string workspaceRoot,
        string prompt,
        IReadOnlyList<string>? touchedFiles = null,
        GlacierWorkspaceGraphService? graphService = null)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || !Directory.Exists(workspaceRoot))
            return string.Empty;

        string rootFull = Path.GetFullPath(workspaceRoot);
        string rootName = Path.GetFileName(rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(rootName)) rootName = rootFull;

        var skipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bin", "obj", ".git", "node_modules", ".vs", "TestResults", ".glacier", ".playwright",
            "dist", "build", "build-win", "__pycache__", ".pytest_cache", "artifacts", "nuget-local"
        };

        var relFiles = new List<string>(96);
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((rootFull, 0));
        int scanned = 0;

        while (queue.Count > 0 && scanned < 600 && relFiles.Count < 200)
        {
            var (dir, depth) = queue.Dequeue();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var f in files)
            {
                scanned++;
                string rel = Path.GetRelativePath(rootFull, f).Replace('\\', '/');
                if (!ContainsSensitiveSecretTarget(rel, out _) &&
                    !ContainsSensitiveSecretTarget(f, out _))
                {
                    relFiles.Add(rel);
                }
                if (relFiles.Count >= 200 || scanned >= 600) break;
            }

            if (depth >= 3) continue;

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var sd in subDirs)
            {
                string name = Path.GetFileName(sd);
                if (string.IsNullOrEmpty(name) || skipDirs.Contains(name)) continue;
                queue.Enqueue((sd, depth + 1));
            }
        }

        relFiles.Sort(StringComparer.OrdinalIgnoreCase);

        static bool IsReadableTextFile(string rel)
        {
            string ext = Path.GetExtension(rel);
            return ext.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".razor", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cpp", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".h", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".hpp", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".py", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".ts", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".js", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cmake", StringComparison.OrdinalIgnoreCase);
        }

        var chosen = new List<(string Rel, int MaxChars)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddCandidate(string rel, int maxChars)
        {
            string norm = rel.Replace('\\', '/').TrimStart('/');
            if (chosen.Count >= 6 || !seen.Add(norm)) return;
            string full = Path.Combine(rootFull, norm.Replace('/', Path.DirectorySeparatorChar));
            if (ContainsSensitiveSecretTarget(norm, out _) ||
                ContainsSensitiveSecretTarget(full, out _))
            {
                return;
            }
            if (File.Exists(full) && IsReadableTextFile(norm))
            {
                chosen.Add((norm, maxChars));
            }
        }

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            foreach (var rel in relFiles)
            {
                string fileName = Path.GetFileName(rel);
                if (prompt.Contains(rel, StringComparison.OrdinalIgnoreCase) ||
                    (fileName.Length >= 4 && prompt.Contains(fileName, StringComparison.OrdinalIgnoreCase)))
                {
                    TryAddCandidate(rel, 2400);
                    if (chosen.Count >= 4) break;
                }
            }

            if (graphService != null && chosen.Count < 5)
            {
                foreach (Match tok in Regex.Matches(prompt, @"\b([A-Za-z_][A-Za-z0-9_\.]{3,})\b"))
                {
                    if (chosen.Count >= 5) break;
                    string? resolved = graphService.TryResolveFilePath(tok.Groups[1].Value);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        string rel = Path.IsPathRooted(resolved) ? Path.GetRelativePath(rootFull, resolved) : resolved;
                        if (!rel.StartsWith("..", StringComparison.Ordinal))
                        {
                            TryAddCandidate(rel, 2000);
                        }
                    }
                }
            }
        }

        if (touchedFiles != null)
        {
            foreach (var tf in touchedFiles)
            {
                if (chosen.Count >= 5) break;
                if (string.IsNullOrWhiteSpace(tf)) continue;
                string rel = Path.IsPathRooted(tf) ? Path.GetRelativePath(rootFull, tf) : tf;
                if (!rel.StartsWith("..", StringComparison.Ordinal))
                {
                    TryAddCandidate(rel, 2000);
                }
            }
        }

        if (chosen.Count == 0)
        {
            foreach (var rel in relFiles)
            {
                if (rel.Equals("README.md", StringComparison.OrdinalIgnoreCase))
                {
                    TryAddCandidate(rel, 2400);
                    break;
                }
            }

            foreach (var rel in relFiles)
            {
                string fileName = Path.GetFileName(rel);
                if (fileName.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("CMakeLists.txt", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("package.json", StringComparison.OrdinalIgnoreCase))
                {
                    TryAddCandidate(rel, 1500);
                    break;
                }
            }

            foreach (var rel in relFiles)
            {
                if (chosen.Count >= 6) break;
                string fileName = Path.GetFileName(rel);
                if (fileName.Equals("Program.cs", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("GlacierStudioMain.razor", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("main.cpp", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("strix_server.cpp", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals("App.razor", StringComparison.OrdinalIgnoreCase))
                {
                    TryAddCandidate(rel, 1500);
                }
            }

            foreach (var rel in relFiles)
            {
                if (chosen.Count >= 6) break;
                if (rel.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                    rel.EndsWith(".razor", StringComparison.OrdinalIgnoreCase) ||
                    rel.EndsWith(".cpp", StringComparison.OrdinalIgnoreCase) ||
                    rel.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                {
                    TryAddCandidate(rel, 1400);
                }
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Workspace: {rootName} ({rootFull})");

        int pathCount = Math.Min(relFiles.Count, 80);
        if (pathCount > 0)
        {
            sb.AppendLine($"Files ({relFiles.Count} indexed, showing {pathCount}):");
            for (int i = 0; i < pathCount; i++)
            {
                sb.AppendLine($"- {relFiles[i]}");
            }
        }

        int totalBudget = 12000;
        int usedBudget = 0;
        if (chosen.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Key file excerpts:");
            foreach (var (rel, maxChars) in chosen)
            {
                int remaining = totalBudget - usedBudget;
                if (remaining < 200) break;
                int cap = Math.Min(maxChars, remaining);
                if (ContainsSensitiveSecretTarget(rel, out _) ||
                    !TryResolveWorkspacePath(rel, rootFull, allowEmptyAsRoot: false, out string full, out _) ||
                    ContainsSensitiveSecretTarget(full, out _))
                {
                    continue;
                }
                try
                {
                    using var reader = new StreamReader(full, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    char[] buf = new char[cap];
                    int read = reader.ReadBlock(buf, 0, cap);
                    if (read > 0)
                    {
                        string excerpt = StudioMemoryService.RedactSecrets(new string(buf, 0, read), out _);
                        sb.AppendLine($"--- {rel} ---");
                        sb.AppendLine(excerpt.TrimEnd());
                        if (reader.Peek() >= 0) sb.AppendLine("... [truncated]");
                        usedBudget += read;
                    }
                }
                catch { }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatStrixTeamDispatchMarkdown(StrixTeamDispatchResponse response)
    {
        var sb = new StringBuilder();
        int okTasks = response.Tasks.Count(t => t.Ok);
        var nodeChips = response.Tasks.Select(t =>
            $"`{t.Id}` -> `{t.Member}` ({t.LatencyMs:F0}ms{(t.Ok ? "" : " ERR")})");

        sb.AppendLine($"> **Strix Team** · {okTasks}/{response.Tasks.Count} workers · **{response.TotalWallMs / 1000.0:F2}s** total (**{response.Speedup:F2}×** parallel speedup)");
        sb.AppendLine($"> **Workers**: {string.Join(" · ", nodeChips)}");
        if (response.Synthesis != null && response.Synthesis.Ok)
        {
            sb.AppendLine($"> **Synthesizer**: `{response.Synthesis.Member}` ({response.Synthesis.LatencyMs:F0}ms)");
        }
        if (response.Neuralese is { Active: true } nsl)
        {
            sb.AppendLine($"> **Neuralese (`{nsl.Mode}`)**: {nsl.RawWorkerChars} → {nsl.CompactWorkerChars} chars (-{nsl.CharSavedPct:F0}% chars / -{nsl.EstTokensSavedPct:F0}% est. tokens · {nsl.WireCompressionRatio:F2}× wire)");
        }
        sb.AppendLine();

        string? body = response.EffectiveContent;
        if (!string.IsNullOrWhiteSpace(body))
        {
            sb.AppendLine(body.Trim());
        }
        else
        {
            foreach (var task in response.Tasks)
            {
                sb.AppendLine($"#### `{task.Id}` ({task.Member})");
                sb.AppendLine(task.Ok ? task.Content : $"*Error*: {task.Error}");
                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string FormatTeamDispatchToolResult(StrixTeamDispatchResponse response)
    {
        if (!response.Ok)
        {
            return $"Error: Strix Team dispatch failed: {response.Error ?? $"HTTP {response.StatusCode}"}";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Strix Team completed {response.Tasks.Count(t => t.Ok)}/{response.Tasks.Count} tasks in {response.TotalWallMs:F0}ms ({response.Speedup:F2}x speedup).");
        if (response.Neuralese is { Active: true } nsl)
        {
            sb.AppendLine($"Neuralese ({nsl.Mode}): {nsl.RawWorkerChars} -> {nsl.CompactWorkerChars} chars (-{nsl.CharSavedPct:F0}%, wire {nsl.WireCompressionRatio:F2}x).");
        }

        if (response.Synthesis != null && response.Synthesis.Ok && !string.IsNullOrWhiteSpace(response.Synthesis.Content))
        {
            sb.AppendLine();
            sb.AppendLine($"[Synthesized by {response.Synthesis.Member} in {response.Synthesis.LatencyMs:F0}ms]");
            sb.AppendLine(response.Synthesis.Content.Trim());
        }
        else
        {
            foreach (var task in response.Tasks)
            {
                sb.AppendLine();
                sb.AppendLine($"[{task.Id} @ {task.Member} · {task.LatencyMs:F0}ms · {(task.Ok ? "OK" : "ERR")}]");
                sb.AppendLine(task.Ok ? task.Content : (task.Error ?? "failed"));
            }
        }

        return sb.ToString().Trim();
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
            bool allowArtifactWrite = !_state.EnforceReadOnlyMode &&
                                      !(_state.HeadlessNonInteractive && _state.RequireDestructiveApproval);
            if (allowArtifactWrite && _state.RequireDestructiveApproval)
            {
                if (!_state.HasUiApprovalSubscriber)
                {
                    allowArtifactWrite = false;
                    _consoleService.AddLog("SECURITY", "Denied automatic team artifact persistence because no interactive UI approval handler is subscribed.");
                }
                else
                {
                    allowArtifactWrite = await _state.RequestToolApprovalAsync(
                        "write_file",
                        "Write generated team implementation artifacts to workspace",
                        null,
                        ct).ConfigureAwait(false);
                }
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
            if (_state.PersistSessions && _state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            _state.NotifyStateChanged();
        }
    }

    internal (string EndpointUrl, string ModelName, bool IsPeerOffload) ResolveFastCompactorTarget()
    {
        if ((_state.StrixTeamEnabled || !_state.DisablePeerCompactorOffload) &&
            _state.StrixTeamStatus?.Members is { Count: > 0 } members)
        {
            var healthyNonLead = members
                .Where(static m =>
                    m.Enabled &&
                    m.Healthy &&
                    !string.IsNullOrWhiteSpace(m.Id) &&
                    !string.Equals(m.Id, "lead", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(m.Role, "lead", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (healthyNonLead.Count > 0)
            {
                var preferred = healthyNonLead.FirstOrDefault(static m => string.Equals(m.Id, "a7-177", StringComparison.OrdinalIgnoreCase))
                    ?? healthyNonLead.FirstOrDefault(static m => string.Equals(m.Id, "worker-101", StringComparison.OrdinalIgnoreCase))
                    ?? healthyNonLead.FirstOrDefault(static m => string.Equals(m.Id, "beast-108", StringComparison.OrdinalIgnoreCase))
                    ?? healthyNonLead[0];

                string endpoint = !string.IsNullOrWhiteSpace(_state.StrixTeamEndpoint)
                    ? _state.StrixTeamEndpoint
                    : _state.EndpointUrl;
                return (endpoint, preferred.Id, true);
            }
        }

        return (_state.EndpointUrl, _state.SelectedModel, false);
    }

    private async Task<LlmStreamResult> SafeQueryNodeAsync(
        string nodeUrl,
        string nodeModel,
        string fallbackUrl,
        string fallbackModel,
        List<JsonObject> messages,
        string nodeName,
        CancellationToken ct,
        float? temperatureOverride = null,
        bool? enableThinkingOverride = null,
        string? reasoningEffortOverride = null,
        int? maxTokensOverride = null)
    {
        try
        {
            return await StreamWithGpuBusyTrackingAsync(
                nodeUrl,
                nodeModel,
                null,
                messages,
                new JsonArray(),
                null,
                null,
                ct,
                temperatureOverride,
                enableThinkingOverride,
                reasoningEffortOverride,
                maxTokensOverride).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _consoleService.AddLog("TEAM", $"Node '{nodeName}' ({nodeUrl}) error: {ex.Message}. Falling back to default studio endpoint ({fallbackUrl}).", isError: true);
            string? fallbackKey = ResolveOriginBoundApiKey(fallbackUrl, _state.ApiKey);
            return await StreamWithGpuBusyTrackingAsync(
                fallbackUrl,
                fallbackModel,
                fallbackKey,
                messages,
                new JsonArray(),
                null,
                null,
                ct,
                temperatureOverride,
                enableThinkingOverride,
                reasoningEffortOverride,
                maxTokensOverride).ConfigureAwait(false);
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
        CancellationToken ct,
        float? temperatureOverride = null,
        bool? enableThinkingOverride = null,
        string? reasoningEffortOverride = null,
        int? maxTokensOverride = null)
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
                ct,
                temperatureOverride,
                enableThinkingOverride,
                reasoningEffortOverride,
                maxTokensOverride).ConfigureAwait(false);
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

    private static readonly TimeSpan ArtifactRegexTimeout = TimeSpan.FromSeconds(1);

    private List<string> PersistExtractedCodeArtifacts(StudioSession session, string workspaceRoot, string? text)
    {
        var writtenFiles = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return writtenFiles;

        try
        {
            // Pattern 1: Explicit <write_file path="...">content</write_file>
            var xmlMatches = Regex.Matches(text, @"<write_file\s+path=[""']([^""']+)[""']\s*>(.*?)</write_file>", RegexOptions.Singleline | RegexOptions.IgnoreCase, ArtifactRegexTimeout);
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
            var splitPathMatches = Regex.Matches(text, @"create (?:the )?[`""']([a-zA-Z0-9_\-]+\.[a-zA-Z0-9]+)[`""'] (?:file )?in [`""']([a-zA-Z0-9_\-\./\\]+)[`""'][^\n\r]*[\r\n]+[^\n\r`]*```(?:csharp|cs|dotnet)?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase, ArtifactRegexTimeout);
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
            var codeBlockMatches = Regex.Matches(text, @"(?:in|at|file|path|to)\s*[`""']([a-zA-Z0-9_\-\./\\]+\.[a-zA-Z0-9]+)[`""'][^\n\r]*[\r\n]+[^\n\r`]*```(?:csharp|cs|dotnet)?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase, ArtifactRegexTimeout);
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
            var commentMatches = Regex.Matches(text, @"```(?:csharp|cs|dotnet)?\s*[\r\n]+(?://|#)\s*(?:File|Path|filepath):\s*[`""']?([a-zA-Z0-9_\-\./\\]+\.[a-zA-Z0-9]+)[`""']?\s*[\r\n]+(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase, ArtifactRegexTimeout);
            foreach (Match m in commentMatches)
            {
                string p = m.Groups[1].Value.Trim();
                string content = m.Groups[2].Value.Trim();
                if (TrySaveArtifact(session, workspaceRoot, p, content, out string savedRel))
                {
                    if (!writtenFiles.Contains(savedRel)) writtenFiles.Add(savedRel);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            _consoleService.AddLog("TEAM", "Artifact extraction timed out while scanning model output.", isError: true);
        }

        return writtenFiles;
    }

    internal bool TrySaveArtifact(StudioSession session, string workspaceRoot, string rawPath, string content, out string savedRelPath)
    {
        savedRelPath = "";
        try
        {
            rawPath = rawPath.Trim().Trim('`', '"', '\'');
            if (string.IsNullOrWhiteSpace(rawPath) || string.IsNullOrWhiteSpace(content)) return false;

            if (ContainsSensitiveSecretTarget(rawPath, out _))
            {
                return false;
            }

            if (!TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out _))
            {
                return false;
            }

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string? beforeContent = File.Exists(fullPath)
                ? StudioFileToolExecutor.ReadFileBoundedForDiff(fullPath)
                : null;
            _state.DiffService.RecordBaselineIfMissing(fullPath, beforeContent);
            _state.DiffService.InvalidateWorkspaceIndex(workspaceRoot);

            File.WriteAllText(fullPath, content, Encoding.UTF8);
            InvalidateReadCacheForPath(fullPath);
            _docPreviewService.LoadFile(fullPath);
            _graphService.IngestFileContent(fullPath, content);
            savedRelPath = _graphService.NormalizeRelativePath(fullPath);
            _state.RecordTouchedFile(savedRelPath);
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

    internal async Task CompactSessionHistoryAsync(
        StudioSession session,
        CancellationToken ct,
        string? workspaceRoot = null,
        bool isAutoCompaction = false,
        string? precomputedLlmSummary = null,
        TimeSpan? llmTimeout = null)
    {
        if (!isAutoCompaction && session.Messages.Count <= 2)
        {
            session.Messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = "Conversation is already compact (2 or fewer messages).",
                Timestamp = DateTime.Now
            });
            return;
        }

        string effectiveWorkspace = string.IsNullOrWhiteSpace(workspaceRoot)
            ? ActiveWorkspaceRoot
            : workspaceRoot;

        if (!isAutoCompaction)
        {
            _state.ExecutionStatus = AgentExecutionStatus.Thinking;
            _state.StatusText = "Compacting conversation history...";
            _state.NotifyStateChanged();
        }

        try
        {
            string archiveRelPath = StudioContextCompactor.WriteTranscriptArchive(effectiveWorkspace, session.Id, session.Messages);
            int tailStart = StudioContextCompactor.FindSafeTailStart(session.Messages, keepTailMessages: 6);
            var olderMessages = session.Messages.Take(tailStart).ToList();
            var preservedTail = session.Messages.Skip(tailStart).ToList();

            bool emitAsUserTurn = isAutoCompaction &&
                (preservedTail.Count == 0 || !string.Equals(preservedTail[0].Role, "user", StringComparison.OrdinalIgnoreCase));
            string activeUserRequest = emitAsUserTurn
                ? StudioContextCompactor.ExtractActiveUserPrompt(session.Messages, maxChars: 4_000)
                : "";

            string activeQueryText = StudioContextCompactor.BuildActiveQueryText(session.Messages, tailStart);
            string? intentTarget = session.WorkingMemory.InspectedFiles.Keys.LastOrDefault()
                ?? session.WorkingMemory.ListedDirectories.Keys.LastOrDefault();
            string rawGraph = _graphService.QueryNeighborhoodSummary(intentTarget ?? "Workspace", maxEdges: 16);
            string? graphSummary = !string.IsNullOrWhiteSpace(rawGraph) &&
                !rawGraph.StartsWith("[Knowledge Graph: No indexed nodes", StringComparison.Ordinal)
                ? rawGraph
                : null;

            var (compactorEndpoint, compactorModel, isPeerOffload) = ResolveFastCompactorTarget();

            string summary = "";
            bool skipLlmSummarizer = isAutoCompaction && string.IsNullOrWhiteSpace(precomputedLlmSummary) && !isPeerOffload;
            if (!string.IsNullOrWhiteSpace(precomputedLlmSummary))
            {
                summary = precomputedLlmSummary.Trim();
            }
            else if (skipLlmSummarizer)
            {
                _consoleService.AddLog("CLAVIER", "[Compact/Fast] Skipped synchronous LLM summarization on lead node (no idle peer); building deterministic handoff.");
            }
            else if (!isAutoCompaction || olderMessages.Count > 0)
            {
                try
                {
                    string promptGroundTruth = StudioContextCompactor.BuildDeterministicGroundTruthSnapshot(
                        effectiveWorkspace,
                        session,
                        session.Messages,
                        archiveRelPath,
                        graphSummary,
                        includeActiveUserPrompt: !emitAsUserTurn);
                    var digestSource = olderMessages.Count > 0 ? olderMessages : session.Messages;
                    string digest = StudioContextCompactor.SelectHighInformationDigest(digestSource, activeQueryText, maxDigestChars: 8_000);
                    var promptMsgs = new List<JsonObject>
                    {
                        new()
                        {
                            ["role"] = "system",
                            ["content"] = StudioContextCompactor.StrictHandoffSystemPrompt
                        },
                        new()
                        {
                            ["role"] = "user",
                            ["content"] = string.IsNullOrWhiteSpace(digest) ? promptGroundTruth : digest
                        }
                    };

                    TimeSpan effectiveTimeout = llmTimeout ?? TimeSpan.FromSeconds(isAutoCompaction ? (isPeerOffload ? 65 : 12) : 45);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeoutCts.CancelAfter(effectiveTimeout);

                    var summaryRes = isPeerOffload
                        ? await StreamModelEndpointCoreAsync(
                            compactorEndpoint,
                            compactorModel,
                            null,
                            promptMsgs,
                            new JsonArray(),
                            null,
                            null,
                            timeoutCts.Token,
                            temperatureOverride: 0.1f,
                            enableThinkingOverride: false,
                            reasoningEffortOverride: "off",
                            maxTokensOverride: 1024).ConfigureAwait(false)
                        : await SafeQueryNodeAsync(
                            compactorEndpoint,
                            compactorModel,
                            _state.EndpointUrl,
                            _state.SelectedModel,
                            promptMsgs,
                            "Compactor",
                            timeoutCts.Token,
                            temperatureOverride: 0.1f,
                            enableThinkingOverride: false,
                            reasoningEffortOverride: "off",
                            maxTokensOverride: 1024).ConfigureAwait(false);
                    summary = (summaryRes.Content ?? "").Trim();
                    if (isPeerOffload && !string.IsNullOrEmpty(summary))
                    {
                        _consoleService.AddLog("CLAVIER", $"[Compact/Peer] Compactor({compactorModel}) generated engineering handoff ({summary.Length} chars).");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception sumEx)
                {
                    _consoleService.AddLog("CLAVIER", $"[Compact] Summarizer fallback to deterministic snapshot: {sumEx.Message}", isError: true);
                    summary = "";
                }
            }

            string handoffText;
            if (!string.IsNullOrWhiteSpace(summary))
            {
                string groundTruth = StudioContextCompactor.BuildDeterministicGroundTruthSnapshot(
                    effectiveWorkspace,
                    session,
                    session.Messages,
                    archiveRelPath,
                    graphSummary,
                    includeActiveUserPrompt: !emitAsUserTurn);
                var sbHandoff = new StringBuilder();
                sbHandoff.AppendLine("### 🗜️ Conversation History Compacted");
                sbHandoff.AppendLine("*Older context was archived losslessly to disk and compressed while preserving the active tail.*");
                sbHandoff.AppendLine();
                sbHandoff.AppendLine(groundTruth);
                sbHandoff.AppendLine();
                sbHandoff.AppendLine("**Structured Engineering Handoff:**");
                sbHandoff.AppendLine();
                sbHandoff.AppendLine(summary);
                handoffText = sbHandoff.ToString().TrimEnd();
            }
            else
            {
                int reservedChars = emitAsUserTurn && !string.IsNullOrWhiteSpace(activeUserRequest)
                    ? activeUserRequest.Length + 240
                    : 0;
                handoffText = StudioContextCompactor.BuildFastDeterministicHandoff(
                    effectiveWorkspace,
                    session,
                    session.Messages,
                    tailStart,
                    activeQueryText,
                    archiveRelPath,
                    graphSummary,
                    includeActiveUserPrompt: !emitAsUserTurn,
                    reservedPrefixChars: reservedChars);
            }

            const string resumeDirective =
                "Continue executing the active task immediately from the preserved tail below. Do NOT stop or summarize 'Next steps' until every requirement and verification command in the active task passes.";

            string finalHandoffContent;
            if (emitAsUserTurn)
            {
                var sbUserHandoff = new StringBuilder(handoffText.Length + activeUserRequest.Length + 320);
                if (!string.IsNullOrWhiteSpace(activeUserRequest))
                {
                    sbUserHandoff.AppendLine("## Active User Request");
                    sbUserHandoff.AppendLine(activeUserRequest);
                    sbUserHandoff.AppendLine();
                }
                sbUserHandoff.AppendLine(handoffText);
                sbUserHandoff.AppendLine();
                sbUserHandoff.AppendLine("---");
                sbUserHandoff.Append(resumeDirective);
                finalHandoffContent = sbUserHandoff.ToString().TrimEnd();
            }
            else
            {
                finalHandoffContent = handoffText;
            }

            session.Messages.Clear();
            session.Messages.Add(new ChatMessage
            {
                Role = emitAsUserTurn ? "user" : "assistant",
                Content = finalHandoffContent,
                Timestamp = DateTime.Now
            });
            foreach (var tailMsg in preservedTail)
            {
                if (string.Equals(tailMsg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    tailMsg.ThinkingContent = BoundPreservedTailThinking(tailMsg.ThinkingContent);
                }
            }
            session.Messages.AddRange(preservedTail);
            InvalidateSessionReadCache(session.Id);

            if (!isAutoCompaction)
            {
                _state.ExecutionStatus = AgentExecutionStatus.Idle;
                _state.StatusText = "Ready";
            }
        }
        catch (OperationCanceledException)
        {
            if (isAutoCompaction)
            {
                throw;
            }
            _state.ExecutionStatus = AgentExecutionStatus.Cancelled;
            _state.StatusText = "Cancelled by user";
        }
        catch (Exception ex)
        {
            if (isAutoCompaction)
            {
                _consoleService.AddLog("CLAVIER", $"[Compact/Tier1] Auto-compaction skipped due to error: {ex.Message}", isError: true);
                return;
            }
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

    private static string? TryNormalizeWorkspaceRelPath(string workspaceRoot, string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(argumentsJson))
            return null;
        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);
            string rawPath = root.TryGetProperty("path", out var pathProp) ? pathProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(rawPath) && root.TryGetProperty("raw", out var rawProp))
            {
                rawPath = rawProp.GetString() ?? "";
            }
            if (!TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out _))
                return null;

            string canonicalRoot = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(workspaceRoot));
            return Path.GetRelativePath(canonicalRoot, fullPath).Replace('\\', '/');
        }
        catch
        {
            return null;
        }
    }

    private static string? TryComputeEditedFileHash(string workspaceRoot, string argumentsJson, out string hashHex)
    {
        hashHex = "";
        if (string.IsNullOrWhiteSpace(workspaceRoot) || string.IsNullOrWhiteSpace(argumentsJson))
            return null;
        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);
            string rawPath = root.TryGetProperty("path", out var pathProp) ? pathProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(rawPath) && root.TryGetProperty("raw", out var rawProp))
            {
                rawPath = rawProp.GetString() ?? "";
            }
            if (!TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot: false, out string fullPath, out _))
                return null;

            var fi = new FileInfo(fullPath);
            if (!fi.Exists || fi.Length > 2 * 1024 * 1024)
                return null;

            byte[] bytes = File.ReadAllBytes(fullPath);
            hashHex = StudioContextCompactor.ComputeSha256Hex(bytes);
            string canonicalRoot = Path.TrimEndingDirectorySeparator(ResolveCanonicalPath(workspaceRoot));
            return Path.GetRelativePath(canonicalRoot, fullPath).Replace('\\', '/');
        }
        catch
        {
            return null;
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

    internal static string ResolveCanonicalPath(string path)
        => StudioFileToolExecutor.ResolveCanonicalPath(path);

    internal bool TryResolveWorkspacePath(string rawPath, bool allowEmptyAsRoot, out string fullPath, out string error)
        => TryResolveWorkspacePath(rawPath, ActiveWorkspaceRoot, allowEmptyAsRoot, out fullPath, out error);

    internal static bool TryResolveWorkspacePath(string rawPath, string workspaceRoot, bool allowEmptyAsRoot, out string fullPath, out string error)
        => StudioFileToolExecutor.TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot, out fullPath, out error);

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
            _consoleService.AddLog("HEADLESS", $"Denied destructive tool '{toolName}' in headless mode (pass --auto-approve to allow mutating tools).");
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

    private async Task<(bool IsSuccess, string Output)> ExecuteToolAsync(
        StudioSession session,
        string workspaceRoot,
        string toolName,
        string argumentsJson,
        CancellationToken ct,
        bool isScheduled = false)
    {
        toolName = toolName.Trim();
        _consoleService.AddLog("AGENT", $"Tool Call: {toolName}({argumentsJson})");
        var memory = session.WorkingMemory;

        try
        {
            var root = ToolArgumentSanitizer.ParseAndSanitize(argumentsJson);

            if (StudioFileToolExecutor.CanHandle(toolName))
            {
                return await _fileToolExecutor.ExecuteAsync(session, workspaceRoot, toolName, root, ct, isScheduled).ConfigureAwait(false);
            }

            switch (toolName.ToLowerInvariant())
            {
                case "run_command":
                    string cmd = root.TryGetProperty("command", out var cmdProp) ? cmdProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(cmd) && root.TryGetProperty("raw", out var rawCmdProp))
                    {
                        cmd = rawCmdProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(cmd)) return (false, "Error: 'command' argument is required.");
                    if (ContainsSensitiveSecretTarget(cmd, out string secretReason))
                    {
                        return (false, $"Error: {secretReason}");
                    }
                    if (GlacierConsoleService.ContainsDisallowedAgentShellConstruct(cmd, out string cmdRejectReason))
                    {
                        return (false, $"Error: {cmdRejectReason}");
                    }
                    if (!await ConfirmDestructiveToolIfNeededAsync("run_command", cmd, null, ct, isScheduled).ConfigureAwait(false))
                    {
                        return (false, isScheduled
                            ? "Error: Command execution is auto-denied during scheduled routine runs."
                            : "Error: Command execution was denied by user.");
                    }

                    var (exitCode, output) = await _consoleService.ExecuteCommandAsync(cmd, "AGENT", ct).ConfigureAwait(false);
                    memory.AddTrace($"Ran command '{cmd}' (Exit: {exitCode})");
                    return (exitCode == 0, $"Exit Code: {exitCode}\nOutput:\n{TruncateCommandOutput(output)}");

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
                    if (ContainsSensitiveSecretTarget(docFile, out string docSecretReason) ||
                        ContainsSensitiveSecretTarget(fullDocPath, out docSecretReason))
                    {
                        return (false, $"Error: {docSecretReason}");
                    }
                    if (!File.Exists(fullDocPath)) return (false, $"Error: File '{docFile}' does not exist.");

                    await _docPreviewService.LoadFileAsync(fullDocPath, ct).ConfigureAwait(false);
                    _state.RecordTouchedFile(_graphService.NormalizeRelativePath(fullDocPath));
                    _state.OpenRightPanel("doc");
                    memory.AddTrace($"Inspected document AST for '{docFile}'");
                    return (true, $"Document '{docFile}' loaded into DocTree Preview. Word Count: {_docPreviewService.ActiveDocument.WordCount}, Outline items: {_docPreviewService.ActiveDocument.Outline.Count}.");

                case "call_mcp_tool":
                    string server = root.TryGetProperty("server", out var sProp) ? sProp.GetString() ?? "" : "SharpTools";
                    string mcpTool = root.TryGetProperty("tool", out var tProp) ? tProp.GetString() ?? "" : "query";
                    string mcpArgs = root.TryGetProperty("arguments", out var aProp) ? aProp.ToString() : "{}";
                    if (isScheduled || _state.EnforceReadOnlyMode)
                    {
                        return (false, $"Error: MCP tool '{server}.{mcpTool}' is blocked during scheduled or read-only runs.");
                    }
                    if (ContainsSensitiveSecretTarget(mcpArgs, out string mcpSecretErr))
                    {
                        return (false, $"Error: {mcpSecretErr}");
                    }
                    if (!await ConfirmDestructiveToolIfNeededAsync("call_mcp_tool", $"{server}:{mcpTool} {mcpArgs}", null, ct, isScheduled).ConfigureAwait(false))
                    {
                        return (false, "Error: MCP tool execution was denied by approval policy.");
                    }
                    string mcpResult = StudioMemoryService.RedactSecrets(await _mcpManager.ExecuteMcpToolAsync(server, mcpTool, mcpArgs, ct).ConfigureAwait(false));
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

                case "search_past_sessions":
                    string sessQuery = root.TryGetProperty("query", out var sqSessProp) ? sqSessProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(sessQuery) && root.TryGetProperty("raw", out var rawSqProp))
                    {
                        sessQuery = rawSqProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(sessQuery))
                        return (false, "Error: 'query' argument is required.");

                    int maxSessResults = root.TryGetProperty("max_results", out var mrProp) && mrProp.TryGetInt32(out int mrVal)
                        ? mrVal
                        : 5;
                    var sessSearchRes = _state.MemoryService.SearchPastSessions(
                        _state.Sessions,
                        sessQuery,
                        excludeSessionId: session.Id,
                        maxResults: maxSessResults);
                    memory.AddTrace($"Searched past sessions for '{sessQuery}' ({sessSearchRes.Hits.Count} hit(s))");
                    return (true, sessSearchRes.FormattedReport);

                case "write_memory":
                {
                    string memTarget = root.TryGetProperty("target", out var mtProp)
                        ? (mtProp.GetString() ?? "workspace").Trim().ToLowerInvariant()
                        : "workspace";
                    if (string.IsNullOrEmpty(memTarget)) memTarget = "workspace";

                    string memContent = root.TryGetProperty("content", out var mcProp)
                        ? mcProp.GetString() ?? ""
                        : "";
                    if (string.IsNullOrWhiteSpace(memContent) && root.TryGetProperty("raw", out var mRawProp))
                    {
                        memContent = mRawProp.GetString() ?? "";
                    }
                    memContent = memContent.Trim();
                    if (string.IsNullOrEmpty(memContent))
                    {
                        return (false, "Error: 'content' argument is required for write_memory.");
                    }

                    bool appendMode = !root.TryGetProperty("append", out var maProp) || maProp.ValueKind != JsonValueKind.False;
                    if (memTarget is not ("workspace" or "user" or "trace"))
                    {
                        return (false, $"Error: Invalid write_memory target '{memTarget}'. Use 'workspace', 'user', or 'trace'.");
                    }

                    string? existingCurated = null;
                    string? nextCurated = null;
                    string previewText = memContent;
                    if (memTarget == "workspace")
                    {
                        existingCurated = _state.MemoryService.TryReadWorkspaceMemory(out string wsCur, out _) ? wsCur : "";
                        nextCurated = appendMode && !string.IsNullOrWhiteSpace(existingCurated)
                            ? $"{existingCurated.TrimEnd()}\n{memContent}"
                            : memContent;
                        var memDiff = StudioDiffService.BuildUnifiedDiff(".glacier/studio/MEMORY.md", existingCurated, nextCurated);
                        previewText = !string.IsNullOrWhiteSpace(memDiff.FormattedText) ? memDiff.FormattedText : "(No textual changes)";
                    }
                    else if (memTarget == "user")
                    {
                        existingCurated = _state.MemoryService.TryReadUserMemory(out string usrCur, out _) ? usrCur : "";
                        nextCurated = appendMode && !string.IsNullOrWhiteSpace(existingCurated)
                            ? $"{existingCurated.TrimEnd()}\n{memContent}"
                            : memContent;
                        var memDiff = StudioDiffService.BuildUnifiedDiff("~/.glacier/USER.md", existingCurated, nextCurated);
                        previewText = !string.IsNullOrWhiteSpace(memDiff.FormattedText) ? memDiff.FormattedText : "(No textual changes)";
                    }

                    if (!await ConfirmDestructiveToolIfNeededAsync("write_memory", $"target={memTarget} ({memContent.Length} chars)", previewText, ct, isScheduled).ConfigureAwait(false))
                    {
                        return (false, isScheduled
                            ? "Error: Writing memory is auto-denied during scheduled routine runs."
                            : "Error: Writing memory was denied by user.");
                    }

                    if (memTarget == "trace")
                    {
                        var traceRec = await _state.MemoryService.RememberAsync(memContent, cancellationToken: ct).ConfigureAwait(false);
                        memory.RecordFact($"Stored MemEx trace '{traceRec.Id}'");
                        _consoleService.AddLog("AGENT", $"Stored curated MemEx trace '{traceRec.Id}'");
                        return (true, $"Saved curated MemEx trace '{traceRec.Id}'.");
                    }

                    bool writeOk = memTarget == "user"
                        ? _state.MemoryService.TryWriteUserMemory(nextCurated!, out bool redactedSecrets, out string memErr)
                        : _state.MemoryService.TryWriteWorkspaceMemory(nextCurated!, out redactedSecrets, out memErr);

                    if (!writeOk)
                    {
                        return (false, string.IsNullOrWhiteSpace(memErr) ? $"Error: Failed writing {memTarget} memory." : memErr);
                    }

                    string targetLabel = memTarget == "user" ? "~/.glacier/USER.md" : ".glacier/studio/MEMORY.md";
                    memory.RecordFact($"Updated {targetLabel}");
                    _consoleService.AddLog("AGENT", $"Updated {targetLabel} ({nextCurated!.Length} chars)");
                    return (true, redactedSecrets
                        ? $"Successfully updated {targetLabel} (potential secret patterns were redacted)."
                        : $"Successfully updated {targetLabel}.");
                }

                case "load_skill":
                    string loadSkillName = root.TryGetProperty("name", out var skNameProp) ? skNameProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(loadSkillName) && root.TryGetProperty("raw", out var rawSkProp))
                    {
                        loadSkillName = rawSkProp.GetString() ?? "";
                    }
                    if (string.IsNullOrWhiteSpace(loadSkillName))
                        return (false, "Error: 'name' argument is required.");

                    if (!_state.SkillsService.TryLoadTier2Body(loadSkillName, IsLocalModelProvider(_state.Provider), out string skillBody, out string skillErr))
                    {
                        return (false, skillErr);
                    }
                    memory.AddTrace($"Loaded skill '{loadSkillName}'");
                    return (true, skillBody);

                case "read_skill_resource":
                    string resSkillName = root.TryGetProperty("skill", out var rsSkillProp) ? rsSkillProp.GetString() ?? "" : "";
                    string resRelPath = root.TryGetProperty("path", out var rsPathProp) ? rsPathProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(resSkillName) || string.IsNullOrWhiteSpace(resRelPath))
                        return (false, "Error: 'skill' and 'path' arguments are required.");

                    if (!_state.SkillsService.TryReadSkillResource(resSkillName, resRelPath, out string resContent, out string resErr))
                    {
                        return (false, resErr);
                    }
                    memory.AddTrace($"Read resource '{resRelPath}' from skill '{resSkillName}'");
                    return (true, resContent);

                case "team_dispatch":
                    if (!_state.StrixTeamEnabled || !_state.AllowAutonomousTeamDispatch)
                    {
                        return (false, "Error: Autonomous Strix Team dispatch is disabled in Studio settings.");
                    }

                    var teamTool = CreateStrixTeamDispatchTool();
                    var dispatchResponse = await teamTool.DispatchFromJsonAsync(argumentsJson, ct).ConfigureAwait(false);
                    memory.AddTrace($"Dispatched {dispatchResponse.Tasks.Count} Strix Team task(s) (ok={dispatchResponse.Ok}, speedup={dispatchResponse.Speedup:F2}x)");
                    return (dispatchResponse.Ok, FormatTeamDispatchToolResult(dispatchResponse));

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

    private string? ResolveOriginBoundApiKey(string targetEndpointUrl, string? candidateApiKey)
    {
        if (string.IsNullOrEmpty(candidateApiKey))
        {
            return null;
        }

        if (!Uri.TryCreate(NormalizeChatCompletionsUrl(targetEndpointUrl), UriKind.Absolute, out var targetUri) ||
            !Uri.TryCreate(NormalizeChatCompletionsUrl(_state.EndpointUrl), UriKind.Absolute, out var configuredUri))
        {
            return null;
        }

        // Reject sending credentials over cleartext HTTP to non-loopback hosts.
        if (!targetUri.IsLoopback && string.Equals(targetUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Never forward a cloud provider key to a loopback fallback endpoint.
        if (targetUri.IsLoopback && !IsLocalModelProvider(_state.Provider) && _state.Provider != ModelServerProvider.LocalCustom)
        {
            return null;
        }

        bool sameOrigin =
            string.Equals(targetUri.Scheme, configuredUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(targetUri.Host, configuredUri.Host, StringComparison.OrdinalIgnoreCase) &&
            targetUri.Port == configuredUri.Port;

        return sameOrigin ? candidateApiKey : null;
    }

    private Task<LlmStreamResult> StreamModelEndpointAsync(
        List<JsonObject> messages,
        JsonArray tools,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct,
        float? temperatureOverride = null,
        bool? enableThinkingOverride = null,
        string? reasoningEffortOverride = null,
        int? maxTokensOverride = null)
    {
        return StreamModelEndpointCoreAsync(
            _state.EndpointUrl,
            _state.SelectedModel,
            _state.ApiKey,
            messages,
            tools,
            onContentDelta,
            onReasoningDelta,
            ct,
            temperatureOverride,
            enableThinkingOverride,
            reasoningEffortOverride,
            maxTokensOverride);
    }

    internal static Activity? StartStudioActivity(
        string spanName,
        string? sessionId = null,
        string? model = null,
        string? adapterId = null,
        bool strictTools = false)
    {
        if (!StudioActivitySource.HasListeners())
        {
            return null;
        }

        Activity? activity = StudioActivitySource.StartActivity(spanName, ActivityKind.Internal);
        if (activity is { IsAllDataRequested: true })
        {
            if (!string.IsNullOrWhiteSpace(sessionId))
                activity.SetTag("session.id", sessionId);
            if (!string.IsNullOrWhiteSpace(model))
                activity.SetTag("gen_ai.request.model", model);
            if (!string.IsNullOrWhiteSpace(adapterId))
                activity.SetTag("glacier.adapter_id", adapterId.Trim());
            if (strictTools)
                activity.SetTag("glacier.strict_tools", true);
        }
        return activity;
    }

    internal JsonObject BuildChatCompletionPayload(
        string? modelName,
        List<JsonObject> messages,
        JsonArray tools,
        float? temperatureOverride = null,
        bool? enableThinkingOverride = null,
        string? reasoningEffortOverride = null,
        int? maxTokensOverride = null,
        StudioRequestExtensionOptions? extensionOverrides = null)
    {
        var payload = new JsonObject
        {
            ["model"] = modelName ?? _state.SelectedModel,
            ["messages"] = new JsonArray(messages.Select(m => (JsonObject)m.DeepClone()).ToArray()),
            ["temperature"] = temperatureOverride ?? _state.Temperature,
            ["max_tokens"] = maxTokensOverride ?? _state.MaxTokens,
            ["stream"] = _state.StreamResponses
        };

        if (_state.RepetitionPenalty > 0f && Math.Abs(_state.RepetitionPenalty - 1.0f) >= 1e-5f)
        {
            payload["repetition_penalty"] = _state.RepetitionPenalty;
        }

        if (_state.StreamResponses && _state.Provider != ModelServerProvider.RemoteGemini)
        {
            payload["stream_options"] = new JsonObject
            {
                ["include_usage"] = true
            };
        }

        bool strictTools = extensionOverrides?.StrictTools ?? _state.StrictTools;
        if (_state.IsAgentMode && tools.Count > 0)
        {
            var clonedTools = (JsonArray)tools.DeepClone();
            if (strictTools)
            {
                ApplyStrictToolSchemas(clonedTools);
            }
            payload["tools"] = clonedTools;
            payload["tool_choice"] = "auto";
        }

        bool? effectiveThinking = enableThinkingOverride ?? _state.EnableThinkingOverride;
        if (effectiveThinking.HasValue || IsLocalModelProvider(_state.Provider) || _state.Provider == ModelServerProvider.RemoteCustom)
        {
            bool thinkingVal = effectiveThinking ?? _state.EnableThinkingMode;
            payload["enable_thinking"] = thinkingVal;
            payload["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = thinkingVal
            };
        }

        string? effectiveReasoningEffort = reasoningEffortOverride ?? _state.ReasoningEffort;
        if (!string.IsNullOrWhiteSpace(effectiveReasoningEffort))
        {
            payload["reasoning_effort"] = effectiveReasoningEffort.Trim();
        }

        // Pillar 25: Forward optional strict response_format JSON schema / json_object constraint
        string? effectiveResponseFormat = extensionOverrides?.ResponseFormatJson ?? _state.ResponseFormatJson;
        if (!string.IsNullOrWhiteSpace(effectiveResponseFormat))
        {
            try
            {
                JsonNode? rfNode = JsonNode.Parse(effectiveResponseFormat.Trim());
                if (rfNode != null)
                {
                    payload["response_format"] = rfNode;
                }
            }
            catch (JsonException ex)
            {
                Trace.TraceWarning($"[GlacierAgentEngine] Ignoring invalid ResponseFormatJson: {ex.Message}");
            }
        }

        // Pillar 26: Forward optional LoRA adapter_id and trimmed repo_commit_sha for Glacier.Serve / OpenAI endpoints
        string? effectiveAdapterId = extensionOverrides?.AdapterId ?? _state.AdapterId;
        if (!string.IsNullOrWhiteSpace(effectiveAdapterId))
        {
            payload["adapter_id"] = effectiveAdapterId.Trim();
        }

        string? effectiveCommitSha = extensionOverrides?.RepoCommitSha ?? _state.RepoCommitSha;
        if (!string.IsNullOrWhiteSpace(effectiveCommitSha))
        {
            payload["repo_commit_sha"] = effectiveCommitSha.Trim();
        }

        return payload;
    }

    /// <summary>
    /// Builds an Anthropic <c>/v1/messages</c>-compatible request payload carrying Pillar 25 strict tools /
    /// <c>response_format</c> and Pillar 26 <c>adapter_id</c> / <c>repo_commit_sha</c> fields.
    /// </summary>
    internal JsonObject BuildAnthropicMessagesPayload(
        string? modelName,
        List<JsonObject> messages,
        JsonArray tools,
        int? maxTokensOverride = null,
        StudioRequestExtensionOptions? extensionOverrides = null)
    {
        var payload = new JsonObject
        {
            ["model"] = modelName ?? _state.SelectedModel,
            ["max_tokens"] = maxTokensOverride ?? _state.MaxTokens,
            ["stream"] = _state.StreamResponses,
            ["messages"] = new JsonArray(messages.Select(m => (JsonObject)m.DeepClone()).ToArray())
        };

        bool strictTools = extensionOverrides?.StrictTools ?? _state.StrictTools;
        if (_state.IsAgentMode && tools.Count > 0)
        {
            var anthropicTools = new JsonArray();
            foreach (JsonNode? node in tools)
            {
                if (node is not JsonObject obj) continue;
                JsonObject? fn = obj["function"] as JsonObject;
                string? name = fn?["name"]?.GetValue<string>() ?? obj["name"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(name)) continue;

                JsonObject schema = fn?["parameters"] is JsonObject pObj
                    ? (JsonObject)pObj.DeepClone()
                    : new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
                if (strictTools)
                {
                    schema["additionalProperties"] = false;
                }

                var toolDef = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = fn?["description"]?.GetValue<string>() ?? "",
                    ["input_schema"] = schema
                };
                if (strictTools)
                {
                    toolDef["strict"] = true;
                }
                anthropicTools.Add(toolDef);
            }
            if (anthropicTools.Count > 0)
            {
                payload["tools"] = anthropicTools;
            }
        }

        string? effectiveResponseFormat = extensionOverrides?.ResponseFormatJson ?? _state.ResponseFormatJson;
        if (!string.IsNullOrWhiteSpace(effectiveResponseFormat))
        {
            try
            {
                JsonNode? rfNode = JsonNode.Parse(effectiveResponseFormat.Trim());
                if (rfNode != null)
                {
                    payload["response_format"] = rfNode;
                }
            }
            catch (JsonException)
            {
            }
        }

        string? effectiveAdapterId = extensionOverrides?.AdapterId ?? _state.AdapterId;
        if (!string.IsNullOrWhiteSpace(effectiveAdapterId))
        {
            payload["adapter_id"] = effectiveAdapterId.Trim();
        }

        string? effectiveCommitSha = extensionOverrides?.RepoCommitSha ?? _state.RepoCommitSha;
        if (!string.IsNullOrWhiteSpace(effectiveCommitSha))
        {
            payload["repo_commit_sha"] = effectiveCommitSha.Trim();
        }

        return payload;
    }

    private static void ApplyStrictToolSchemas(JsonArray tools)
    {
        foreach (JsonNode? item in tools)
        {
            if (item is JsonObject toolObj && toolObj["function"] is JsonObject fnObj)
            {
                fnObj["strict"] = true;
                if (fnObj["parameters"] is JsonObject paramObj)
                {
                    paramObj["additionalProperties"] = false;
                }
            }
        }
    }

    private async Task<LlmStreamResult> StreamModelEndpointCoreAsync(
        string endpointUrl,
        string modelName,
        string? apiKey,
        List<JsonObject> messages,
        JsonArray tools,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct,
        float? temperatureOverride = null,
        bool? enableThinkingOverride = null,
        string? reasoningEffortOverride = null,
        int? maxTokensOverride = null)
    {
        string url = NormalizeChatCompletionsUrl(endpointUrl ?? _state.EndpointUrl);
        string stickySessionId = !string.IsNullOrWhiteSpace(_state.ActiveTurnSessionId)
            ? _state.ActiveTurnSessionId
            : _state.ActiveSession.Id;

        using Activity? llmActivity = StartStudioActivity(
            "studio.llm.request",
            stickySessionId,
            modelName ?? _state.SelectedModel,
            _state.AdapterId,
            _state.StrictTools);

        JsonObject payload = BuildChatCompletionPayload(
            modelName,
            messages,
            tools,
            temperatureOverride,
            enableThinkingOverride,
            reasoningEffortOverride,
            maxTokensOverride);

        string payloadJson = payload.ToJsonString();
        string? effectiveKey = ResolveOriginBoundApiKey(url, apiKey);

        if (!string.IsNullOrEmpty(apiKey) &&
            Uri.TryCreate(url, UriKind.Absolute, out var checkUri) &&
            !checkUri.IsLoopback &&
            string.Equals(checkUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to transmit API credentials over cleartext HTTP to non-loopback host '{checkUri.Host}'. Use HTTPS.");
        }

        HttpRequestMessage CreateHttpRequest()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            req.Headers.Accept.Clear();
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(_state.StreamResponses ? "text/event-stream" : "application/json"));

            if (!string.IsNullOrWhiteSpace(stickySessionId))
            {
                req.Headers.TryAddWithoutValidation("X-Agent-Id", $"studio-{stickySessionId}");
            }

            if (!string.IsNullOrEmpty(effectiveKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", effectiveKey);
            }

            return req;
        }

        const int maxRetries = 3;
        HttpResponseMessage? response = null;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                using var request = CreateHttpRequest();
                var candidateResponse = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                bool isRetryableStatus = candidateResponse.StatusCode is HttpStatusCode.TooManyRequests
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable;

                if (isRetryableStatus && attempt < maxRetries)
                {
                    TimeSpan retryDelay = ComputeRetryDelay(candidateResponse, attempt);
                    candidateResponse.Dispose();
                    await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                    continue;
                }

                response = candidateResponse;
                break;
            }
            catch (HttpRequestException ex) when (attempt < maxRetries && !ct.IsCancellationRequested && !IsConnectionRefused(ex))
            {
                TimeSpan backoff = TimeSpan.FromMilliseconds(Math.Min(10000, 500 * (1 << attempt)));
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
        }

        using HttpResponseMessage activeResponse = response ?? throw new HttpRequestException("Model API request did not produce a response.");
        {
            if (!activeResponse.IsSuccessStatusCode)
            {
                string err = await activeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"Model API error {(int)activeResponse.StatusCode}: {err}");
            }

            string? strixMember = null;
            if (activeResponse.Headers.TryGetValues("X-Strix-Member", out var memberValues))
            {
                strixMember = memberValues.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
            }

            var mediaType = activeResponse.Content.Headers.ContentType?.MediaType ?? "";
            if (!_state.StreamResponses || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                string responseJson = await activeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var nonStreamResult = ParseNonStreamingResponse(responseJson, onContentDelta, onReasoningDelta);
                nonStreamResult.StrixMember = strixMember;
                return nonStreamResult;
            }

            if (!mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                string rawBody = await activeResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                string trimmedBody = rawBody.TrimStart();
                if (trimmedBody.StartsWith('{') || trimmedBody.StartsWith('['))
                {
                    var nonStreamResult = ParseNonStreamingResponse(rawBody, onContentDelta, onReasoningDelta);
                    nonStreamResult.StrixMember = strixMember;
                    return nonStreamResult;
                }

                using var stringReader = new StringReader(rawBody);
                return await ParseSseStreamAsync(stringReader, strixMember, onContentDelta, onReasoningDelta, ct).ConfigureAwait(false);
            }

            using var stream = await activeResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await ParseSseStreamAsync(reader, strixMember, onContentDelta, onReasoningDelta, ct).ConfigureAwait(false);
        }
    }

    private static TimeSpan ComputeRetryDelay(HttpResponseMessage response, int attempt)
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(500 * (1 << attempt));
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
        {
            delay = delta;
        }
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
        {
            TimeSpan until = date - DateTimeOffset.UtcNow;
            if (until > TimeSpan.Zero)
            {
                delay = until;
            }
        }

        if (delay < TimeSpan.FromMilliseconds(100))
            delay = TimeSpan.FromMilliseconds(100);
        if (delay > TimeSpan.FromSeconds(10))
            delay = TimeSpan.FromSeconds(10);
        return delay;
    }

    private static bool IsConnectionRefused(HttpRequestException ex)
        => ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.ConnectionRefused;

    private static async Task<LlmStreamResult> ParseSseStreamAsync(
        TextReader reader,
        string? strixMember,
        Action<string>? onContentDelta,
        Action<string>? onReasoningDelta,
        CancellationToken ct)
    {
        var toolAccumulators = new Dictionary<int, StreamingToolCallAccumulator>();
        var fullContent = new StringBuilder();
        var fullReasoning = new StringBuilder();
        var sseDataBuffer = new StringBuilder();
        int tokenCount = 0;
        int completionTokens = 0;
        int promptTokens = 0;
        int totalTokens = 0;
        int cachedTokens = 0;
        string? finishReason = null;
        double? promptMs = null;
        double? decodeMs = null;
        double? apiTokensPerSecond = null;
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
                        ref cachedTokens,
                        ref finishReason,
                        ref promptMs,
                        ref decodeMs,
                        ref apiTokensPerSecond,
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
                        ref cachedTokens,
                        ref finishReason,
                        ref promptMs,
                        ref decodeMs,
                        ref apiTokensPerSecond,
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
                    ref cachedTokens,
                    ref finishReason,
                    ref promptMs,
                    ref decodeMs,
                    ref apiTokensPerSecond,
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
                ref cachedTokens,
                ref finishReason,
                ref promptMs,
                ref decodeMs,
                ref apiTokensPerSecond,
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
                    Name = a.Name.Trim(),
                    Arguments = string.IsNullOrEmpty(rawArgs) ? "{}" : rawArgs
                };
            })
            .Where(tc => !string.IsNullOrEmpty(tc.Name))
            .ToList();

        string finalContentText = fullContent.ToString();
        string finalReasoningText = fullReasoning.ToString();
        if (string.IsNullOrEmpty(finalReasoningText))
        {
            int unmatchedEndThink = finalContentText.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (unmatchedEndThink >= 0)
            {
                finalReasoningText = finalContentText[..unmatchedEndThink].Trim();
                finalContentText = finalContentText[(unmatchedEndThink + 8)..].TrimStart();
            }
        }

        return new LlmStreamResult
        {
            Content = finalContentText,
            Reasoning = finalReasoningText,
            ToolCalls = finalToolCalls,
            TotalTokens = totalTokens > 0 ? totalTokens : tokenCount,
            CompletionTokens = completionTokens > 0 ? completionTokens : tokenCount,
            PromptTokens = promptTokens,
            CachedTokens = cachedTokens,
            FinishReason = finishReason,
            StrixMember = strixMember,
            PromptMs = promptMs,
            DecodeMs = decodeMs,
            ApiTokensPerSecond = apiTokensPerSecond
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
        ref int cachedTokens,
        ref string? finishReason,
        ref double? promptMs,
        ref double? decodeMs,
        ref double? apiTokensPerSecond,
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
                if (usageElem.TryGetProperty("prompt_tokens_details", out var ptdElem) && ptdElem.ValueKind == JsonValueKind.Object &&
                    ptdElem.TryGetProperty("cached_tokens", out var cachedProp) && cachedProp.ValueKind == JsonValueKind.Number && cachedProp.TryGetInt32(out int cVal))
                    cachedTokens = cVal;
                else if (usageElem.TryGetProperty("cached_tokens", out var directCachedProp) && directCachedProp.ValueKind == JsonValueKind.Number && directCachedProp.TryGetInt32(out int dcVal))
                    cachedTokens = dcVal;
            }

            if (root.TryGetProperty("timings", out var timingsElem) && timingsElem.ValueKind == JsonValueKind.Object)
            {
                if (timingsElem.TryGetProperty("prompt_ms", out var pmProp) && pmProp.ValueKind == JsonValueKind.Number && pmProp.TryGetDouble(out double pmVal))
                    promptMs = pmVal;
                if (timingsElem.TryGetProperty("predicted_ms", out var dmProp) && dmProp.ValueKind == JsonValueKind.Number && dmProp.TryGetDouble(out double dmVal))
                    decodeMs = dmVal;
                if (timingsElem.TryGetProperty("predicted_per_second", out var ppsProp) && ppsProp.ValueKind == JsonValueKind.Number && ppsProp.TryGetDouble(out double ppsVal))
                    apiTokensPerSecond = ppsVal;
            }

            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                return true;
            }

            var firstChoice = choices[0];
            if (firstChoice.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            if (firstChoice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
            {
                string? frVal = frProp.GetString();
                if (!string.IsNullOrWhiteSpace(frVal))
                    finishReason = frVal;
            }

            if (!firstChoice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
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
                        if (fnProp.TryGetProperty("arguments", out var aProp))
                        {
                            if (aProp.ValueKind == JsonValueKind.String)
                            {
                                string aVal = aProp.GetString() ?? "";
                                if (!string.IsNullOrEmpty(aVal)) acc.ArgumentsBuilder.Append(aVal);
                            }
                            else if (aProp.ValueKind == JsonValueKind.Object)
                            {
                                acc.ArgumentsBuilder.Append(aProp.GetRawText());
                            }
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

            if (root.TryGetProperty("error", out var errorElem))
            {
                string errMsg = errorElem.ValueKind == JsonValueKind.Object &&
                                errorElem.TryGetProperty("message", out var msgProp) &&
                                msgProp.ValueKind == JsonValueKind.String
                    ? msgProp.GetString() ?? errorElem.GetRawText()
                    : errorElem.ToString();
                throw new HttpRequestException($"Model API error: {errMsg}");
            }

            if (root.TryGetProperty("usage", out var usageElem) && usageElem.ValueKind == JsonValueKind.Object)
            {
                if (usageElem.TryGetProperty("completion_tokens", out var ctProp) && ctProp.ValueKind == JsonValueKind.Number && ctProp.TryGetInt32(out int ctVal))
                    result.CompletionTokens = ctVal;
                if (usageElem.TryGetProperty("prompt_tokens", out var ptProp) && ptProp.ValueKind == JsonValueKind.Number && ptProp.TryGetInt32(out int ptVal))
                    result.PromptTokens = ptVal;
                if (usageElem.TryGetProperty("total_tokens", out var ttProp) && ttProp.ValueKind == JsonValueKind.Number && ttProp.TryGetInt32(out int ttVal))
                    result.TotalTokens = ttVal;
                if (usageElem.TryGetProperty("prompt_tokens_details", out var ptdElem) && ptdElem.ValueKind == JsonValueKind.Object &&
                    ptdElem.TryGetProperty("cached_tokens", out var cachedProp) && cachedProp.ValueKind == JsonValueKind.Number && cachedProp.TryGetInt32(out int cVal))
                    result.CachedTokens = cVal;
                else if (usageElem.TryGetProperty("cached_tokens", out var directCachedProp) && directCachedProp.ValueKind == JsonValueKind.Number && directCachedProp.TryGetInt32(out int dcVal))
                    result.CachedTokens = dcVal;
            }

            if (root.TryGetProperty("timings", out var timingsElem) && timingsElem.ValueKind == JsonValueKind.Object)
            {
                if (timingsElem.TryGetProperty("prompt_ms", out var pmProp) && pmProp.ValueKind == JsonValueKind.Number && pmProp.TryGetDouble(out double pmVal))
                    result.PromptMs = pmVal;
                if (timingsElem.TryGetProperty("predicted_ms", out var dmProp) && dmProp.ValueKind == JsonValueKind.Number && dmProp.TryGetDouble(out double dmVal))
                    result.DecodeMs = dmVal;
                if (timingsElem.TryGetProperty("predicted_per_second", out var ppsProp) && ppsProp.ValueKind == JsonValueKind.Number && ppsProp.TryGetDouble(out double ppsVal))
                    result.ApiTokensPerSecond = ppsVal;
            }

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var firstChoice = choices[0];
                if (firstChoice.ValueKind == JsonValueKind.Object)
                {
                    if (firstChoice.TryGetProperty("finish_reason", out var frProp) && frProp.ValueKind == JsonValueKind.String)
                    {
                        result.FinishReason = frProp.GetString();
                    }
                }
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

                        int unclosedThinkStart = raw.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
                        if (unclosedThinkStart >= 0)
                        {
                            string unclosedThought = raw[(unclosedThinkStart + 7)..].Trim();
                            if (!string.IsNullOrEmpty(unclosedThought))
                            {
                                result.Reasoning = string.IsNullOrEmpty(result.Reasoning)
                                    ? unclosedThought
                                    : result.Reasoning + "\n" + unclosedThought;
                                onReasoningDelta?.Invoke(unclosedThought);
                            }
                            raw = raw[..unclosedThinkStart].Trim();
                        }
                        else
                        {
                            int unmatchedEndThink = raw.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
                            if (unmatchedEndThink >= 0)
                            {
                                string preThought = raw[..unmatchedEndThink].Trim();
                                if (!string.IsNullOrEmpty(preThought))
                                {
                                    result.Reasoning = string.IsNullOrEmpty(result.Reasoning)
                                        ? preThought
                                        : result.Reasoning + "\n" + preThought;
                                    onReasoningDelta?.Invoke(preThought);
                                }
                                raw = raw[(unmatchedEndThink + 8)..].TrimStart();
                            }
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
                                string fnName = fn.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "").Trim() : "";
                                string fnArgs = "{}";
                                if (fn.TryGetProperty("arguments", out var a))
                                {
                                    if (a.ValueKind == JsonValueKind.String)
                                        fnArgs = a.GetString() ?? "{}";
                                    else if (a.ValueKind == JsonValueKind.Object)
                                        fnArgs = a.GetRawText();
                                }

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

    private string BuildSkillPromptContext(
        bool isLocalModel,
        AnalyzedDeveloperIntent? intent,
        StudioSkillDescriptor? explicitSkill)
    {
        if (_state.SkillsService.Skills.Count == 0)
            return string.Empty;

        var sb = new StringBuilder(512);
        string tier1 = _state.SkillsService.BuildTier1CatalogPrompt(isLocalModel, intent?.MatchedSkills);
        if (!string.IsNullOrWhiteSpace(tier1))
        {
            sb.AppendLine(tier1);
        }

        StudioSkillDescriptor? tier2Skill = explicitSkill ?? intent?.AutoActiveSkill;
        if (tier2Skill != null &&
            _state.SkillsService.TryLoadTier2Body(tier2Skill.Name, isLocalModel, out string tier2Body, out _))
        {
            sb.AppendLine();
            sb.AppendLine(tier2Body);
        }

        return sb.ToString().Trim();
    }

    private string ResolveAtFileMentions(StudioSession session, string prompt, string workspaceRoot, bool isLocalModel)
    {
        if (string.IsNullOrWhiteSpace(prompt) || !prompt.Contains('@', StringComparison.Ordinal))
            return string.Empty;

        var matches = Regex.Matches(prompt, @"(?:^|\s)@(?:""([^""]+)""|([A-Za-z0-9_\-\./\\]+\.[A-Za-z0-9]+))");
        if (matches.Count == 0)
            return string.Empty;

        int maxFiles = 3;
        int perFileCharCap = isLocalModel ? 900 : 2000;
        int totalCharCap = isLocalModel ? 1800 : 4500;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder(512);
        int included = 0;

        foreach (Match m in matches)
        {
            if (included >= maxFiles || sb.Length >= totalCharCap) break;

            string rawPath = !string.IsNullOrWhiteSpace(m.Groups[1].Value)
                ? m.Groups[1].Value.Trim()
                : m.Groups[2].Value.Trim();
            if (string.IsNullOrWhiteSpace(rawPath) || !seen.Add(rawPath))
                continue;

            string? resolvedSafePath = null;
            if (TryResolveWorkspacePath(rawPath, workspaceRoot, allowEmptyAsRoot: false, out string safePath, out _)
                && File.Exists(safePath))
            {
                resolvedSafePath = safePath;
            }
            else
            {
                string? graphCand = _graphService.TryResolveFilePath(rawPath);
                if (!string.IsNullOrEmpty(graphCand) &&
                    TryResolveWorkspacePath(graphCand, workspaceRoot, allowEmptyAsRoot: false, out string graphSafe, out _) &&
                    File.Exists(graphSafe))
                {
                    resolvedSafePath = graphSafe;
                }
            }

            if (resolvedSafePath == null)
                continue;

            if (ContainsSensitiveSecretTarget(rawPath, out _) ||
                ContainsSensitiveSecretTarget(resolvedSafePath, out _))
            {
                continue;
            }

            try
            {
                var info = new FileInfo(resolvedSafePath);
                if (info.Length > 512 * 1024)
                    continue;

                string text = File.ReadAllText(resolvedSafePath, Encoding.UTF8);
                if (text.Length > perFileCharCap)
                {
                    text = text[..perFileCharCap] + "\n... (truncated)";
                }

                string relPath = _graphService.NormalizeRelativePath(resolvedSafePath);
                _state.RecordTouchedFile(relPath);
                session.WorkingMemory.RecordFact($"Referenced @{relPath} ({info.Length} bytes)");

                if (sb.Length == 0)
                {
                    sb.AppendLine("### Referenced Workspace Files (`@mentions`)");
                }
                sb.AppendLine($"#### `{relPath}`");
                sb.AppendLine("```");
                sb.AppendLine(text);
                sb.AppendLine("```");
                included++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"[GlacierAgentEngine] Failed reading @mention '{rawPath}': {ex.Message}");
            }
        }

        string formatted = sb.ToString().Trim();
        return formatted.Length > totalCharCap ? formatted[..totalCharCap] : formatted;
    }

    internal List<JsonObject> BuildMessagesPayload(
        StudioSession session,
        string workspaceRoot,
        string? strategicPlan = null,
        AnalyzedDeveloperIntent? intent = null,
        bool isSynthesisTurn = false,
        MemoryContextInjection? memoryInjection = null,
        string? skillPromptContext = null,
        string? mentionedFilesContext = null,
        string? pinnedSystemPrompt = null)
    {
        var list = new List<JsonObject>();

        bool isLocalModel = IsLocalModelProvider(_state.Provider);

        // Compute cleanedHistory & sliding-window startIndex before building sbSystem so WorkingMemory is only injected when history evicts or during synthesis, preserving KV prefix cache hits across active tool turns.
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

        int maxTotalChars = 240000;
        int maxMessageCount = isLocalModel ? 160 : cleanedHistory.Count;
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

            if (startIndex > 0)
            {
                int quantized = ((startIndex + 19) / 20) * 20;
                if (quantized < cleanedHistory.Count)
                {
                    startIndex = quantized;
                }
            }

            while (startIndex > 0 && cleanedHistory[startIndex].Role == "tool")
            {
                startIndex--;
            }
            if (startIndex > 0 && cleanedHistory[startIndex].Role == "assistant" && cleanedHistory[startIndex - 1].Role == "user")
            {
                startIndex--;
            }
        }

        int lastUserIdx = cleanedHistory.FindLastIndex(m => m.Role == "user");
        var activeMessages = new List<ChatMessage>();
        if (lastUserIdx >= 0 && startIndex > lastUserIdx)
        {
            activeMessages.Add(cleanedHistory[lastUserIdx]);
        }
        activeMessages.AddRange(cleanedHistory.Skip(startIndex));

        if (_state.SuppressDefaultSystemPrompt)
        {
            if (!string.IsNullOrWhiteSpace(_state.CustomSystemPrompt))
            {
                list.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = _state.CustomSystemPrompt
                });
            }
        }
        else if (!_state.IsAgentMode && _state.CustomSystemPrompt != null)
        {
            if (!string.IsNullOrWhiteSpace(_state.CustomSystemPrompt))
            {
                list.Add(new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = _state.CustomSystemPrompt
                });
            }
        }
        else if (!isSynthesisTurn && !string.IsNullOrEmpty(pinnedSystemPrompt))
        {
            list.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = pinnedSystemPrompt
            });
        }
        else
        {
            // System prompt instructing the Glacier Studio Autonomous Agent.
            // Static guidance & tool schemas are placed FIRST so Strix VRAM / --cache-disk KV prefixes stay hot across turns;
            // dynamic per-turn state (Target Scope, WorkingMemory, MemEx recall, @files) is appended LAST.
            var sbSystem = new StringBuilder();
            sbSystem.AppendLine("You are the Glacier Studio Autonomous Agent, an autonomous AI assistant and pair programmer embedded in the Glacier .NET 10 Ecosystem.");
            sbSystem.AppendLine($"Workspace Directory: {workspaceRoot}");
            sbSystem.AppendLine("Operating System: Windows (PowerShell)");
            sbSystem.AppendLine("Zero Secrets Policy: Strictly enforced. Never embed, read, echo, or emit credentials, API keys, or vault passphrases.");

            if (!string.IsNullOrWhiteSpace(_state.CustomSystemPrompt))
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine(_state.CustomSystemPrompt);
            }

            if (_state.IsAgentMode)
        {
            sbSystem.AppendLine();
            sbSystem.AppendLine("## AUTONOMOUS DECISION & HARNESS GUIDELINES:");
            sbSystem.AppendLine("1. Act directly: keep reasoning brief (1-3 sentences before tool calls); never repeat " + "\"let me check\"" + " without emitting a tool call or final answer.");
            sbSystem.AppendLine("2. If no live disk/system state is needed, answer directly and concisely without tools.");
            sbSystem.AppendLine("3. For existing files, prefer `edit_file` (surgical search/replace) over `write_file`; never patch source files via PowerShell `run_command`.");
            sbSystem.AppendLine("4. Never re-read unchanged files already present in context; never fabricate file contents, command outputs, or test results.");
            sbSystem.AppendLine("5. Stay strictly inside Workspace Directory. When installing Python packages, use a project-local `.venv` (never pollute global Python).");
            sbSystem.AppendLine("6. After code changes, run the relevant build/test command via `run_command` and verify real output before concluding.");
            sbSystem.AppendLine("7. When a compiler/test error cites `File.cs(line,col)`, call `read_file` with `start_line`/`end_line` (1-based) instead of PowerShell `Get-Content` indexing, then fix directly with `edit_file` — never re-run a failing build without editing a file first.");

            var allowedTools = intent?.AllowedTools;
            bool hasTools = allowedTools == null || allowedTools.Count > 0;
            if (!isSynthesisTurn && hasTools)
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine("## AVAILABLE TOOLS:");

                if (isLocalModel)
                {
                    var localToolDescs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["run_command"] = "- `run_command`: Run PowerShell/CLI. Args: `{\"command\": \"...\"}`",
                        ["read_file"] = "- `read_file`: Read workspace file (with optional 1-based `start_line`/`end_line`) or PDF text. Args: `{\"path\": \"...\", \"start_line\": 1, \"end_line\": 200}`",
                        ["edit_file"] = "- `edit_file`: Surgical replace in existing file. Args: `{\"path\": \"...\", \"old_text\": \"...\", \"new_text\": \"...\"}`",
                        ["write_file"] = "- `write_file`: Create or overwrite workspace file. Args: `{\"path\": \"...\", \"content\": \"...\"}`",
                        ["delete_file"] = "- `delete_file`: Delete workspace file. Args: `{\"path\": \"...\"}`",
                        ["list_directory"] = "- `list_directory`: List directory contents. Args: `{\"path\": \"...\"}`",
                        ["search_workspace"] = "- `search_workspace`: Search workspace files. Args: `{\"query\": \"...\"}`",
                        ["query_knowledge_graph"] = "- `query_knowledge_graph`: Query in-process AST/ontology. Args: `{\"entity\": \"...\"}`",
                        ["inspect_document"] = "- `inspect_document`: Preview document AST. Args: `{\"path\": \"...\"}`",
                        ["call_mcp_tool"] = "- `call_mcp_tool`: Call MCP tool. Args: `{\"server\": \"...\", \"tool\": \"...\", \"arguments\": {}}`",
                        ["fetch_web_url"] = "- `fetch_web_url`: Fetch web URL/RSS markdown. Args: `{\"url\": \"...\"}`",
                        ["search_web"] = "- `search_web`: Search web/news. Args: `{\"query\": \"...\"}`",
                        ["search_past_sessions"] = "- `search_past_sessions`: Search prior sessions. Args: `{\"query\": \"...\"}`",
                        ["write_memory"] = "- `write_memory`: Persist note to curated memory (`workspace`|`user`|`trace`, requires approval). Args: `{\"target\": \"workspace\", \"content\": \"...\", \"append\": true}`",
                        ["load_skill"] = "- `load_skill`: Load full SKILL.md. Args: `{\"name\": \"...\"}`",
                        ["read_skill_resource"] = "- `read_skill_resource`: Read skill resource. Args: `{\"skill\": \"...\", \"path\": \"...\"}`"
                    };

                    if (allowedTools != null && allowedTools.Count > 0)
                    {
                        foreach (var rawToolName in allowedTools)
                        {
                            string toolName = (rawToolName ?? string.Empty).Trim();
                            if (string.IsNullOrEmpty(toolName)) continue;
                            if (_state.EnforceReadOnlyMode && StudioSkillsService.IsMutatingTool(toolName))
                                continue;
                            if (toolName.Equals("search_past_sessions", StringComparison.OrdinalIgnoreCase) && _state.Sessions.Count <= 1)
                                continue;
                            if ((toolName.Equals("load_skill", StringComparison.OrdinalIgnoreCase) || toolName.Equals("read_skill_resource", StringComparison.OrdinalIgnoreCase)) && _state.SkillsService.Skills.Count == 0)
                                continue;
                            if (localToolDescs.TryGetValue(toolName, out var desc))
                                sbSystem.AppendLine(desc);
                        }
                    }
                    else
                    {
                        foreach (var kv in localToolDescs)
                        {
                            if (_state.EnforceReadOnlyMode && StudioSkillsService.IsMutatingTool(kv.Key))
                                continue;
                            if (kv.Key.Equals("search_past_sessions", StringComparison.OrdinalIgnoreCase) && _state.Sessions.Count <= 1)
                                continue;
                            if ((kv.Key.Equals("load_skill", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("read_skill_resource", StringComparison.OrdinalIgnoreCase)) && _state.SkillsService.Skills.Count == 0)
                                continue;
                            sbSystem.AppendLine(kv.Value);
                        }
                    }
                    if (_state.StrixTeamEnabled && _state.AllowAutonomousTeamDispatch)
                    {
                        sbSystem.AppendLine("- `team_dispatch`: Fan out parallel subtasks across the 4-node Glacier.Strix GPU team. For multi-project builds, architecture design, or multi-file tasks, call `team_dispatch` upfront to parallelize architecture, concurrency/risk review, and test planning before writing code. Args: `{\"tasks\": [{\"id\": \"t1\", \"prompt\": \"...\"}], \"synthesize\": true}`");
                    }
                }
                else
                {
                    var allToolDescriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["run_command"] = "- `run_command`: Executes a PowerShell / CLI command on the local machine (e.g. `Get-Date`, `dotnet test`, `git status`). Args: `{\"command\": \"<command>\"}`.",
                        ["read_file"] = "- `read_file`: Reads text (optionally 1-based `start_line`/`end_line`) or extracted PDF text from a workspace file. Args: `{\"path\": \"<file_path>\", \"start_line\": 1, \"end_line\": 200}`.",
                        ["edit_file"] = "- `edit_file`: Surgically replaces an exact snippet in an existing file. Args: `{\"path\": \"<file_path>\", \"old_text\": \"<exact>\", \"new_text\": \"<replacement>\"}`.",
                        ["write_file"] = "- `write_file`: Creates or overwrites a file in the workspace. Args: `{\"path\": \"<file_path>\", \"content\": \"<text>\"}`.",
                        ["delete_file"] = "- `delete_file`: Deletes a file within the workspace. Args: `{\"path\": \"<file_path>\"}`.",
                        ["list_directory"] = "- `list_directory`: Lists directory contents. Args: `{\"path\": \"<dir_path>\"}` (use \"\" for workspace root).",
                        ["search_workspace"] = "- `search_workspace`: Searches workspace files for symbols or text. Args: `{\"query\": \"<symbol_or_text>\", \"scope\": \"<optional_dir>\"}`.",
                        ["query_knowledge_graph"] = "- `query_knowledge_graph`: Queries in-process Glacier.Graph ontology for symbol/project relationships. Args: `{\"entity\": \"<project_or_type_name>\"}`.",
                        ["inspect_document"] = "- `inspect_document`: Inspects AST structure of Markdown or code file. Args: `{\"path\": \"<file_path>\"}`.",
                        ["call_mcp_tool"] = "- `call_mcp_tool`: Calls an MCP tool. Args: `{\"server\": \"<server>\", \"tool\": \"<tool>\", \"arguments\": {}}`.",
                        ["fetch_web_url"] = "- `fetch_web_url`: Fetches web page or RSS feed content via HTTP, strips HTML, and returns readable markdown text. Args: `{\"url\": \"<http_url>\"}`.",
                        ["search_web"] = "- `search_web`: Searches live web, Google News, and online articles. Args: `{\"query\": \"<keywords_or_news_topic>\"}`.",
                        ["search_past_sessions"] = "- `search_past_sessions`: Searches past workspace sessions (titles, turns, facts, tool results). Args: `{\"query\": \"<keywords>\", \"max_results\": 5}`.",
                        ["write_memory"] = "- `write_memory`: Persists a curated memory note to workspace `MEMORY.md`, global `USER.md`, or `Glacier.MemEx` traces (requires approval). Args: `{\"target\": \"workspace|user|trace\", \"content\": \"<markdown_or_fact>\", \"append\": true}`.",
                        ["load_skill"] = "- `load_skill`: Loads full Tier-2 instructions for a discovered `SKILL.md`. Args: `{\"name\": \"<skill_name>\"}`.",
                        ["read_skill_resource"] = "- `read_skill_resource`: Reads a confined supporting resource inside a skill folder. Args: `{\"skill\": \"<skill_name>\", \"path\": \"<rel_path>\"}`."
                    };

                    if (allowedTools != null && allowedTools.Count > 0)
                    {
                        foreach (var rawToolName in allowedTools)
                        {
                            string toolName = (rawToolName ?? string.Empty).Trim();
                            if (string.IsNullOrEmpty(toolName)) continue;
                            if (_state.EnforceReadOnlyMode && StudioSkillsService.IsMutatingTool(toolName))
                                continue;
                            if (toolName.Equals("search_past_sessions", StringComparison.OrdinalIgnoreCase) && _state.Sessions.Count <= 1)
                                continue;
                            if ((toolName.Equals("load_skill", StringComparison.OrdinalIgnoreCase) || toolName.Equals("read_skill_resource", StringComparison.OrdinalIgnoreCase)) && _state.SkillsService.Skills.Count == 0)
                                continue;
                            if (allToolDescriptions.TryGetValue(toolName, out var desc))
                                sbSystem.AppendLine(desc);
                        }
                    }
                    else
                    {
                        foreach (var kv in allToolDescriptions)
                        {
                            if (_state.EnforceReadOnlyMode && StudioSkillsService.IsMutatingTool(kv.Key))
                                continue;
                            sbSystem.AppendLine(kv.Value);
                        }
                    }

                    if (_state.StrixTeamEnabled && _state.AllowAutonomousTeamDispatch)
                    {
                        sbSystem.AppendLine("- `team_dispatch`: Fans out independent parallel subtasks across the 4-node Glacier.Strix GPU team with Neuralese compression and synthesis. For multi-project builds, architecture design, or multi-file tasks, call `team_dispatch` upfront to parallelize architecture, concurrency/risk review, and test planning across the 4-node team before writing code. Args: `{\"tasks\": [{\"id\": \"<id>\", \"prompt\": \"<prompt>\", \"member\": \"auto\"}], \"synthesize\": true}`.");
                    }
                }

                sbSystem.AppendLine();
                sbSystem.AppendLine("## HOW TO CALL A TOOL:");
                sbSystem.AppendLine("Invoke the registered tool functions directly via the API tool_calls interface. Only if native tool_calls are unavailable, output:");
                sbSystem.AppendLine("<tool_call>");
                sbSystem.AppendLine("{\"name\": \"<tool_name>\", \"arguments\": {\"<arg_name>\": \"<value>\"}}");
                sbSystem.AppendLine("</tool_call>");
                sbSystem.AppendLine("- Batch independent `write_file`, `read_file`, or `run_command` tool calls into a single turn instead of spending separate turns on trivial single checks.");
                sbSystem.AppendLine("- On multi-file build tasks, continue implementing and verifying until all requested source files, tests, and sample workflows exist and pass `dotnet build` and `dotnet test`.");
                sbSystem.AppendLine("If no tool is needed, reply directly to the user in plain Markdown.");
            }

            // Dynamic per-turn context appended at the END so the static system prefix remains KV-cacheable!
            sbSystem.AppendLine();
            sbSystem.AppendLine("## CURRENT WORKSPACE & SESSION CONTEXT:");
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
            else if (targetEntity != "Workspace")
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

            if (isSynthesisTurn || startIndex > 0)
            {
                string memorySummary = session.WorkingMemory.FormatPromptSummary();
                if (!string.IsNullOrWhiteSpace(memorySummary))
                {
                    sbSystem.AppendLine();
                    sbSystem.AppendLine(memorySummary);
                }
            }

            if (memoryInjection != null && !string.IsNullOrWhiteSpace(memoryInjection.FormattedContext))
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine(memoryInjection.FormattedContext);
            }

            if (!string.IsNullOrWhiteSpace(skillPromptContext))
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine(skillPromptContext);
            }

            if (!string.IsNullOrWhiteSpace(mentionedFilesContext))
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine(mentionedFilesContext);
            }

            if (isSynthesisTurn)
            {
                sbSystem.AppendLine();
                sbSystem.AppendLine("## PHASE 4: EXECUTIVE SYNTHESIS (ALL TOOLS COMPLETED — DO NOT CALL ANY MORE TOOLS):");
                sbSystem.AppendLine("1. All required directory, file, and Knowledge Graph inspections have now been executed.");
                sbSystem.AppendLine("2. Do NOT output any `<tool_call>` or `tool_call` blocks.");
                sbSystem.AppendLine("3. Deliver a comprehensive, structured Markdown response grounded strictly in observed tool outputs and facts.");
                sbSystem.AppendLine("4. **HONESTY INVARIANT**: NEVER claim a stage, build, test, or task is complete or passing if any build or test command failed (non-zero exit code) or if a loop/oscillation/stall guard forced this synthesis turn. Instead, state clearly which build/test failed and stop honestly.");
            }
        }

            list.Add(new JsonObject
            {
                ["role"] = "system",
                ["content"] = sbSystem.ToString().Trim()
            });
        }

        // 2. Serialize activeMessages with strictly position-independent formatting so KV prefixes stay 100% append-only across turns.
        int toolMaxChars = isLocalModel ? 12000 : 24000;
        bool emitInterleavedReasoning = !isSynthesisTurn &&
            (IsLocalModelProvider(_state.Provider) || _state.Provider == ModelServerProvider.RemoteCustom);
        var activeToolCallIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < activeMessages.Count; i++)
        {
            var msg = activeMessages[i];

            if (msg.Role == "tool")
            {
                string tcId = msg.ToolCallId ?? "call_0";
                if (activeToolCallIds.Count == 0 || !activeToolCallIds.Contains(tcId))
                {
                    // Skip orphaned tool message that has no matching preceding assistant tool_call
                    continue;
                }

                string rawToolContent = msg.Content ?? "";
                if (rawToolContent.Length > toolMaxChars)
                {
                    int headLen = toolMaxChars / 3;
                    int tailLen = toolMaxChars - headLen - 140;
                    rawToolContent = rawToolContent[..headLen] +
                        $"\n... [Compacted {rawToolContent.Length - headLen - tailLen} chars to fit active context window] ...\n" +
                        rawToolContent[^tailLen..];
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
                    else if (_state.IsAgentMode && !string.IsNullOrWhiteSpace(assistantContent))
                    {
                        assistantContent = StripLeakedToolCallMarkup(assistantContent);
                    }
                }

                var assistantObj = new JsonObject
                {
                    ["role"] = "assistant",
                    ["content"] = string.IsNullOrEmpty(assistantContent) ? null : assistantContent
                };

                if (emitInterleavedReasoning && !string.IsNullOrWhiteSpace(msg.ThinkingContent))
                {
                    assistantObj["reasoning_content"] = msg.ThinkingContent.Trim();
                }

                if (msg.ToolCalls.Count > 0 && !isSynthesisTurn)
                {
                    var toolCallsArray = new JsonArray();
                    for (int tcIdx = 0; tcIdx < msg.ToolCalls.Count; tcIdx++)
                    {
                        var tc = msg.ToolCalls[tcIdx];
                        string tcId = string.IsNullOrEmpty(tc.Id) ? $"call_hist_{i}_{tcIdx}" : tc.Id;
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

    /// <summary>
    /// Detects repeating single- or multi-step tool call cycles (e.g. A,B,A,B or A,B,C,A,B,C or A,A,A)
    /// so oscillating tool loops can be broken instead of consuming the entire turn budget.
    /// </summary>
    internal static bool HasRepeatingToolCycle(IReadOnlyList<string> recentSignatures, int minRepeats = 2, int maxPeriod = 6)
    {
        if (recentSignatures == null || recentSignatures.Count == 0 || minRepeats < 2 || maxPeriod < 1)
            return false;

        int n = recentSignatures.Count;
        for (int p = 1; p <= maxPeriod; p++)
        {
            int effectiveRepeats = p == 1 ? minRepeats + 1 : minRepeats;
            int window = p * effectiveRepeats;
            if (n < window) continue;

            int start = n - window;
            bool match = true;
            for (int i = p; i < window; i++)
            {
                if (!string.Equals(recentSignatures[start + i], recentSignatures[start + (i % p)], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }
            if (match) return true;
        }
        return false;
    }

    private const int MaxPreservedTailThinkingChars = 1200;

    /// <summary>
    /// Bounds preserved-tail assistant thinking to head+tail instead of nulling it out, preventing
    /// reasoning bloat across compaction while avoiding empty &lt;think&gt;&lt;/think&gt; collapse.
    /// </summary>
    internal static string? BoundPreservedTailThinking(string? thinkingContent)
    {
        if (string.IsNullOrWhiteSpace(thinkingContent) || thinkingContent.Length <= MaxPreservedTailThinkingChars)
            return thinkingContent;

        return $"{thinkingContent[..550]}\n...\n{thinkingContent[^550..]}";
    }

    /// <summary>
    /// Bounds terminal command output using head+tail truncation so verbose build/restore logs cannot evict working context.
    /// </summary>
    internal static string TruncateCommandOutput(string? output, int maxChars = 12000)
    {
        if (string.IsNullOrEmpty(output)) return "";
        if (output.Length <= maxChars) return output;

        int headLen = maxChars / 3;
        int tailLen = maxChars - headLen;
        int omitted = output.Length - maxChars;
        return $"{output[..headLen]}\n... [truncated {omitted} chars of command output] ...\n{output[^tailLen..]}";
    }

    /// <summary>
    /// Removes leaked XML tool-call markup (complete or dangling &lt;tool_call&gt; / &lt;function=...&gt; tags) from visible assistant prose.
    /// </summary>
    internal static string StripLeakedToolCallMarkup(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return content ?? "";

        string cleaned = Regex.Replace(content, @"<tool_call>\s*.*?\s*</tool_call>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<function=[a-zA-Z0-9_\-\.]+>\s*.*?\s*</function>", "", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"</?(?:tool_call|function)(?:=[^>\r\n]*)?>", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"(\r?\n){3,}", "\n\n");
        return cleaned.Trim();
    }

    internal static (List<ToolCallItem> ToolCalls, string CleanedContent) ExtractToolCallsFromContent(string content)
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

        // 1b. Match bare <function=name>...</function> blocks (e.g., when opening <tool_call> tag was omitted)
        var bareFnMatches = Regex.Matches(working, @"<function=([a-zA-Z0-9_\-\.]+)>\s*(.*?)\s*</function>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match match in bareFnMatches)
        {
            var tc = TryParseQwenXmlFunctionCall(match.Value);
            if (tc != null)
            {
                toolCalls.Add(tc);
                working = working.Replace(match.Value, "");
            }
        }
        working = Regex.Replace(working, @"</?tool_call>", "", RegexOptions.IgnoreCase);

        // 2. Match explicit ```tool_call ... ``` or ```tool ... ``` protocol blocks only
        var codeBlockMatches = Regex.Matches(working, @"```(?:tool_call|tool)\s*(\{\s*""(?:name|tool|function|action)""\s*:.*?\}?)\s*```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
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

        // 3. Match classic ReAct "Action: <tool>\nAction Input: <json or string>" outside fenced code examples
        string reactScanText = Regex.Replace(working, @"```.*?```", "", RegexOptions.Singleline);
        var reactMatches = Regex.Matches(reactScanText, @"(?:^|\r?\n)\s*(?:Action|Tool):\s*([a-zA-Z0-9_\-\.]+)\s*(?:\r?\n)+(?:Action Input|Arguments|Parameters):\s*(\{[^\r\n]*\}|""[^""\r\n]*""|'[^'\r\n]*'|[^\r\n]+)", RegexOptions.IgnoreCase);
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
            working = working.Replace(match.Value.TrimStart('\r', '\n'), "");
        }

        // Do not extract bare direct function-call syntax (e.g. delete_file("...")) from prose or code examples.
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

            toolName = toolName.Trim();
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

    private StrixTeamDispatchTool CreateStrixTeamDispatchTool()
    {
        var options = new StrixTeamDispatchToolOptions
        {
            DefaultSynthesize = true,
            DefaultSynthesizer = _state.StrixSynthesizer,
            DefaultNeuralese = _state.StrixNeuraleseMode,
            DefaultHedgeMs = _state.StrixHedgeMs,
            SharedContextProvider = query => BuildWorkspaceContextSnapshot(
                ActiveWorkspaceRoot,
                query,
                _state.TouchedFiles,
                _graphService),
            OnStreamEvent = _state.ApplyLiveTeamStreamEvent
        };

        return new StrixTeamDispatchTool(
            _state.GetOrCreateStrixTeamClient(),
            options,
            evt =>
            {
                bool active = evt.Kind == StrixTeamDispatchEventKind.Started;
                _state.UpdateTeamDispatchActivity(
                    isActive: active,
                    summary: evt.Summary,
                    response: evt.Response,
                    error: evt.Kind == StrixTeamDispatchEventKind.Failed ? evt.Error : null);
                _consoleService.AddLog("TEAM", evt.Summary, isError: evt.Kind == StrixTeamDispatchEventKind.Failed);
            });
    }

    internal static (bool Ok, string UpdatedText, int ReplacedCount, string DiagnosticError) ApplySurgicalTextEdit(
        string originalRaw,
        string oldText,
        string newText,
        bool replaceAll = false)
        => StudioFileToolExecutor.ApplySurgicalTextEdit(originalRaw, oldText, newText, replaceAll);

    internal static bool ContainsSensitiveSecretTarget(string input, out string reason)
        => StudioFileToolExecutor.ContainsSensitiveSecretTarget(input, out reason);

    internal static bool LooksLikeBinaryFile(string fullPath)
        => StudioFileToolExecutor.LooksLikeBinaryFile(fullPath);

    internal void InvalidateReadCacheForPath(string canonicalPath)
        => _fileToolExecutor.InvalidateReadCacheForPath(canonicalPath);

    internal void InvalidateSessionReadCache(string sessionId)
        => _fileToolExecutor.InvalidateSessionReadCache(sessionId);

    private JsonArray GetToolsSchema(AnalyzedDeveloperIntent? intent = null)
    {
        var tools = new JsonArray();
        var allowed = intent?.AllowedTools;

        // If Dynamic Skill Gating explicitly specifies 0 tools (e.g. GeneralInquiry), return empty array
        if (allowed != null && allowed.Count == 0)
        {
            return tools;
        }

        bool IsAllowed(string name) =>
            (!_state.EnforceReadOnlyMode || !StudioSkillsService.IsMutatingTool(name)) &&
            (allowed == null || allowed.Any(a => string.Equals((a ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase)));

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
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative or absolute file path." },
                            ["start_line"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based inclusive start line" },
                            ["end_line"] = new JsonObject { ["type"] = "integer", ["description"] = "1-based inclusive end line" }
                        },
                        ["required"] = new JsonArray { "path" }
                    }
                }
            });
        }

        // 3. edit_file (surgical replace — preferred over full write_file)
        if (IsAllowed("edit_file") || IsAllowed("write_file"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "edit_file",
                    ["description"] = "Surgically replaces exact text in an existing workspace file without rewriting the whole file.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Target file path." },
                            ["old_text"] = new JsonObject { ["type"] = "string", ["description"] = "Exact existing snippet to replace." },
                            ["new_text"] = new JsonObject { ["type"] = "string", ["description"] = "Replacement snippet." },
                            ["replace_all"] = new JsonObject { ["type"] = "boolean", ["description"] = "Optional: replace all occurrences (default false)." }
                        },
                        ["required"] = new JsonArray { "path", "old_text", "new_text" }
                    }
                }
            });
        }

        // 4. write_file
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

        // 11. search_past_sessions (when prior sessions exist)
        if (_state.Sessions.Count > 1 && IsAllowed("search_past_sessions"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "search_past_sessions",
                    ["description"] = "Searches past Glacier Studio sessions (titles, messages, facts, tool outputs) via BM25 + recency.",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["query"] = new JsonObject { ["type"] = "string", ["description"] = "Search keywords or phrase." },
                            ["max_results"] = new JsonObject { ["type"] = "integer", ["description"] = "Maximum matching sessions to return (1-15)." }
                        },
                        ["required"] = new JsonArray { "query" }
                    }
                }
            });
        }

        // 12. Progressive-disclosure SKILL.md tools (only when skills are discovered)
        if (_state.SkillsService.Skills.Count > 0)
        {
            if (IsAllowed("load_skill"))
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "load_skill",
                        ["description"] = "Loads the full Tier-2 instructions for a discovered SKILL.md workflow.",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["name"] = new JsonObject { ["type"] = "string", ["description"] = "Skill slug name." }
                            },
                            ["required"] = new JsonArray { "name" }
                        }
                    }
                });
            }

            if (IsAllowed("read_skill_resource"))
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = "read_skill_resource",
                        ["description"] = "Reads a supporting file inside a skill's directory (Tier-3 progressive disclosure).",
                        ["parameters"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["skill"] = new JsonObject { ["type"] = "string", ["description"] = "Skill slug name." },
                                ["path"] = new JsonObject { ["type"] = "string", ["description"] = "Relative path inside the skill directory." }
                            },
                            ["required"] = new JsonArray { "skill", "path" }
                        }
                    }
                });
            }
        }

        // 13. write_memory (approval-gated curated memory persistence)
        if (IsAllowed("write_memory"))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = "write_memory",
                    ["description"] = "Persists a curated note or preference to workspace MEMORY.md, global USER.md, or Glacier.MemEx traces (approval-gated).",
                    ["parameters"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["target"] = new JsonObject { ["type"] = "string", ["description"] = "Memory target: 'workspace', 'user', or 'trace'." },
                            ["content"] = new JsonObject { ["type"] = "string", ["description"] = "Concise markdown note or fact to persist." },
                            ["append"] = new JsonObject { ["type"] = "boolean", ["description"] = "Append to existing file (default true for workspace/user)." }
                        },
                        ["required"] = new JsonArray { "target", "content" }
                    }
                }
            });
        }

        // 14. team_dispatch (Glacier.Agent Strix Team parallel worker fan-out)
        if (_state.StrixTeamEnabled && _state.AllowAutonomousTeamDispatch)
        {
            var teamTool = CreateStrixTeamDispatchTool();
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = teamTool.Name,
                    ["description"] = teamTool.Description,
                    ["parameters"] = teamTool.GetParametersSchema()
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

    internal static bool IsReadOnlyCacheableTool(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return false;
        }

        return toolName.Trim().ToLowerInvariant() switch
        {
            "read_file" or
            "list_directory" or
            "search_workspace" or
            "query_knowledge_graph" or
            "inspect_document" or
            "fetch_web_url" or
            "search_web" or
            "search_past_sessions" or
            "load_skill" or
            "read_skill_resource" => true,
            _ => false
        };
    }

    internal static string NormalizeToolSignature(string? toolName, string? argumentsJson)
    {
        string normalizedName = (toolName ?? "").Trim().ToLowerInvariant();
        string rawArgs = (argumentsJson ?? "").Trim();
        if (string.IsNullOrEmpty(rawArgs))
        {
            return $"{normalizedName}|{{}}";
        }

        try
        {
            using var doc = JsonDocument.Parse(rawArgs);
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                WriteCanonicalJsonElement(writer, doc.RootElement);
            }
            string canonicalArgs = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            return $"{normalizedName}|{canonicalArgs}";
        }
        catch (JsonException)
        {
            return $"{normalizedName}|{rawArgs}";
        }
    }

    private static void WriteCanonicalJsonElement(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                writer.WriteStartObject();
                var props = element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal);
                foreach (var prop in props)
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonicalJsonElement(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            }
            case JsonValueKind.Array:
            {
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonicalJsonElement(writer, item);
                }
                writer.WriteEndArray();
                break;
            }
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
