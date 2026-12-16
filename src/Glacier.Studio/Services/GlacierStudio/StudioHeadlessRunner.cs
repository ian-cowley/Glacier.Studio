using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glacier.Studio.Serialization;

namespace Glacier.Studio.Services;

public sealed record StudioHeadlessOptions(
    bool Headless = false,
    string? Workspace = null,
    string? Prompt = null,
    string? PromptFile = null,
    bool ReadStdin = false,
    string? Endpoint = null,
    string? Model = null,
    string? ApiKey = null,
    string? Provider = null,
    int? MaxTokens = null,
    float? Temperature = null,
    float? RepetitionPenalty = null,
    bool? EnableThinking = null,
    string? ReasoningEffort = null,
    string? SystemPrompt = null,
    string? SystemPromptFile = null,
    bool NoSystemPrompt = false,
    bool ChatOnly = false,
    bool NoRouter = false,
    string? StrixEndpoint = null,
    bool Team = false,
    bool PreferTeam = false,
    bool NoTeam = false,
    string? SessionId = null,
    bool Ephemeral = false,
    bool NoMemory = false,
    bool NoMcp = false,
    bool Isolated = false,
    bool Stream = true,
    bool ReadOnly = false,
    bool AutoApprove = false,
    bool JsonEvents = false,
    int TimeoutSeconds = 300,
    int MaxTurns = 50,
    bool ShowHelp = false);

public sealed class StudioHeadlessEventWriter
{
    private readonly TextWriter _writer;
    private readonly Lock _lock = new();

    public StudioHeadlessEventWriter(TextWriter writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    public void Write(StudioHeadlessEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);

        var sanitized = new StudioHeadlessEvent
        {
            SchemaVersion = string.IsNullOrWhiteSpace(evt.SchemaVersion) ? "1.0" : evt.SchemaVersion,
            Event = evt.Event,
            TimestampUtc = string.IsNullOrWhiteSpace(evt.TimestampUtc) ? DateTimeOffset.UtcNow.ToString("O") : evt.TimestampUtc,
            Step = evt.Step,
            Role = evt.Role is null ? null : StudioMemoryService.RedactSecrets(evt.Role, out _),
            Tool = evt.Tool is null ? null : StudioMemoryService.RedactSecrets(evt.Tool, out _),
            Message = evt.Message is null ? null : StudioMemoryService.RedactSecrets(evt.Message, out _),
            Success = evt.Success,
            ExitCode = evt.ExitCode,
            SessionId = evt.SessionId,
            WorkspaceRoot = evt.WorkspaceRoot,
            Model = evt.Model,
            ReadOnly = evt.ReadOnly,
            AutoApprove = evt.AutoApprove,
            PromptTokens = evt.PromptTokens,
            CompletionTokens = evt.CompletionTokens,
            TotalTokens = evt.TotalTokens,
            CachedTokens = evt.CachedTokens,
            ThinkingContent = evt.ThinkingContent is null ? null : StudioMemoryService.RedactSecrets(evt.ThinkingContent, out _),
            FinishReason = evt.FinishReason,
            Truncated = evt.Truncated,
            ElapsedMs = evt.ElapsedMs,
            TokensPerSecond = evt.TokensPerSecond,
            StrixMember = evt.StrixMember,
            TurnsUsed = evt.TurnsUsed,
            ToolCallCount = evt.ToolCallCount,
            ToolArguments = evt.ToolArguments is null ? null : StudioMemoryService.RedactSecrets(evt.ToolArguments, out _),
            DurationMs = evt.DurationMs
        };

        string line = JsonSerializer.Serialize(sanitized, StudioJsonContext.Default.StudioHeadlessEvent);
        lock (_lock)
        {
            _writer.WriteLine(line);
            _writer.Flush();
        }
    }
}

