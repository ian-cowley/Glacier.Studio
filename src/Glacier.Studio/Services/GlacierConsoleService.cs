using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Glacier.Studio.Services;

public class GlacierConsoleService : IDisposable
{
    public const int MaxCommandOutputChars = 512 * 1024;
    public const int MaxLogMessageChars = 16 * 1024;
    public static readonly TimeSpan DefaultAgentCommandTimeout = TimeSpan.FromSeconds(120);
    private static readonly string[] DisallowedAgentShellConstructs =
    [
        "$(", "`", "Invoke-Expression", "Invoke-Command", "Start-Process", "&", "||", ";", "|", ">", "<", "\r", "\n", "\0"
    ];

    private static readonly Regex DisallowedAgentCmdletRegex = new(
        @"\b(iex|icm|saps|Start-Job|sajb|Invoke-Item|ii|New-Service|Register-ScheduledTask|New-Item|Set-Content|Add-Content|Remove-Item|Move-Item|Copy-Item|Set-Item|Invoke-WebRequest|Invoke-RestMethod|iwr|irm|curl|wget|python3?|node|perl|ruby|rm|del|erase|ri|ni|sc|ac)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedGitReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "show", "branch", "rev-parse", "tag", "describe"
    };

    private static readonly HashSet<string> AllowedGitBranchReadOnlyFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "-l", "--list", "--show-current", "-a", "--all", "-r", "--remotes", "-v", "-vv", "--verbose",
        "--merged", "--no-merged", "--contains", "--points-at"
    };

    private static readonly string[] DisallowedGitArgPrefixes =
    [
        "-c", "--config-env", "--ext-diff", "--exec", "--output", "-O",
        "--no-index", "--git-dir", "--work-tree", "--pager", "--upload-pack", "--receive-pack", "--textconv"
    ];

    private static readonly HashSet<string> AllowedDotnetReadOnlyArgs = new(StringComparer.OrdinalIgnoreCase)
    {
        "--version", "--info", "--list-sdks", "--list-runtimes"
    };

    private static readonly HashSet<string> AllowedStandaloneReadOnlyExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "pwd", "whoami", "hostname"
    };

    /// <summary>
    /// Strict executable + verb allowlist for read-only / scheduled execution.
    /// Returns structured executable + ArgumentList tokens (never invokes a shell interpreter).
    /// </summary>
    public static bool TryParseReadOnlyAllowlistedCommand(
        string command,
        out string executable,
        out string[] arguments,
        out string rejectReason)
    {
        executable = "";
        arguments = [];
        rejectReason = "";

        if (string.IsNullOrWhiteSpace(command))
        {
            rejectReason = "Command cannot be empty.";
            return false;
        }

        if (command.IndexOfAny(['&', '|', ';', '>', '<', '`', '$', '\r', '\n', '\0']) >= 0)
        {
            rejectReason = "Shell metacharacters and chaining are not permitted in read-only/scheduled mode.";
            return false;
        }

        string[] tokens = TokenizeSimpleArgs(command);
        if (tokens.Length == 0)
        {
            rejectReason = "Command cannot be empty.";
            return false;
        }

        string exe = tokens[0];
        if (exe.Contains('/') || exe.Contains('\\') || exe.Contains(".."))
        {
            rejectReason = $"Explicit executable path '{exe}' is not permitted in read-only/scheduled mode.";
            return false;
        }

        if (AllowedStandaloneReadOnlyExes.Contains(exe) && tokens.Length == 1)
        {
            executable = exe;
            arguments = [];
            return true;
        }

        if (exe.Equals("git", StringComparison.OrdinalIgnoreCase) && tokens.Length >= 2)
        {
            string verb = tokens[1];
            if (AllowedGitReadOnlyVerbs.Contains(verb))
            {
                bool isListingOnlyVerb = verb.Equals("branch", StringComparison.OrdinalIgnoreCase) ||
                                         verb.Equals("tag", StringComparison.OrdinalIgnoreCase);

                // Reject git options that execute arbitrary external commands/pagers/hooks or escape workspace
                foreach (string arg in tokens.Skip(2))
                {
                    if (isListingOnlyVerb && !AllowedGitBranchReadOnlyFlags.Contains(arg))
                    {
                        rejectReason = $"Git '{verb}' argument '{arg}' is not permitted in read-only/scheduled mode (listing flags only).";
                        return false;
                    }

                    foreach (string prefix in DisallowedGitArgPrefixes)
                    {
                        StringComparison cmp = prefix.Length == 2 ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                        if (arg.StartsWith(prefix, cmp))
                        {
                            rejectReason = $"Disallowed git argument '{arg}' in read-only/scheduled mode.";
                            return false;
                        }
                    }
                }
                executable = "git";
                arguments = ["--no-pager", .. tokens.Skip(1)];
                return true;
            }
            rejectReason = $"Git subcommand '{verb}' is not on the read-only allowlist.";
            return false;
        }

        if (exe.Equals("dotnet", StringComparison.OrdinalIgnoreCase) && tokens.Length == 2 &&
            AllowedDotnetReadOnlyArgs.Contains(tokens[1]))
        {
            executable = "dotnet";
            arguments = [tokens[1]];
            return true;
        }

        rejectReason = $"Command '{exe}' is not on the read-only/scheduled allowlist (allowed: git status/diff/log/show/branch/rev-parse/tag/describe, dotnet --version/--info/--list-sdks/--list-runtimes, pwd, whoami, hostname).";
        return false;
    }

    private static string[] TokenizeSimpleArgs(string command)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';

        foreach (char c in command.Trim())
        {
            if (inQuotes)
            {
                if (c == quoteChar)
                    inQuotes = false;
                else
                    current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    result.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            result.Add(current.ToString());

        return inQuotes ? [] : result.ToArray();
    }

    private static readonly Regex DisallowedAgentEncodedFlagRegex = new(
        @"(?:^|\s)--?(?:e|ec|en(?:c(?:o(?:d(?:e(?:d(?:c(?:o(?:m(?:m(?:a(?:nd?)?)?)?)?)?)?)?)?)?)?)?)(?=\s|$|:|=)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DisallowedAgentNestedShellRegex = new(
        @"(?:^|[\s""'/\\])(powershell(?:\.exe)?|pwsh(?:\.exe)?|cmd(?:\.exe)?|sh|bash|zsh|wsl(?:\.exe)?)(?=$|[\s""'])",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool ContainsDisallowedAgentShellConstruct(string command, out string reason)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            reason = "Command cannot be empty.";
            return true;
        }

        foreach (string token in DisallowedAgentShellConstructs)
        {
            if (command.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Command rejected: disallowed shell metacharacter or substitution '{token}' detected. Use search_workspace or read_file (with start_line/end_line) instead of shell search/pipe/redirection commands.";
                return true;
            }
        }

        Match cmdletMatch = DisallowedAgentCmdletRegex.Match(command);
        if (cmdletMatch.Success)
        {
            reason = $"Command rejected: disallowed '{cmdletMatch.Value}' invocation detected.";
            return true;
        }

        if (DisallowedAgentEncodedFlagRegex.IsMatch(command))
        {
            reason = "Command rejected: disallowed encoded command flag detected.";
            return true;
        }

        Match shellMatch = DisallowedAgentNestedShellRegex.Match(command);
        if (shellMatch.Success)
        {
            reason = $"Command rejected: nested shell invocation '{shellMatch.Groups[1].Value}' detected.";
            return true;
        }

        reason = "";
        return false;
    }
    private readonly List<ConsoleLogEntry> _logs = new();
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<long, Process> _activeProcesses = new();
    private long _nextProcessToken;
    private string _workspaceRoot;
    private string _currentWorkingDirectory;
    private readonly string _shellExecutable;
    private volatile bool _disposed;

    public string CurrentWorkingDirectory
    {
        get { lock (_lock) return _currentWorkingDirectory; }
        private set { lock (_lock) _currentWorkingDirectory = value; }
    }

    public IReadOnlyList<ConsoleLogEntry> Logs
    {
        get
        {
            lock (_lock)
            {
                return _logs.ToArray();
            }
        }
    }

    public event Action? OnLogAdded;

    public GlacierConsoleService(string? workspaceRoot = null)
    {
        _workspaceRoot = !string.IsNullOrEmpty(workspaceRoot) && Directory.Exists(workspaceRoot)
            ? Path.GetFullPath(workspaceRoot)
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

        _currentWorkingDirectory = _workspaceRoot;
        _shellExecutable = ResolveShellExecutable();

        AddLog("SYSTEM", "Glacier Studio Console Initialized. Ready for User & Agent commands.");
        AddLog("SYSTEM", $"Workspace Root: {_workspaceRoot}");
        AddLog("SYSTEM", $"Active Shell: {_shellExecutable} (CWD: {CurrentWorkingDirectory})");
    }

    public void SetWorkspaceRoot(string newWorkspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(newWorkspaceRoot) || !Directory.Exists(newWorkspaceRoot))
            return;
        string normalized = Path.GetFullPath(newWorkspaceRoot);
        lock (_lock)
        {
            _workspaceRoot = normalized;
            _currentWorkingDirectory = normalized;
        }
    }

    public bool SetWorkingDirectory(string targetDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir)) return false;
        string normalized;
        try
        {
            normalized = Path.GetFullPath(targetDir.Trim().Trim('"', '\''));
        }
        catch
        {
            return false;
        }
        if (!Directory.Exists(normalized)) return false;

        CurrentWorkingDirectory = normalized;
        AddLog("SYSTEM", $"Directory changed to: {normalized}");
        return true;
    }

    private bool IsInsideWorkspaceRoot(string targetDir)
    {
        string rootFull;
        lock (_lock)
        {
            rootFull = Path.GetFullPath(_workspaceRoot);
        }
        string rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        string normalized = Path.GetFullPath(targetDir);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(normalized, rootFull, cmp) || normalized.StartsWith(rootPrefix, cmp);
    }

    public static string ResolveShellExecutable()
    {
        try
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            if (OperatingSystem.IsWindows())
            {
                foreach (var p in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(p.Trim(), "pwsh.exe");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pwshStandard = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
                if (File.Exists(pwshStandard))
                {
                    return pwshStandard;
                }
            }
            else
            {
                foreach (var p in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(p.Trim(), "pwsh");
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                if (File.Exists("/bin/bash")) return "/bin/bash";
                if (File.Exists("/usr/bin/bash")) return "/usr/bin/bash";
                return "/bin/sh";
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierConsoleService] Shell resolution failed: {ex.Message}");
        }

        return OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";
    }

    internal static (string[] Args, bool IsPowerShell) BuildShellInvocation(string shellExecutable, string command)
    {
        string exeName = Path.GetFileName(shellExecutable);
        bool isPowerShell = exeName.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                            exeName.Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase) ||
                            exeName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                            exeName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase);

        if (isPowerShell)
        {
            string scriptWithUtf8 = $"$ProgressPreference = 'SilentlyContinue'; {command}";
            string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(scriptWithUtf8));
            return (["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encodedCommand], true);
        }

        return (["-c", command], false);
    }

    public void AddLog(string source, string message, bool isError = false, string? command = null)
    {
        string safeMessage = message.Length > MaxLogMessageChars
            ? message[..MaxLogMessageChars] + "...[truncated]"
            : message;

        lock (_lock)
        {
            if (_logs.Count > 1000)
            {
                _logs.RemoveRange(0, 100);
            }

            _logs.Add(new ConsoleLogEntry
            {
                Source = source,
                Message = safeMessage,
                IsError = isError,
                Command = command
            });
        }

        try
        {
            OnLogAdded?.Invoke();
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierConsoleService] OnLogAdded subscriber threw: {ex.Message}");
        }
    }

    public void ClearLogs()
    {
        lock (_lock)
        {
            _logs.Clear();
        }
        AddLog("SYSTEM", "Console cleared.");
    }

    public async Task<(int ExitCode, string Output)> ExecuteCommandAsync(
        string command, 
        string source = "USER", 
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null,
        bool readOnlyAllowlistOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        bool isAgentSource = string.Equals(source, "AGENT", StringComparison.OrdinalIgnoreCase);
        if ((isAgentSource || readOnlyAllowlistOnly) &&
            StudioFileToolExecutor.ContainsSensitiveSecretTarget(command, out string secretReason))
        {
            AddLog("SYSTEM", $"Blocked sensitive credential command: {secretReason}", isError: true);
            return (1, $"Error: {secretReason}");
        }

        string? directExe = null;
        string[]? directArgs = null;
        if (readOnlyAllowlistOnly)
        {
            if (!TryParseReadOnlyAllowlistedCommand(command, out string allowExe, out string[] allowArgs, out string allowReject))
            {
                AddLog("SYSTEM", $"Blocked non-allowlisted read-only command: {allowReject}", isError: true);
                return (1, $"Error: {allowReject}");
            }
            directExe = allowExe;
            directArgs = allowArgs;
        }
        else if (isAgentSource && ContainsDisallowedAgentShellConstruct(command, out string rejectReason))
        {
            AddLog("SYSTEM", $"Blocked unsafe AGENT command: {rejectReason}", isError: true);
            return (1, $"Error: {rejectReason}");
        }

        AddLog(source, $"$ {command}", false, command);

        string trimmed = command.Trim();

        // 1. Interactive working directory tracking across pure 'cd' / 'Set-Location' (skip chained shell lines for USER)
        bool isCd = trimmed.StartsWith("cd", StringComparison.OrdinalIgnoreCase);
        bool isSetLocation = trimmed.StartsWith("Set-Location", StringComparison.OrdinalIgnoreCase);
        bool hasChaining = trimmed.Contains("&&", StringComparison.Ordinal) ||
                           trimmed.Contains("||", StringComparison.Ordinal) ||
                           trimmed.Contains(';') ||
                           trimmed.Contains('|');

        if (!hasChaining &&
            ((isCd && (trimmed.Length == 2 || char.IsWhiteSpace(trimmed[2]) || trimmed[2] == '.' || trimmed[2] == '\\' || trimmed[2] == '/')) ||
             (isSetLocation && (trimmed.Length == 12 || char.IsWhiteSpace(trimmed[12])))))
        {
            string arg = isCd ? trimmed[2..].Trim() : trimmed[12..].Trim();
            string targetDir;
            string currentCwd = CurrentWorkingDirectory;

            if (string.IsNullOrWhiteSpace(arg) || arg == "~")
            {
                targetDir = isAgentSource
                    ? _workspaceRoot
                    : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            else
            {
                arg = arg.Trim('"', '\'');
                targetDir = Path.IsPathRooted(arg)
                    ? Path.GetFullPath(arg)
                    : Path.GetFullPath(Path.Combine(currentCwd, arg));
            }

            if (isAgentSource && !IsInsideWorkspaceRoot(targetDir))
            {
                string err = $"Error: AGENT cannot change directory outside workspace root ('{targetDir}').";
                AddLog("SYSTEM", err, isError: true);
                return (1, err + Environment.NewLine);
            }

            if (Directory.Exists(targetDir))
            {
                SetWorkingDirectory(targetDir);
                return (0, $"Directory changed to: {CurrentWorkingDirectory}" + Environment.NewLine);
            }
            else
            {
                string err = $"Cannot find path '{targetDir}' because it does not exist.";
                AddLog("SYSTEM", err, isError: true);
                return (1, err + Environment.NewLine);
            }
        }

        // 2. Child process execution
        var outputBuilder = new StringBuilder();
        var outputLock = new object();
        bool outputTruncated = false;
        int exitCode = -1;
        long procToken = Interlocked.Increment(ref _nextProcessToken);

        void AppendCappedOutput(string line)
        {
            lock (outputLock)
            {
                if (outputTruncated) return;
                if (outputBuilder.Length + line.Length + 2 > MaxCommandOutputChars)
                {
                    int remaining = Math.Max(0, MaxCommandOutputChars - outputBuilder.Length);
                    if (remaining > 0)
                    {
                        outputBuilder.Append(line.AsSpan(0, Math.Min(remaining, line.Length)));
                    }
                    outputBuilder.AppendLine();
                    outputBuilder.AppendLine($"...[output truncated at {MaxCommandOutputChars / 1024} KB]...");
                    outputTruncated = true;
                    return;
                }
                outputBuilder.AppendLine(line);
            }
        }

        TimeSpan? effectiveTimeout = timeout ?? (isAgentSource ? DefaultAgentCommandTimeout : null);
        using var timeoutCts = effectiveTimeout.HasValue ? new CancellationTokenSource(effectiveTimeout.Value) : null;
        using var linkedCts = timeoutCts != null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            string currentCwd;
            string wsRoot;
            lock (_lock)
            {
                currentCwd = _currentWorkingDirectory;
                wsRoot = _workspaceRoot;
            }
            string workingDir = Directory.Exists(currentCwd) ? currentCwd : wsRoot;
            string targetFileName;
            string[] shellArgs;
            if (directExe != null && directArgs != null)
            {
                targetFileName = directExe;
                shellArgs = directArgs;
            }
            else
            {
                targetFileName = _shellExecutable;
                (shellArgs, _) = BuildShellInvocation(_shellExecutable, command);
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetFileName,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in shellArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            if (isAgentSource)
            {
                GlacierMcpClient.ScrubSensitiveEnvironmentVariables(psi);
            }

            using var process = new Process { StartInfo = psi };
            var stdoutDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var stderrDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data == null)
                {
                    stdoutDone.TrySetResult();
                    return;
                }
                AppendCappedOutput(e.Data);
                AddLog(source, e.Data, isError: false);
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null)
                {
                    stderrDone.TrySetResult();
                    return;
                }
                AppendCappedOutput(e.Data);
                AddLog(source, e.Data, isError: true);
            };

            process.Start();
            _activeProcesses[procToken] = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var registration = linkedCts.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        bool isTimedOut = timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested;
                        AddLog("SYSTEM", isTimedOut
                            ? $"Command timed out after {(int)Math.Ceiling(effectiveTimeout!.Value.TotalSeconds)}s: {command}"
                            : $"Command cancelled by user: {command}", isError: true);
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"[GlacierConsoleService] Failed killing cancelled process '{command}': {ex.Message}");
                }
            });

            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(stdoutDone.Task, stderrDone.Task)
                    .WaitAsync(TimeSpan.FromSeconds(2), linkedCts.Token)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Best-effort pipe drain completed timeout
            }
            exitCode = process.ExitCode;

            AddLog("SYSTEM", $"[Process exited with code {exitCode}]", isError: exitCode != 0);
        }
        catch (OperationCanceledException)
        {
            bool isTimedOut = timeoutCts is { IsCancellationRequested: true } && !cancellationToken.IsCancellationRequested;
            if (isTimedOut)
            {
                int timeoutSec = (int)Math.Ceiling(effectiveTimeout!.Value.TotalSeconds);
                string timeoutNote = $"[Command timed out after {timeoutSec}s and its process tree was terminated. Check for deadlocks, hung tests, or interactive prompts; for dotnet test, use --blame-hang-timeout 15s.]";
                AddLog("SYSTEM", timeoutNote, isError: true);
                string partial;
                lock (outputLock)
                {
                    partial = outputBuilder.ToString().TrimEnd();
                }
                string timedOutOutput = string.IsNullOrEmpty(partial) ? timeoutNote : $"{partial}\n{timeoutNote}";
                return (-1, timedOutOutput);
            }

            AddLog("SYSTEM", $"Command '{command}' execution aborted.", isError: true);
            return (-1, "Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            string err = $"Failed to execute '{command}': {ex.Message}";
            AppendCappedOutput(err);
            AddLog("SYSTEM", err, isError: true);
            return (-1, err);
        }
        finally
        {
            _activeProcesses.TryRemove(procToken, out _);
        }

        lock (outputLock)
        {
            return (exitCode, outputBuilder.ToString());
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var kvp in _activeProcesses)
        {
            if (_activeProcesses.TryRemove(kvp.Key, out var proc))
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    Trace.TraceWarning($"[GlacierConsoleService] Failed terminating active process on Dispose: {ex.Message}");
                }
            }
        }
    }
}

