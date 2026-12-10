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
using Glacier.Agent.Llm;
using Glacier.Agent.Tools;
using Glacier.Studio.Components.Shared;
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
    private readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, long ByteLen, int CharLen, bool WasTruncated)> _readFileDedupCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _routineRunnerCts = new();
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
        StartRoutineRunnerLoop();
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
            if (_state.Sessions.Contains(session))
            {
                await _state.SaveSessionToDiskAsync(session, CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }

        if (!isScheduled &&
            _state.PreferTeamDispatchMode &&
            _state.StrixTeamEnabled &&
            _state.OnlineTeamNodeCount > 0)
        {
            await RunStrixTeamSlashCommandAsync(session, prompt, ct).ConfigureAwait(false);
            if (_state.Sessions.Contains(session))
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
                        ? $"Apply the `{skill.Name}` skill to inspect and complete the current objective."
                        : args.Trim();
                    await RunAgentLoopAsync(session, workspaceRoot, skillPrompt, ct, isScheduled, explicitSkill: skill).ConfigureAwait(false);
                    break;
                }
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
            if (_state.Sessions.Contains(targetSession))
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
        _state.ActiveTurnStartUtc = DateTime.UtcNow;
        _state.ActiveTurnSessionId = session.Id;
        _state.LastStreamChunkUtc = null;
        _state.ExecutionStatus = AgentExecutionStatus.Thinking;
        _state.StatusText = _state.IsAgentMode ? "Architect: Formulating Strategic Plan..." : "Thinking...";
        _state.NotifyStateChanged();

        var stopwatch = Stopwatch.StartNew();

        int maxTurns = _state.IsAgentMode ? Math.Clamp(_state.MaxAgentTurns, 1, 100) : 1;
        int currentTurn = 0;
        int totalCompletionTokens = 0;
        ChatMessage? currentAssistantMsg = null;
        bool isLocalModel = IsLocalModelProvider(_state.Provider);

        // Stage 1: Architect Cognitive Expansion Step via System-1 Intent Router + Hybrid SKILL.md Gating
        AnalyzedDeveloperIntent? analyzedIntent = null;
        string? strategicPlan = null;
        if (_state.IsAgentMode)
        {
            analyzedIntent = GlacierIntentRouter.Analyze(initialPrompt, workspaceRoot, _state.SkillsService, explicitSkill);
            strategicPlan = analyzedIntent.StrategicPlan;
            _consoleService.AddLog("ARCHITECT", $"Strategic Plan formulated: [{analyzedIntent.Archetype}] Target: '{analyzedIntent.Target}' ({analyzedIntent.Confidence * 100f:F1}% conf, {analyzedIntent.LatencyMs:F2}ms)");
        }

        // Turn-1 persistent memory injection (USER.md + MEMORY.md + Glacier.MemEx)
        MemoryContextInjection memoryInjection = MemoryContextInjection.Empty;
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

        string skillPromptContext = BuildSkillPromptContext(isLocalModel, analyzedIntent, explicitSkill);
        string mentionedFilesContext = ResolveAtFileMentions(session, initialPrompt, workspaceRoot, isLocalModel);

        int turnToolCallsExecuted = 0;
        int thinkingLoopNudgeCount = 0;
        string lastToolSignature = "";
        int consecutiveDuplicateToolCalls = 0;
        var executedReadOnlyToolSignatures = new HashSet<string>(StringComparer.Ordinal);
        int consecutiveDuplicateToolCycles = 0;
        var recentExecutedToolSignatures = new List<string>();
        int toolCycleNudgeCount = 0;
        bool forceCycleBreakSynthesis = false;
        var turnToolNames = new List<string>();
        string lastToolSummary = "";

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
                     consecutiveDuplicateToolCycles >= 2 ||
                     forceCycleBreakSynthesis ||
                     (turnToolCallsExecuted >= maxToolTurnsBeforeSynthesis && currentTurn > maxToolTurnsBeforeSynthesis));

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
                    mentionedFilesContext);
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

                // Auto-route primary chat to the live Strix Team coordinator when the local
                // standalone :5055 server is not running and Strix Team already has online nodes.
                if (_state.Provider == ModelServerProvider.LocalGlacierInference &&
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

                        string sig = NormalizeToolSignature(toolCall.Name, toolCall.Arguments);
                        bool isReadOnly = IsReadOnlyCacheableTool(toolCall.Name);
                        bool isSameTurnDuplicate = !sameTurnToolSignatures.Add(sig);
                        bool isDisallowedByPolicy = analyzedIntent?.AllowedTools is { Count: > 0 } allowed &&
                            !string.Equals(toolCall.Name, "team_dispatch", StringComparison.OrdinalIgnoreCase) &&
                            !allowed.Contains(toolCall.Name, StringComparer.OrdinalIgnoreCase);

                        var toolRecord = new AgentToolCallRecord
                        {
                            Id = toolCall.Id,
                            ToolName = toolCall.Name,
                            ArgumentsJson = toolCall.Arguments
                        };
                        currentAssistantMsg.ToolCalls.Add(toolRecord);

                        bool isToolSuccess;
                        string toolResult;

                        if (isDisallowedByPolicy)
                        {
                            cycleDuplicateToolCalls++;
                            isToolSuccess = false;
                            toolRecord.IsPending = false;
                            toolRecord.IsSuccess = false;
                            toolRecord.Duration = TimeSpan.Zero;
                            toolResult = $"[Blocked by read-only policy] `{toolCall.Name}` is disabled for this read-only `{analyzedIntent!.Archetype}` request. Do not modify files — provide your analysis/review directly.";
                            toolRecord.ResultOutput = toolResult;
                            _consoleService.AddLog("CLAVIER", $"Blocked disallowed tool call '{toolCall.Name}' under {analyzedIntent!.Archetype} policy.");
                        }
                        else if (isSameTurnDuplicate || (isReadOnly && executedReadOnlyToolSignatures.Contains(sig)))
                        {
                            cycleDuplicateToolCalls++;
                            isToolSuccess = true;
                            toolRecord.IsPending = false;
                            toolRecord.IsSuccess = true;
                            toolRecord.Duration = TimeSpan.Zero;
                            toolResult = isSameTurnDuplicate && !isReadOnly
                                ? $"[Duplicate call skipped] Exact duplicate `{toolCall.Name}` call within this turn was already executed above."
                                : $"[Duplicate call skipped] `{toolCall.Name}` with these exact arguments was already executed earlier in this turn and its full output is already in your context. Do not repeat it — inspect different files/paths or provide your final answer now.";
                            toolRecord.ResultOutput = toolResult;
                            _consoleService.AddLog("CLAVIER", $"Short-circuited duplicate tool call: {toolCall.Name}");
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
                            _state.StatusText = $"Executing {toolCall.Name}...";
                            _state.NotifyStateChanged();

                            var toolSw = Stopwatch.StartNew();
                            try
                            {
                                (isToolSuccess, toolResult) = await ExecuteToolAsync(session, workspaceRoot, toolCall.Name, toolCall.Arguments, ct, isScheduled).ConfigureAwait(false);
                                turnToolCallsExecuted++;
                                cycleNewToolCalls++;
                                turnToolNames.Add(toolCall.Name);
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
                            }
                            catch
                            {
                                toolSw.Stop();
                                toolRecord.IsSuccess = false;
                                toolRecord.Duration = toolSw.Elapsed;
                                throw;
                            }
                            finally
                            {
                                toolRecord.IsPending = false;
                                _state.NotifyStateChanged();
                            }
                        }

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

                    if (cycleNewToolCalls == 0 && cycleDuplicateToolCalls > 0)
                    {
                        consecutiveDuplicateToolCycles++;
                    }
                    else if (cycleNewToolCalls > 0)
                    {
                        consecutiveDuplicateToolCycles = 0;
                        if (HasRepeatingToolCycle(recentExecutedToolSignatures))
                        {
                            if (toolCycleNudgeCount == 0)
                            {
                                toolCycleNudgeCount++;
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
                        if (sessionToolCount > 0)
                        {
                            _consoleService.AddLog("CLAVIER", "Local model returned empty completion after tool execution; synthesizing ground-truth report from Working Memory & Knowledge Graph.");
                            currentAssistantMsg.Content = SynthesizeGroundTruthReport(session, analyzedIntent);
                            _state.NotifyStateChanged();
                            break;
                        }
                        else
                        {
                            currentAssistantMsg.Content = $"*(Model `{_state.SelectedModel}` returned an empty response. Try toggling Fast mode or clearing the thread with `/clear`.)*";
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

                if (currentAssistantMsg != null && !currentAssistantMsg.IsError && !currentAssistantMsg.IsCancelled)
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
                string full = Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    using var reader = new StreamReader(full, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    char[] buf = new char[cap];
                    int read = reader.ReadBlock(buf, 0, cap);
                    if (read > 0)
                    {
                        string excerpt = new string(buf, 0, read);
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

            string? beforeContent = File.Exists(fullPath)
                ? ReadFileBoundedForDiff(fullPath)
                : null;
            _state.DiffService.RecordBaselineIfMissing(fullPath, beforeContent);
            _state.DiffService.InvalidateWorkspaceIndex(workspaceRoot);

            File.WriteAllText(fullPath, content, Encoding.UTF8);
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
        CancellationToken ct,
        bool isScheduled = false)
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

                    var fi = new FileInfo(fullPath);
                    string dedupKey = BuildReadDedupKey(session.Id, fullPath);
                    if (_readFileDedupCache.TryGetValue(dedupKey, out var cachedRead) &&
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
                        string relPdf = _graphService.NormalizeRelativePath(fullPath);
                        _state.RecordTouchedFile(relPdf);
                        bool pdfTrunc = pdfText.Length > 8000;
                        string pdfOut = pdfTrunc ? pdfText[..8000] + "\n...(truncated)" : pdfText;
                        memory.RecordFileInspection(relPdf, pdfText.Length, Array.Empty<string>());
                        _readFileDedupCache[dedupKey] = (fi.LastWriteTimeUtc, fi.Length, pdfText.Length, pdfTrunc);
                        return (true, pdfOut);
                    }

                    if (LooksLikeBinaryFile(fullPath))
                    {
                        string relBin = _graphService.NormalizeRelativePath(fullPath);
                        return (false, $"Error: `{relBin}` appears to be a binary file ({fi.Length} bytes, extension '{fi.Extension}') and cannot be read as UTF-8 text.");
                    }

                    string content = await File.ReadAllTextAsync(fullPath, ct).ConfigureAwait(false);
                    await _docPreviewService.LoadFileAsync(fullPath, ct).ConfigureAwait(false);

                    var discoveredSymbols = _graphService.IngestFileContent(fullPath, content);
                    await _graphService.IngestFileContentAsync(fullPath, content, ct).ConfigureAwait(false);
                    string relReadPath = _graphService.NormalizeRelativePath(fullPath);
                    _state.RecordTouchedFile(relReadPath);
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

                    bool truncated = content.Length > 8000;
                    _readFileDedupCache[dedupKey] = (fi.LastWriteTimeUtc, fi.Length, content.Length, truncated);
                    return (true, truncated ? content[..8000] + "\n...(truncated)" : content);

                case "edit_file":
                {
                    string ePath = root.TryGetProperty("path", out var epProp) ? epProp.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(ePath) && root.TryGetProperty("raw", out var rawEPathProp))
                    {
                        ePath = rawEPathProp.GetString() ?? "";
                    }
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
                    if (editFileInfo.Length > 2 * 1024 * 1024)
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
                    await _docPreviewService.LoadFileAsync(fullEPath, ct).ConfigureAwait(false);

                    var editedSymbols = _graphService.IngestFileContent(fullEPath, updatedRaw);
                    await _graphService.IngestFileContentAsync(fullEPath, updatedRaw, ct).ConfigureAwait(false);
                    string relEditPath = _graphService.NormalizeRelativePath(fullEPath);
                    _state.RecordTouchedFile(relEditPath);
                    memory.RecordFileInspection(relEditPath, updatedRaw.Length, editedSymbols);
                    memory.RecordFact($"Edited '{relEditPath}' ({replacedCount} occurrence(s))");

                    _consoleService.AddLog("AGENT", $"File edited cleanly: {ePath} ({replacedCount} occurrence(s))");
                    return (true, $"Successfully applied {replacedCount} edit(s) to '{ePath}'.");
                }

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
                    await _docPreviewService.LoadFileAsync(fullWPath, ct).ConfigureAwait(false);

                    var writtenSymbols = _graphService.IngestFileContent(fullWPath, wContent);
                    await _graphService.IngestFileContentAsync(fullWPath, wContent, ct).ConfigureAwait(false);
                    string relWritePath = _graphService.NormalizeRelativePath(fullWPath);
                    _state.RecordTouchedFile(relWritePath);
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

        if (IsLocalModelProvider(_state.Provider))
        {
            payload["chat_template_kwargs"] = new JsonObject
            {
                ["enable_thinking"] = _state.EnableThinkingMode
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        string stickySessionId = !string.IsNullOrWhiteSpace(_state.ActiveTurnSessionId)
            ? _state.ActiveTurnSessionId
            : _state.ActiveSession.Id;
        if (!string.IsNullOrWhiteSpace(stickySessionId))
        {
            request.Headers.TryAddWithoutValidation("X-Agent-Id", $"studio-{stickySessionId}");
        }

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

    private static string ReadFileBoundedForDiff(string fullPath)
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

    internal List<JsonObject> BuildMessagesPayload(
        StudioSession session,
        string workspaceRoot,
        string? strategicPlan = null,
        AnalyzedDeveloperIntent? intent = null,
        bool isSynthesisTurn = false,
        MemoryContextInjection? memoryInjection = null,
        string? skillPromptContext = null,
        string? mentionedFilesContext = null)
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

        // System prompt instructing the Glacier Studio Autonomous Agent.
        // Static guidance & tool schemas are placed FIRST so Strix VRAM / --cache-disk KV prefixes stay hot across turns;
        // dynamic per-turn state (Target Scope, WorkingMemory, MemEx recall, @files) is appended LAST.
        var sbSystem = new StringBuilder();
        sbSystem.AppendLine("You are the Glacier Studio Autonomous Agent, an autonomous AI assistant and pair programmer embedded in the Glacier .NET 10 Ecosystem.");
        sbSystem.AppendLine($"Workspace Directory: {workspaceRoot}");
        sbSystem.AppendLine("Operating System: Windows (PowerShell)");
        sbSystem.AppendLine("Zero Secrets Policy: Strictly enforced. Never embed, read, echo, or emit credentials, API keys, or vault passphrases.");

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
                        ["read_file"] = "- `read_file`: Read workspace file or PDF text. Args: `{\"path\": \"...\"}`",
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
                        foreach (var toolName in allowedTools)
                        {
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
                        ["read_file"] = "- `read_file`: Reads text or extracted PDF text from a workspace file. Args: `{\"path\": \"<file_path>\"}`.",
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
                        foreach (var toolName in allowedTools)
                        {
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
                        foreach (var desc in allToolDescriptions.Values)
                            sbSystem.AppendLine(desc);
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

            if (isSynthesisTurn)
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
            }
        }

        list.Add(new JsonObject
        {
            ["role"] = "system",
            ["content"] = sbSystem.ToString().Trim()
        });

        // 2. Serialize activeMessages with strictly position-independent formatting so KV prefixes stay 100% append-only across turns.
        int toolMaxChars = isLocalModel ? 4000 : 8000;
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
                    else if (!string.IsNullOrWhiteSpace(assistantContent))
                    {
                        assistantContent = StripLeakedToolCallMarkup(assistantContent);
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
    internal static bool HasRepeatingToolCycle(IReadOnlyList<string> recentSignatures, int minRepeats = 2, int maxPeriod = 3)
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
        var directCallMatches = Regex.Matches(working, @"\b(run_command|read_file|edit_file|write_file|delete_file|list_directory|search_workspace|query_knowledge_graph|inspect_document|call_mcp_tool|fetch_web_url|search_web)\s*\(\s*(?:(?:path|command|file|query|entity|url)\s*=\s*)?[""']([^""']*)[""']\s*\)", RegexOptions.IgnoreCase);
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

    internal static bool ContainsSensitiveSecretTarget(string input, out string reason)
    {
        reason = "";
        if (string.IsNullOrWhiteSpace(input)) return false;

        string[] blockedTargets =
        [
            ".vault_pass",
            ".strix_cluster_psk",
            "secrets.enc.json",
            "http-client.private.env.json",
            "GLACIER_VAULT_PASSPHRASE",
            "GEMINI_API_KEY",
            "OPENAI_API_KEY",
            "/proc/self/environ"
        ];

        foreach (string target in blockedTargets)
        {
            if (input.Contains(target, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Access to sensitive credential target '{target}' is blocked by Zero Secrets Policy.";
                return true;
            }
        }

        if (Regex.IsMatch(
                input,
                @"(?:^|[\s""'/\\])\.env(?:\.(?!example\b|template\b|sample\b)[a-zA-Z0-9_-]+)?(?=$|[\s""'/\\:;])",
                RegexOptions.IgnoreCase))
        {
            reason = "Access to sensitive credential target '.env' is blocked by Zero Secrets Policy.";
            return true;
        }

        return false;
    }

    internal static bool LooksLikeBinaryFile(string fullPath)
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

    private static async Task<(bool Ok, string Output)> ExtractPdfTextBoundedAsync(string fullPath, CancellationToken ct)
    {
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
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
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

    private static string BuildReadDedupKey(string sessionId, string fullPath)
        => $"{sessionId}|{Path.GetFullPath(fullPath)}";

    internal void InvalidateReadCacheForPath(string canonicalPath)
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

    private void InvalidateSessionReadCache(string sessionId)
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