public static class StudioHeadlessRunner
{
    public static bool IsHeadlessInvocation(string[]? args)
    {
        if (args is null || args.Length == 0)
            return false;

        foreach (string raw in args)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string token = raw.Split('=', 2)[0].Trim();
            if (token.Equals("--headless", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--json-events", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--prompt", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("-p", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--prompt-file", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--stdin", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--chat-only", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--no-tools", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--ephemeral", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--no-save-session", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--isolated", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--session-id", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--read-only", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--auto-approve", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                token.Equals("/?", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static string GetHelpText() =>
        """
        Glacier Studio - Headless Non-Interactive Mode

        Usage:
          glacier-studio --headless [options] [-p <prompt> | --prompt-file <path|-> | --stdin]

        Options:
          --headless                  Run GlacierAgentEngine without starting the desktop UI
          --workspace <dir>           Target workspace directory (default: current directory)
          -p, --prompt <text>         Prompt text to execute
          --prompt-file <path|->      Read prompt text from a UTF-8 file, or '-' for stdin
          --stdin                     Read prompt text explicitly from redirected stdin
          --provider <name>           ModelServerProvider enum value (e.g. LocalOllama, RemoteCustom)
          --endpoint <url>            OpenAI-compatible /v1 endpoint URL
          --model <id>                Model identifier
          --api-key <key>             In-memory API key for this run (never persisted to disk)
          --max-tokens <n>            Maximum output tokens (1..131072)
          --temperature <float>       Sampling temperature (>= 0)
          --repetition-penalty <f>    Repetition penalty (> 0; 1.0 omits field from payload)
          --thinking                  Force thinking/reasoning mode on
          --no-thinking               Force thinking/reasoning mode off
          --reasoning-effort <level>  Reasoning effort level: off|low|medium|high|xhigh|draft
          --system-prompt <text>      Custom system prompt (empty "" implies --no-system-prompt)
          --system-prompt-file <path> Read custom system prompt from a UTF-8 file
          --no-system-prompt          Suppress system prompt entirely
          --chat-only, --no-tools     Disable tools, intent router, skills, and memory injection
          --no-router                 Bypass Clavier intent router gating and nudges in agent mode
          --strix-endpoint <url>      Strix Team coordinator base URL
          --team                      Enable Strix Team and probe nodes on startup
          --prefer-team               Prefer autonomous Strix Team dispatch for agent prompts
          --no-team                   Disable Strix Team coordinator and team_dispatch tool
          --session-id <id>           Load/save a specific session ID (1-64 chars [a-zA-Z0-9_-])
          --ephemeral, --no-save-session  Do not persist session JSON files to disk
          --no-memory                 Disable MemEx / USER.md / MEMORY.md loading and capture
          --no-mcp                    Skip loading configured MCP servers
          --isolated                  Skip prefs, sessions, MemEx, skills, MCP, graph bootstrap, DocTree
          --no-stream                 Disable SSE streaming (use non-streaming JSON completions)
          --read-only                 Enforce read-only mode (exclude and reject mutating tools)
          --auto-approve              Allow destructive tool calls without interactive UI prompts
          --json-events               Emit single-line NDJSON lifecycle events on stdout
          --timeout <sec>             Execution timeout in seconds (default: 300)
          --max-turns <n>             Maximum agent turns (default: 50)
          -h, --help                  Show this help text and exit
        """;

    public static StudioHeadlessOptions ParseOptions(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        bool headless = false;
        string? workspace = null;
        string? promptFlag = null;
        string? promptFile = null;
        bool readStdin = false;
        string? endpoint = null;
        string? model = null;
        string? apiKey = null;
        string? provider = null;
        int? maxTokens = null;
        float? temperature = null;
        float? repetitionPenalty = null;
        bool? enableThinking = null;
        string? reasoningEffort = null;
        string? systemPrompt = null;
        string? systemPromptFile = null;
        bool noSystemPrompt = false;
        bool chatOnly = false;
        bool noRouter = false;
        string? strixEndpoint = null;
        bool team = false;
        bool preferTeam = false;
        bool noTeam = false;
        string? sessionId = null;
        bool ephemeral = false;
        bool noMemory = false;
        bool noMcp = false;
        bool isolated = false;
        bool stream = true;
        bool readOnly = false;
        bool autoApprove = false;
        bool jsonEvents = false;
        int timeoutSeconds = 300;
        int maxTurns = 50;
        bool showHelp = false;
        var positionalParts = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (TrySplitEqualsFlag(raw, out string eqFlag, out string eqVal))
            {
                switch (eqFlag)
                {
                    case "--headless":
                        headless = ParseBool(eqFlag, eqVal);
                        break;
                    case "--workspace":
                        workspace = RequireNonEmpty(eqFlag, eqVal);
                        break;
                    case "-p":
                    case "--prompt":
                        promptFlag = RequireNonEmpty(eqFlag, eqVal);
                        break;
                    case "--prompt-file":
                        promptFile = RequireNonEmpty(eqFlag, eqVal);
                        break;
                    case "--stdin":
                        readStdin = ParseBool(eqFlag, eqVal);
                        break;
                    case "--endpoint":
                        endpoint = ValidateEndpoint(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--model":
                        model = RequireNonEmpty(eqFlag, eqVal);
                        break;
                    case "--api-key":
                        apiKey = eqVal;
                        break;
                    case "--provider":
                        provider = ValidateProvider(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--max-tokens":
                        maxTokens = ParseIntRange(eqFlag, RequireNonEmpty(eqFlag, eqVal), 1, 131072);
                        break;
                    case "--temperature":
                        temperature = ParseNonNegativeFloat(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--repetition-penalty":
                        repetitionPenalty = ParsePositiveFloat(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--thinking":
                        enableThinking = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-thinking":
                        enableThinking = !ParseBool(eqFlag, eqVal);
                        break;
                    case "--reasoning-effort":
                        reasoningEffort = ValidateReasoningEffort(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--system-prompt":
                        systemPrompt = eqVal;
                        if (string.IsNullOrEmpty(eqVal))
                            noSystemPrompt = true;
                        break;
                    case "--system-prompt-file":
                        systemPromptFile = RequireNonEmpty(eqFlag, eqVal);
                        break;
                    case "--no-system-prompt":
                        noSystemPrompt = ParseBool(eqFlag, eqVal);
                        break;
                    case "--chat-only":
                    case "--no-tools":
                        chatOnly = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-router":
                        noRouter = ParseBool(eqFlag, eqVal);
                        break;
                    case "--strix-endpoint":
                        strixEndpoint = ValidateEndpoint(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--team":
                        team = ParseBool(eqFlag, eqVal);
                        break;
                    case "--prefer-team":
                        preferTeam = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-team":
                        noTeam = ParseBool(eqFlag, eqVal);
                        break;
                    case "--session-id":
                        sessionId = ValidateSessionId(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--ephemeral":
                    case "--no-save-session":
                        ephemeral = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-memory":
                        noMemory = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-mcp":
                        noMcp = ParseBool(eqFlag, eqVal);
                        break;
                    case "--isolated":
                        isolated = ParseBool(eqFlag, eqVal);
                        break;
                    case "--stream":
                        stream = ParseBool(eqFlag, eqVal);
                        break;
                    case "--no-stream":
                        stream = !ParseBool(eqFlag, eqVal);
                        break;
                    case "--read-only":
                        readOnly = ParseBool(eqFlag, eqVal);
                        break;
                    case "--auto-approve":
                        autoApprove = ParseBool(eqFlag, eqVal);
                        break;
                    case "--json-events":
                        jsonEvents = ParseBool(eqFlag, eqVal);
                        break;
                    case "--timeout":
                        timeoutSeconds = ParsePositiveInt(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    case "--max-turns":
                        maxTurns = ParsePositiveInt(eqFlag, RequireNonEmpty(eqFlag, eqVal));
                        break;
                    default:
                        throw new ArgumentException($"Unknown option '{raw}'.");
                }
                continue;
            }

            switch (raw.ToLowerInvariant())
            {
                case "-h":
                case "--help":
                case "/?":
                    showHelp = true;
                    break;
                case "--headless":
                    headless = true;
                    break;
                case "--workspace":
                    workspace = RequireNonEmpty(raw, TakeValue(args, ref i, raw));
                    break;
                case "-p":
                case "--prompt":
                    promptFlag = RequireNonEmpty(raw, TakeValue(args, ref i, raw));
                    break;
                case "--prompt-file":
                    promptFile = RequireNonEmpty(raw, TakeValue(args, ref i, raw));
                    break;
                case "--stdin":
                    readStdin = true;
                    break;
                case "--endpoint":
                    endpoint = ValidateEndpoint(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--model":
                    model = RequireNonEmpty(raw, TakeValue(args, ref i, raw));
                    break;
                case "--api-key":
                    apiKey = TakeValue(args, ref i, raw);
                    break;
                case "--provider":
                    provider = ValidateProvider(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--max-tokens":
                    maxTokens = ParseIntRange(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)), 1, 131072);
                    break;
                case "--temperature":
                    temperature = ParseNonNegativeFloat(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--repetition-penalty":
                    repetitionPenalty = ParsePositiveFloat(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--thinking":
                    enableThinking = true;
                    break;
                case "--no-thinking":
                    enableThinking = false;
                    break;
                case "--reasoning-effort":
                    reasoningEffort = ValidateReasoningEffort(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--system-prompt":
                    systemPrompt = TakeValue(args, ref i, raw);
                    if (string.IsNullOrEmpty(systemPrompt))
                        noSystemPrompt = true;
                    break;
                case "--system-prompt-file":
                    systemPromptFile = RequireNonEmpty(raw, TakeValue(args, ref i, raw));
                    break;
                case "--no-system-prompt":
                    noSystemPrompt = true;
                    break;
                case "--chat-only":
                case "--no-tools":
                    chatOnly = true;
                    break;
                case "--no-router":
                    noRouter = true;
                    break;
                case "--strix-endpoint":
                    strixEndpoint = ValidateEndpoint(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--team":
                    team = true;
                    break;
                case "--prefer-team":
                    preferTeam = true;
                    break;
                case "--no-team":
                    noTeam = true;
                    break;
                case "--session-id":
                    sessionId = ValidateSessionId(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--ephemeral":
                case "--no-save-session":
                    ephemeral = true;
                    break;
                case "--no-memory":
                    noMemory = true;
                    break;
                case "--no-mcp":
                    noMcp = true;
                    break;
                case "--isolated":
                    isolated = true;
                    break;
                case "--stream":
                    stream = true;
                    break;
                case "--no-stream":
                    stream = false;
                    break;
                case "--read-only":
                    readOnly = true;
                    break;
                case "--auto-approve":
                    autoApprove = true;
                    break;
                case "--json-events":
                    jsonEvents = true;
                    break;
                case "--timeout":
                    timeoutSeconds = ParsePositiveInt(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                case "--max-turns":
                    maxTurns = ParsePositiveInt(raw, RequireNonEmpty(raw, TakeValue(args, ref i, raw)));
                    break;
                default:
                    if (raw.StartsWith('-'))
                        throw new ArgumentException($"Unknown option '{raw}'.");
                    positionalParts.Add(raw);
                    break;
            }
        }

        string? positionalPrompt = positionalParts.Count > 0 ? string.Join(" ", positionalParts).Trim() : null;
        if (!string.IsNullOrWhiteSpace(promptFlag) && !string.IsNullOrWhiteSpace(positionalPrompt))
        {
            throw new ArgumentException("Specify either -p/--prompt or positional prompt text, not both.");
        }

        string? combinedPrompt = !string.IsNullOrWhiteSpace(promptFlag) ? promptFlag : positionalPrompt;
        if (!string.IsNullOrWhiteSpace(promptFile) && !string.IsNullOrWhiteSpace(combinedPrompt))
        {
            throw new ArgumentException("Specify either --prompt-file or inline prompt text, not both.");
        }
        if (readStdin && !string.IsNullOrWhiteSpace(combinedPrompt))
        {
            throw new ArgumentException("Specify either --stdin or inline prompt text, not both.");
        }
        if (readStdin && !string.IsNullOrWhiteSpace(promptFile) && !string.Equals(promptFile, "-", StringComparison.Ordinal))
        {
            throw new ArgumentException("Specify either --prompt-file <path> or --stdin, not both.");
        }

        if (!string.IsNullOrWhiteSpace(systemPrompt) && !string.IsNullOrWhiteSpace(systemPromptFile))
        {
            throw new ArgumentException("Specify either --system-prompt or --system-prompt-file, not both.");
        }
        if (noSystemPrompt && !string.IsNullOrEmpty(systemPrompt))
        {
            throw new ArgumentException("Specify either --no-system-prompt or a non-empty --system-prompt, not both.");
        }
        if (noSystemPrompt && !string.IsNullOrWhiteSpace(systemPromptFile))
        {
            throw new ArgumentException("Specify either --no-system-prompt or --system-prompt-file, not both.");
        }
        if (noTeam && (team || preferTeam))
        {
            throw new ArgumentException("--no-team cannot be combined with --team or --prefer-team.");
        }

        return new StudioHeadlessOptions(
            Headless: headless || jsonEvents || readOnly || autoApprove || readStdin || chatOnly || ephemeral || isolated || !string.IsNullOrWhiteSpace(sessionId) || !string.IsNullOrWhiteSpace(promptFile) || !string.IsNullOrWhiteSpace(combinedPrompt),
            Workspace: workspace,
            Prompt: combinedPrompt,
            PromptFile: promptFile,
            ReadStdin: readStdin,
            Endpoint: endpoint,
            Model: model,
            ApiKey: apiKey,
            Provider: provider,
            MaxTokens: maxTokens,
            Temperature: temperature,
            RepetitionPenalty: repetitionPenalty,
            EnableThinking: enableThinking,
            ReasoningEffort: reasoningEffort,
            SystemPrompt: systemPrompt,
            SystemPromptFile: systemPromptFile,
            NoSystemPrompt: noSystemPrompt,
            ChatOnly: chatOnly,
            NoRouter: noRouter,
            StrixEndpoint: strixEndpoint,
            Team: team,
            PreferTeam: preferTeam,
            NoTeam: noTeam,
            SessionId: sessionId,
            Ephemeral: ephemeral,
            NoMemory: noMemory,
            NoMcp: noMcp,
            Isolated: isolated,
            Stream: stream,
            ReadOnly: readOnly,
            AutoApprove: autoApprove,
            JsonEvents: jsonEvents,
            TimeoutSeconds: timeoutSeconds,
            MaxTurns: maxTurns,
            ShowHelp: showHelp);
    }

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? output = null,
        TextWriter? error = null,
        HttpClient? httpClient = null,
        TextReader? stdin = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        if (output is null)
        {
            try
            {
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch
            {
                // Ignore if redirected output stream rejects encoding change
            }
        }

        TextWriter stdOut = output ?? Console.Out;
        TextWriter stdErr = error ?? Console.Error;
        bool jsonRequested = HasFlag(args, "--json-events");
        StudioHeadlessEventWriter? earlyWriter = jsonRequested ? new StudioHeadlessEventWriter(stdOut) : null;

        StudioHeadlessOptions opts;
        try
        {
            opts = ParseOptions(args);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            EmitFailure(earlyWriter, stdErr, ex.Message, exitCode: 1);
            return 1;
        }

        if (opts.ShowHelp)
        {
            stdOut.WriteLine(GetHelpText());
            stdOut.Flush();
            return 0;
        }

        StudioHeadlessEventWriter? eventWriter = opts.JsonEvents
            ? (earlyWriter ?? new StudioHeadlessEventWriter(stdOut))
            : null;

        string prompt = NormalizePromptText(opts.Prompt);
        if (!string.IsNullOrWhiteSpace(opts.PromptFile))
        {
            if (string.Equals(opts.PromptFile, "-", StringComparison.Ordinal))
            {
                TextReader reader = stdin ?? Console.In;
                prompt = NormalizePromptText(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
            }
            else
            {
                try
                {
                    prompt = NormalizePromptText(await File.ReadAllTextAsync(opts.PromptFile, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    EmitFailure(eventWriter, stdErr, $"Failed to read --prompt-file '{opts.PromptFile}': {ex.Message}", exitCode: 1);
                    return 1;
                }
            }
        }
        else if (opts.ReadStdin)
        {
            TextReader reader = stdin ?? Console.In;
            prompt = NormalizePromptText(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
        }
        else if (string.IsNullOrWhiteSpace(prompt) && stdin != null)
        {
            // Only read stdin implicitly when caller explicitly injected a TextReader (unit tests).
            prompt = NormalizePromptText(await stdin.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
        }

        if (string.IsNullOrWhiteSpace(prompt))
        {
            EmitFailure(
                eventWriter,
                stdErr,
                "Missing headless prompt. Pass -p <prompt>, --prompt-file <path|->, or --stdin.",
                exitCode: 1);
            return 1;
        }

        string? resolvedSystemPrompt = opts.SystemPrompt;
        bool suppressDefaultSystemPrompt = opts.NoSystemPrompt;
        if (!string.IsNullOrWhiteSpace(opts.SystemPromptFile))
        {
            try
            {
                string fileSystemText = (await File.ReadAllTextAsync(opts.SystemPromptFile, cancellationToken).ConfigureAwait(false))
                    .TrimStart('\uFEFF');
                if (string.IsNullOrWhiteSpace(fileSystemText))
                {
                    suppressDefaultSystemPrompt = true;
                    resolvedSystemPrompt = null;
                }
                else
                {
                    resolvedSystemPrompt = fileSystemText;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                EmitFailure(eventWriter, stdErr, $"Failed to read --system-prompt-file '{opts.SystemPromptFile}': {ex.Message}", exitCode: 1);
                return 1;
            }
        }

        string workspaceRoot = Path.GetFullPath(
            string.IsNullOrWhiteSpace(opts.Workspace)
                ? Directory.GetCurrentDirectory()
                : opts.Workspace);

        if (!Directory.Exists(workspaceRoot))
        {
            EmitFailure(eventWriter, stdErr, $"Workspace directory does not exist: '{workspaceRoot}'.", exitCode: 1);
            return 1;
        }

        bool ownsHttpClient = httpClient is null;
        HttpClient client = httpClient ?? GlacierStudioHttpClientFactory.CreateClient(TimeSpan.FromSeconds(Math.Max(600, opts.TimeoutSeconds + 30)));
        HttpClient? ownedStrixClient = httpClient is null ? GlacierStudioHttpClientFactory.CreateClient(TimeSpan.FromMinutes(5)) : null;
        HttpClient strixClient = httpClient ?? ownedStrixClient!;

        GlacierStudioState? state = null;
        GlacierConsoleService? consoleService = null;
        GlacierDocTreePreviewService? docPreview = null;
        GlacierMcpManager? mcpManager = null;
        GlacierWorkspaceGraphService? graphService = null;
        GlacierAgentEngine? engine = null;

        try
        {
            var stateOptions = new StudioStateOptions(
                LoadPersistedSessions: false,
                LoadSingleSessionId: opts.SessionId,
                LoadPreferences: !opts.Isolated && !opts.Headless,
                IncludeWelcomeMessage: false,
                EnableRoutines: false,
                EnableMemory: !opts.NoMemory && !opts.Isolated && !opts.ChatOnly,
                EnableSkills: !opts.Isolated && !opts.ChatOnly,
                EnableDocPreview: !opts.Isolated && !opts.Headless,
                EnableGraphBootstrap: !opts.Isolated && !opts.ChatOnly);

            state = new GlacierStudioState(
                workspaceRoot,
                strixHttpClient: strixClient,
                options: stateOptions)
            {
                // Set headless flag BEFORE properties whose setters invoke SavePreferencesToDisk().
                HeadlessNonInteractive = true
            };
            state.EnforceReadOnlyMode = opts.ReadOnly;
            state.RequireDestructiveApproval = !opts.AutoApprove;
            state.MaxAgentTurns = opts.MaxTurns;
            state.IsAgentMode = !opts.ChatOnly;
            state.BypassIntentRouter = opts.NoRouter || opts.ChatOnly;
            state.PersistSessions = !opts.Ephemeral && (!opts.Isolated || !string.IsNullOrWhiteSpace(opts.SessionId));
            state.StreamResponses = opts.Stream;
            state.DisableLocalFallback = true;
            state.UseExplicitEndpointOnly = !string.IsNullOrWhiteSpace(opts.Endpoint);

            if (!string.IsNullOrWhiteSpace(opts.Provider) &&
                Enum.TryParse<ModelServerProvider>(opts.Provider, ignoreCase: true, out var parsedProvider))
            {
                state.SetProvider(parsedProvider);
            }
            if (!string.IsNullOrWhiteSpace(opts.Endpoint))
            {
                state.EndpointUrl = opts.Endpoint.Trim();
            }
            if (!string.IsNullOrWhiteSpace(opts.Model))
            {
                state.SelectedModel = opts.Model.Trim();
            }
            if (!string.IsNullOrWhiteSpace(opts.ApiKey))
            {
                state.ApiKey = opts.ApiKey.Trim();
            }
            if (opts.MaxTokens.HasValue)
            {
                state.MaxTokens = opts.MaxTokens.Value;
            }
            if (opts.Temperature.HasValue)
            {
                state.Temperature = opts.Temperature.Value;
            }
            if (opts.RepetitionPenalty.HasValue)
            {
                state.RepetitionPenalty = opts.RepetitionPenalty.Value;
            }
            if (opts.EnableThinking.HasValue)
            {
                state.EnableThinkingOverride = opts.EnableThinking.Value;
                state.EnableThinkingMode = opts.EnableThinking.Value;
            }
            if (!string.IsNullOrWhiteSpace(opts.ReasoningEffort))
            {
                state.ReasoningEffort = opts.ReasoningEffort;
            }

            if (suppressDefaultSystemPrompt)
            {
                state.SuppressDefaultSystemPrompt = true;
                state.CustomSystemPrompt = null;
            }
            else if (resolvedSystemPrompt != null)
            {
                state.CustomSystemPrompt = resolvedSystemPrompt;
            }

            if (!string.IsNullOrWhiteSpace(opts.StrixEndpoint))
            {
                state.StrixTeamEndpoint = opts.StrixEndpoint;
            }

            state.DisablePeerCompactorOffload = opts.NoTeam || opts.Isolated || opts.ChatOnly;

            if (opts.Team || opts.PreferTeam)
            {
                state.StrixTeamEnabled = true;
                state.AllowAutonomousTeamDispatch = true;
                state.PreferTeamDispatchMode = opts.PreferTeam;
                await state.RefreshStrixTeamAsync(probe: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                state.StrixTeamEnabled = false;
                state.AllowAutonomousTeamDispatch = false;
                state.PreferTeamDispatchMode = false;
                if (!state.DisablePeerCompactorOffload &&
                    (httpClient is null || !string.IsNullOrWhiteSpace(opts.StrixEndpoint)))
                {
                    await state.ProbePeerCompactorRosterAsync(
                        cancellationToken,
                        strixEndpointExplicitlyConfigured: !string.IsNullOrWhiteSpace(opts.StrixEndpoint)).ConfigureAwait(false);
                }
            }

            consoleService = new GlacierConsoleService(workspaceRoot);
            docPreview = new GlacierDocTreePreviewService(workspaceRoot, loadDefaultDocument: stateOptions.EnableDocPreview);
            mcpManager = new GlacierMcpManager(workspaceRoot, discoverServers: !opts.Isolated && !opts.NoMcp);
            graphService = new GlacierWorkspaceGraphService(
                workspaceRoot,
                new WorkspaceRagOptions
                {
                    EnableBackgroundBootstrap = stateOptions.EnableGraphBootstrap,
                    EnableNpuEmbeddings = stateOptions.EnableGraphBootstrap
                });
            var fileToolExecutor = new StudioFileToolExecutor(state, consoleService, docPreview, graphService);
            engine = new GlacierAgentEngine(
                client,
                state,
                consoleService,
                docPreview,
                mcpManager,
                graphService,
                launcherService: null,
                fileToolExecutor: fileToolExecutor,
                enableRoutineRunner: false);

            var session = state.ActiveSession;
            int initialMessageCount = session.Messages.Count;
            int processedLogs = consoleService.Logs.Count;
            int stepCounter = 0;
            bool emittedError = false;
            var logGate = new Lock();

            void DrainNewLogs()
            {
                if (eventWriter == null || consoleService == null)
                    return;

                var logs = consoleService.Logs;
                lock (logGate)
                {
                    if (processedLogs > logs.Count)
                    {
                        processedLogs = Math.Max(0, logs.Count - 1);
                    }

                    while (processedLogs < logs.Count)
                    {
                        var entry = logs[processedLogs++];
                        if (entry.IsError)
                            emittedError = true;

                        eventWriter.Write(new StudioHeadlessEvent
                        {
                            Event = "console_log",
                            Role = entry.Source,
                            Message = entry.Message,
                            Success = !entry.IsError,
                            SessionId = session.Id
                        });
                    }
                }
            }

            Action<string, string>? onToolCallStartedHandler = eventWriter != null
                ? (toolName, argumentsJson) =>
                {
                    eventWriter.Write(new StudioHeadlessEvent
                    {
                        Event = "tool_call",
                        Step = Interlocked.Increment(ref stepCounter),
                        Role = "AGENT",
                        Tool = toolName,
                        ToolArguments = argumentsJson,
                        Message = $"Tool Call: {toolName}",
                        SessionId = session.Id
                    });
                }
                : null;

            Action<AgentToolCallRecord>? onToolCallCompletedHandler = eventWriter != null
                ? record =>
                {
                    eventWriter.Write(new StudioHeadlessEvent
                    {
                        Event = "tool_result",
                        Step = Interlocked.Increment(ref stepCounter),
                        Tool = record.ToolName,
                        ToolArguments = record.ArgumentsJson,
                        Success = record.IsSuccess,
                        DurationMs = record.Duration.TotalMilliseconds,
                        Message = string.IsNullOrWhiteSpace(record.ResultOutput) ? record.ArgumentsJson : record.ResultOutput,
                        SessionId = session.Id
                    });
                }
                : null;

            Action? onLogAddedHandler = eventWriter != null ? DrainNewLogs : null;
            if (onLogAddedHandler != null)
            {
                consoleService.OnLogAdded += onLogAddedHandler;
            }
            if (onToolCallStartedHandler != null)
            {
                engine.OnToolCallStarted += onToolCallStartedHandler;
            }
            if (onToolCallCompletedHandler != null)
            {
                engine.OnToolCallCompleted += onToolCallCompletedHandler;
            }

            eventWriter?.Write(new StudioHeadlessEvent
            {
                Event = "run_started",
                SessionId = session.Id,
                WorkspaceRoot = workspaceRoot,
                Model = state.SelectedModel,
                ReadOnly = opts.ReadOnly,
                AutoApprove = opts.AutoApprove,
                Message = "Headless session started."
            });

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(opts.TimeoutSeconds));
            using var cancelReg = timeoutCts.Token.Register(() => engine.CancelCurrentExecution());

            var runSw = Stopwatch.StartNew();
            try
            {
                await engine.ProcessUserMessageAsync(prompt, isScheduled: false)
                    .WaitAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                engine.CancelCurrentExecution();
                DrainNewLogs();
                string timeoutMsg = $"Headless execution timed out after {opts.TimeoutSeconds}s.";
                EmitFailure(eventWriter, stdErr, timeoutMsg, exitCode: 124, sessionId: session.Id);
                return 124;
            }
            catch (OperationCanceledException)
            {
                engine.CancelCurrentExecution();
                DrainNewLogs();
                const string cancelledMsg = "Headless execution was cancelled.";
                EmitFailure(eventWriter, stdErr, cancelledMsg, exitCode: 1, sessionId: session.Id);
                return 1;
            }
            finally
            {
                runSw.Stop();
                if (onLogAddedHandler != null)
                {
                    consoleService.OnLogAdded -= onLogAddedHandler;
                }
                if (onToolCallStartedHandler != null)
                {
                    engine.OnToolCallStarted -= onToolCallStartedHandler;
                }
                if (onToolCallCompletedHandler != null)
                {
                    engine.OnToolCallCompleted -= onToolCallCompletedHandler;
                }
            }

            DrainNewLogs();

            string finalAssistantText = "";
            bool assistantFailed = false;
            int totalPromptTokens = 0;
            int totalCompletionTokens = 0;
            int totalTokensSum = 0;
            int totalCachedTokens = 0;
            int turnsUsed = 0;
            int toolCallCount = 0;
            string? lastFinishReason = null;
            string? lastStrixMember = null;
            string? lastThinkingContent = null;
            double? lastAssistantTokensPerSec = null;

            var messages = session.Messages;
            for (int i = initialMessageCount; i < messages.Count; i++)
            {
                var msg = messages[i];
                if (msg.ToolCalls is { Count: > 0 })
                {
                    toolCallCount += msg.ToolCalls.Count;
                }

                if (string.Equals(msg.Role, "assistant", StringComparison.OrdinalIgnoreCase))
                {
                    turnsUsed++;
                    string safeContent = StudioMemoryService.RedactSecrets(msg.Content ?? "", out _);
                    string? safeThinking = msg.ThinkingContent is null
                        ? null
                        : StudioMemoryService.RedactSecrets(msg.ThinkingContent, out _);
                    finalAssistantText = safeContent;
                    if (msg.IsError || msg.IsCancelled)
                    {
                        assistantFailed = true;
                        emittedError = true;
                    }

                    int msgTotalTokens = msg.PromptTokens + msg.CompletionTokens;
                    totalPromptTokens += msg.PromptTokens;
                    totalCompletionTokens += msg.CompletionTokens;
                    totalTokensSum += msgTotalTokens;
                    totalCachedTokens += msg.CachedTokens;

                    if (!string.IsNullOrWhiteSpace(msg.FinishReason))
                        lastFinishReason = msg.FinishReason;
                    if (!string.IsNullOrWhiteSpace(msg.StrixMember))
                        lastStrixMember = msg.StrixMember;
                    if (safeThinking != null)
                        lastThinkingContent = safeThinking;

                    double? msgElapsedMs = msg.DurationSeconds.HasValue ? msg.DurationSeconds.Value * 1000.0 : null;
                    double? msgTokPerSec = msg.TokensPerSecond ?? msg.ApiTokensPerSecond;
                    if (msgTokPerSec.HasValue)
                        lastAssistantTokensPerSec = msgTokPerSec;

                    bool? msgTruncated = msg.FinishReason != null
                        ? string.Equals(msg.FinishReason, "length", StringComparison.OrdinalIgnoreCase)
                        : null;

                    eventWriter?.Write(new StudioHeadlessEvent
                    {
                        Event = "assistant_message",
                        Role = msg.Role,
                        Model = msg.ModelUsed ?? state.SelectedModel,
                        Message = safeContent,
                        ThinkingContent = safeThinking,
                        PromptTokens = msg.PromptTokens,
                        CompletionTokens = msg.CompletionTokens,
                        TotalTokens = msgTotalTokens,
                        CachedTokens = msg.CachedTokens > 0 ? msg.CachedTokens : null,
                        FinishReason = msg.FinishReason,
                        Truncated = msgTruncated,
                        ElapsedMs = msgElapsedMs,
                        TokensPerSecond = msgTokPerSec,
                        StrixMember = msg.StrixMember,
                        Success = !msg.IsError && !msg.IsCancelled,
                        SessionId = session.Id
                    });
                }
            }

            bool runFailed = assistantFailed ||
                             state.ExecutionStatus == AgentExecutionStatus.Error ||
                             state.ExecutionStatus == AgentExecutionStatus.Cancelled;
            if (runFailed && !emittedError)
            {
                string errText = string.IsNullOrWhiteSpace(finalAssistantText) ? state.StatusText : finalAssistantText;
                eventWriter?.Write(new StudioHeadlessEvent
                {
                    Event = "error",
                    Message = errText,
                    Success = false,
                    SessionId = session.Id
                });
            }

            int exitCode = runFailed ? 1 : 0;
            if (eventWriter != null)
            {
                double runElapsedMs = runSw.Elapsed.TotalMilliseconds;
                double runElapsedSec = runSw.Elapsed.TotalSeconds;
                double? effectiveTokPerSec = totalCompletionTokens > 0 && runElapsedSec > 0
                    ? totalCompletionTokens / runElapsedSec
                    : lastAssistantTokensPerSec;
                bool? runTruncated = lastFinishReason != null
                    ? string.Equals(lastFinishReason, "length", StringComparison.OrdinalIgnoreCase)
                    : null;

                eventWriter.Write(new StudioHeadlessEvent
                {
                    Event = "run_complete",
                    Success = !runFailed,
                    ExitCode = exitCode,
                    SessionId = session.Id,
                    WorkspaceRoot = workspaceRoot,
                    Model = state.SelectedModel,
                    ReadOnly = opts.ReadOnly,
                    AutoApprove = opts.AutoApprove,
                    Message = string.IsNullOrWhiteSpace(finalAssistantText) ? state.StatusText : finalAssistantText,
                    ThinkingContent = lastThinkingContent,
                    PromptTokens = totalPromptTokens,
                    CompletionTokens = totalCompletionTokens,
                    TotalTokens = totalTokensSum,
                    CachedTokens = totalCachedTokens > 0 ? totalCachedTokens : null,
                    FinishReason = lastFinishReason,
                    Truncated = runTruncated,
                    ElapsedMs = runElapsedMs,
                    TokensPerSecond = effectiveTokPerSec,
                    StrixMember = lastStrixMember,
                    TurnsUsed = turnsUsed,
                    ToolCallCount = toolCallCount
                });
            }
            else if (runFailed)
            {
                stdErr.WriteLine(string.IsNullOrWhiteSpace(finalAssistantText) ? state.StatusText : finalAssistantText);
                stdErr.Flush();
            }
            else
            {
                stdOut.WriteLine(finalAssistantText);
                stdOut.Flush();
            }

            return exitCode;
        }
        catch (Exception ex)
        {
            EmitFailure(eventWriter, stdErr, ex.Message, exitCode: 1);
            return 1;
        }
        finally
        {
            engine?.Dispose();
            graphService?.Dispose();
            (mcpManager as IDisposable)?.Dispose();
            consoleService?.Dispose();
            state?.Dispose();
            ownedStrixClient?.Dispose();
            if (ownsHttpClient)
            {
                client.Dispose();
            }
        }
    }

    private static void EmitFailure(
        StudioHeadlessEventWriter? eventWriter,
        TextWriter stdErr,
        string message,
        int exitCode,
        string? sessionId = null)
    {
        string safeMessage = StudioMemoryService.RedactSecrets(message, out _);
        if (eventWriter != null)
        {
            eventWriter.Write(new StudioHeadlessEvent
            {
                Event = "error",
                Success = false,
                SessionId = sessionId,
                Message = safeMessage
            });
            eventWriter.Write(new StudioHeadlessEvent
            {
                Event = "run_complete",
                Success = false,
                ExitCode = exitCode,
                SessionId = sessionId,
                Message = safeMessage
            });
        }
        else
        {
            stdErr.WriteLine($"Error: {safeMessage}");
            stdErr.Flush();
        }
    }

    private static string NormalizePromptText(string? raw)
        => string.IsNullOrEmpty(raw) ? "" : raw.Trim().TrimStart('\uFEFF').Trim();

    private static bool HasFlag(string[] args, string flagName)
    {
        foreach (string arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg)) continue;
            string token = arg.Split('=', 2)[0];
            if (token.Equals(flagName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool TrySplitEqualsFlag(string arg, out string flag, out string value)
    {
        int eq = arg.IndexOf('=');
        if (eq > 0 && arg.StartsWith('-'))
        {
            flag = arg[..eq].ToLowerInvariant();
            value = arg[(eq + 1)..];
            return true;
        }
        flag = "";
        value = "";
        return false;
    }

    private static string TakeValue(string[] args, ref int index, string flag)
    {
        if (index + 1 >= args.Length)
            throw new ArgumentException($"Option '{flag}' requires a value.");
        return args[++index];
    }

    private static string RequireNonEmpty(string flag, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"Option '{flag}' cannot be empty.");
        return value;
    }

    private static int ParsePositiveInt(string flag, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 1)
            throw new ArgumentException($"Option '{flag}' requires a positive integer, got '{value}'.");
        return parsed;
    }

    private static int ParseIntRange(string flag, string value, int min, int max)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
            throw new ArgumentException($"Option '{flag}' requires an integer in [{min}, {max}], got '{value}'.");
        return parsed;
    }

    private static float ParseNonNegativeFloat(string flag, string value)
    {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || !float.IsFinite(parsed) || parsed < 0f)
            throw new ArgumentException($"Option '{flag}' requires a finite non-negative float, got '{value}'.");
        return parsed;
    }

    private static float ParsePositiveFloat(string flag, string value)
    {
        if (!float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) || !float.IsFinite(parsed) || parsed <= 0f)
            throw new ArgumentException($"Option '{flag}' requires a finite positive float, got '{value}'.");
        return parsed;
    }

    private static string ValidateReasoningEffort(string flag, string value)
    {
        string norm = value.Trim().ToLowerInvariant();
        if (norm is not ("off" or "low" or "medium" or "high" or "xhigh" or "draft" or "none"))
            throw new ArgumentException($"Option '{flag}' must be one of: off, low, medium, high, xhigh, draft (got '{value}').");
        return norm;
    }

    private static string ValidateSessionId(string flag, string value)
    {
        string trimmed = value.Trim();
        if (!GlacierStudioState.IsValidSessionId(trimmed))
            throw new ArgumentException($"Option '{flag}' must match [a-zA-Z0-9_-]{{1,64}}, got '{value}'.");
        return trimmed;
    }

    private static bool ParseBool(string flag, string value)
    {
        if (bool.TryParse(value, out bool parsed))
            return parsed;
        if (value == "1") return true;
        if (value == "0") return false;
        throw new ArgumentException($"Option '{flag}' expects true/false, got '{value}'.");
    }

    private static string ValidateEndpoint(string flag, string value)
    {
        string trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Option '{flag}' must be an absolute http/https URL, got '{value}'.");
        }
        return trimmed;
    }

    private static string ValidateProvider(string flag, string value)
    {
        string trimmed = value.Trim();
        if (!Enum.TryParse<ModelServerProvider>(trimmed, ignoreCase: true, out var parsed))
        {
            throw new ArgumentException($"Unknown provider '{value}' for '{flag}'.");
        }
        return parsed.ToString();
    }
}
