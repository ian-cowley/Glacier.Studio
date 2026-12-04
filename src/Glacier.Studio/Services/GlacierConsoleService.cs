using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Glacier.Studio.Services;

public class GlacierConsoleService
{
    private static readonly string[] DisallowedAgentShellConstructs =
    [
        "$(", "`", "Invoke-Expression", "Invoke-Command", "Start-Process", "&", "||", ";", "|", ">", "<", "\r", "\n", "\0"
    ];

    private static readonly Regex DisallowedAgentCmdletRegex = new(
        @"\b(iex|icm|saps|Start-Job|sajb|Invoke-Item|ii|New-Service|Register-ScheduledTask)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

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
                reason = $"Command rejected: disallowed shell metacharacter or substitution '{token}' detected.";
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
    private readonly string _workspaceRoot;
    private readonly string _shellExecutable;

    public string CurrentWorkingDirectory { get; private set; }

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
            ? workspaceRoot
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

        CurrentWorkingDirectory = _workspaceRoot;
        _shellExecutable = ResolveShellExecutable();

        AddLog("SYSTEM", "Glacier Antigravity 2 Studio Console Initialized. Ready for User & Agent commands.");
        AddLog("SYSTEM", $"Workspace Root: {_workspaceRoot}");
        AddLog("SYSTEM", $"Active Shell: {_shellExecutable} (CWD: {CurrentWorkingDirectory})");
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
        AddLog("SYSTEM", $"Directory changed to: {CurrentWorkingDirectory}");
        return true;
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
                        return "pwsh.exe";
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
        lock (_lock)
        {
            if (_logs.Count > 1000)
            {
                _logs.RemoveRange(0, 100);
            }

            _logs.Add(new ConsoleLogEntry
            {
                Source = source,
                Message = message,
                IsError = isError,
                Command = command
            });
        }

        OnLogAdded?.Invoke();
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
        CancellationToken cancellationToken = default)
    {
        bool isAgentSource = string.Equals(source, "AGENT", StringComparison.OrdinalIgnoreCase);
        if (isAgentSource && ContainsDisallowedAgentShellConstruct(command, out string rejectReason))
        {
            AddLog("SYSTEM", $"Blocked unsafe AGENT command: {rejectReason}", isError: true);
            return (1, $"Error: {rejectReason}");
        }

        AddLog(source, $"$ {command}", false, command);

        string trimmed = command.Trim();

        // 1. Interactive working directory tracking across 'cd' / 'Set-Location'
        bool isCd = trimmed.StartsWith("cd", StringComparison.OrdinalIgnoreCase);
        bool isSetLocation = trimmed.StartsWith("Set-Location", StringComparison.OrdinalIgnoreCase);

        if ((isCd && (trimmed.Length == 2 || char.IsWhiteSpace(trimmed[2]) || trimmed[2] == '.' || trimmed[2] == '\\' || trimmed[2] == '/')) ||
            (isSetLocation && (trimmed.Length == 12 || char.IsWhiteSpace(trimmed[12]))))
        {
            string arg = isCd ? trimmed[2..].Trim() : trimmed[12..].Trim();
            string targetDir;

            if (string.IsNullOrWhiteSpace(arg) || arg == "~")
            {
                targetDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            else
            {
                arg = arg.Trim('"', '\'');
                targetDir = Path.IsPathRooted(arg)
                    ? Path.GetFullPath(arg)
                    : Path.GetFullPath(Path.Combine(CurrentWorkingDirectory, arg));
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
        int exitCode = -1;

        try
        {
            string workingDir = Directory.Exists(CurrentWorkingDirectory) ? CurrentWorkingDirectory : _workspaceRoot;
            var (shellArgs, _) = BuildShellInvocation(_shellExecutable, command);

            var psi = new ProcessStartInfo
            {
                FileName = _shellExecutable,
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

            process.OutputDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (outputLock)
                    {
                        outputBuilder.AppendLine(e.Data);
                    }
                    AddLog(source, e.Data, isError: false);
                }
            };

            process.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (outputLock)
                    {
                        outputBuilder.AppendLine(e.Data);
                    }
                    AddLog(source, e.Data, isError: true);
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var registration = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        AddLog("SYSTEM", $"Command cancelled by user: {command}", isError: true);
                    }
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning($"[GlacierConsoleService] Failed killing cancelled process '{command}': {ex.Message}");
                }
            });

            await process.WaitForExitAsync(cancellationToken);
            exitCode = process.ExitCode;

            AddLog("SYSTEM", $"[Process exited with code {exitCode}]", isError: exitCode != 0);
        }
        catch (OperationCanceledException)
        {
            AddLog("SYSTEM", $"Command '{command}' execution aborted.", isError: true);
            return (-1, "Operation cancelled by user.");
        }
        catch (Exception ex)
        {
            string err = $"Failed to execute '{command}': {ex.Message}";
            outputBuilder.AppendLine(err);
            AddLog("SYSTEM", err, isError: true);
            return (-1, err);
        }

        return (exitCode, outputBuilder.ToString());
    }
}

