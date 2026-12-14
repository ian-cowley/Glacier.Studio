using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Glacier.Studio.Services;

/// <summary>
/// Production JSON-RPC 2.0 client communicating with an external Model Context Protocol (MCP) server
/// over standard input/output (stdio) streaming.
/// </summary>
public class GlacierMcpClient : IAsyncDisposable, IDisposable
{
    private readonly string _serverName;
    private readonly string _command;
    private readonly List<string> _args;
    private readonly Dictionary<string, string> _env;
    private readonly string _workingDirectory;
    private readonly Stream? _inputStream;
    private readonly Stream? _outputStream;
    private StreamReader? _streamReader;

    private Process? _process;
    private Task? _stdoutReaderTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly object _lifecycleLock = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pendingRequests = new();
    private readonly StringBuilder _stderrBuffer = new();
    private readonly object _stderrLock = new();

    private long _nextRequestId = 0;
    private volatile bool _isStarted = false;
    private volatile bool _isInitialized = false;
    private volatile bool _isDisposed = false;
    private volatile bool _stdoutClosed = false;
    private Exception? _stdoutCloseException;

    private static readonly string[] SensitiveEnvTokens =
    [
        "KEY", "TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "PASSPHRASE"
    ];

    internal static void ScrubSensitiveEnvironmentVariables(ProcessStartInfo psi)
    {
        var toRemove = new List<string>();
        foreach (string key in psi.Environment.Keys)
        {
            foreach (string token in SensitiveEnvTokens)
            {
                if (key.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    toRemove.Add(key);
                    break;
                }
            }
        }
        foreach (string key in toRemove)
        {
            psi.Environment.Remove(key);
        }
    }

    public string ServerName => _serverName;
    public bool IsRunning
    {
        get
        {
            if (_isDisposed) return false;
            if (_inputStream != null && _outputStream != null) return _isStarted;
            var proc = Volatile.Read(ref _process);
            if (proc == null) return false;
            try
            {
                return !proc.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }
    }
    public bool IsInitialized => _isInitialized;
    internal int PendingRequestCount => _pendingRequests.Count;
    internal bool IsStdoutClosed => _stdoutClosed;

    public GlacierMcpClient(
        string serverName,
        string command,
        IEnumerable<string>? args = null,
        IDictionary<string, string>? env = null,
        string? workingDirectory = null)
    {
        _serverName = serverName ?? throw new ArgumentNullException(nameof(serverName));
        _command = command ?? throw new ArgumentNullException(nameof(command));
        _args = args != null ? new List<string>(args) : new List<string>();
        _env = env != null ? new Dictionary<string, string>(env) : new Dictionary<string, string>();
        _workingDirectory = !string.IsNullOrEmpty(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();
    }

    /// <summary>
    /// Initializes an in-memory MCP client over bidirectional streams with zero subprocess dependencies.
    /// </summary>
    public GlacierMcpClient(
        string serverName,
        Stream inputStream,
        Stream outputStream)
    {
        _serverName = serverName ?? throw new ArgumentNullException(nameof(serverName));
        _inputStream = inputStream ?? throw new ArgumentNullException(nameof(inputStream));
        _outputStream = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        _command = "";
        _args = new List<string>();
        _env = new Dictionary<string, string>();
        _workingDirectory = "";
    }

    /// <summary>
    /// Spawns the child process and starts reading stdout/stderr streams.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (IsRunning && _stdoutReaderTask != null)
            {
                return Task.CompletedTask;
            }

            if (_inputStream != null && _outputStream != null)
            {
                _stdoutClosed = false;
                Volatile.Write(ref _stdoutCloseException, null);
                _isStarted = true;
                _streamReader = new StreamReader(_inputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                _stdoutReaderTask = Task.Run(() => ReadStdoutLoopAsync(_cts.Token));
                return Task.CompletedTask;
            }

            var psi = new ProcessStartInfo
            {
                FileName = _command,
                WorkingDirectory = _workingDirectory,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };

            foreach (var arg in _args)
            {
                psi.ArgumentList.Add(arg);
            }

            ScrubSensitiveEnvironmentVariables(psi);

            foreach (var (key, value) in _env)
            {
                psi.Environment[key] = value;
            }

            var proc = new Process { StartInfo = psi };

            proc.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null)
                {
                    lock (_stderrLock)
                    {
                        if (_stderrBuffer.Length > 8192)
                        {
                            _stderrBuffer.Remove(0, 2048);
                        }
                        _stderrBuffer.AppendLine(e.Data);
                    }
                }
            };

            try
            {
                if (!proc.Start())
                {
                    proc.Dispose();
                    throw new InvalidOperationException($"Failed to launch MCP child process for '{_serverName}'.");
                }
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                proc.Dispose();
                throw new InvalidOperationException($"Failed to spawn MCP server '{_serverName}' with command '{_command}': {ex.Message}", ex);
            }

            _stdoutClosed = false;
            Volatile.Write(ref _stdoutCloseException, null);
            _process = proc;
            proc.BeginErrorReadLine();
            _stdoutReaderTask = Task.Run(() => ReadStdoutLoopAsync(_cts.Token));

            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Background reader loop consuming newline-delimited JSON-RPC 2.0 messages from stdout.
    /// </summary>
    private async Task ReadStdoutLoopAsync(CancellationToken ct)
    {
        var stdout = _streamReader ?? _process?.StandardOutput;
        if (stdout == null) return;

        Exception? readerError = null;
        try
        {
            while (!ct.IsCancellationRequested && IsRunning)
            {
                string? line = await stdout.ReadLineAsync(ct).ConfigureAwait(false);
                if (line == null) break;

                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        Trace.TraceInformation($"[GlacierMcpClient:{_serverName}] Ignored non-object JSON stdout frame ({root.ValueKind}).");
                        continue;
                    }

                    if (root.TryGetProperty("method", out var methodElem) &&
                        root.TryGetProperty("id", out var reqIdElem))
                    {
                        if (methodElem.ValueKind != JsonValueKind.String)
                        {
                            Trace.TraceInformation($"[GlacierMcpClient:{_serverName}] Ignored malformed JSON-RPC request frame with non-string method.");
                            continue;
                        }
                        string serverMethod = methodElem.GetString() ?? "";
                        JsonElement clonedId = reqIdElem.Clone();
                        _ = SendServerMethodNotFoundAsync(clonedId, serverMethod, ct);
                    }
                    else if (root.TryGetProperty("id", out var idElem) &&
                             idElem.ValueKind == JsonValueKind.Number &&
                             idElem.TryGetInt64(out long id))
                    {
                        if (_pendingRequests.TryRemove(id, out var tcs))
                        {
                            tcs.TrySetResult(root.Clone());
                        }
                    }
                }
                catch (JsonException ex)
                {
                    // Ignore non-JSON diagnostic lines that some servers write to stdout
                    Trace.TraceInformation($"[GlacierMcpClient:{_serverName}] Ignored non-JSON stdout line: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on disposal
        }
        catch (ObjectDisposedException)
        {
            // Expected on disposal
        }
        catch (Exception ex)
        {
            readerError = new IOException($"MCP server '{_serverName}' stdout reader error: {ex.Message}", ex);
        }
        finally
        {
            string lastStderr = GetRecentStderr();
            Exception closeEx = readerError ??
                new IOException($"MCP server '{_serverName}' process terminated or closed stdout. Recent stderr:\n{lastStderr}");
            Volatile.Write(ref _stdoutCloseException, closeEx);
            _stdoutClosed = true;
            Interlocked.MemoryBarrier();
            FailAllPendingRequests(closeEx);
        }
    }

    private async Task SendServerMethodNotFoundAsync(JsonElement idElem, string method, CancellationToken ct)
    {
        if (_isDisposed || !IsRunning) return;
        try
        {
            object? idValue = idElem.ValueKind switch
            {
                JsonValueKind.Number when idElem.TryGetInt64(out long l) => l,
                JsonValueKind.String => idElem.GetString(),
                _ => null
            };
            var errorPayload = new
            {
                jsonrpc = "2.0",
                id = idValue,
                error = new { code = -32601, message = $"Client does not implement method '{method}'." }
            };
            byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(errorPayload) + "\n");
            await _stdinLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_outputStream != null)
                {
                    await _outputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await _outputStream.FlushAsync(ct).ConfigureAwait(false);
                }
                else if (_process?.StandardInput != null)
                {
                    await _process.StandardInput.BaseStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                    await _process.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _stdinLock.Release();
            }
        }
        catch
        {
            // Best-effort response to server-initiated request
        }
    }

    private void FailAllPendingRequests(Exception ex)
    {
        foreach (var kvp in _pendingRequests)
        {
            if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    /// <summary>
    /// Sends a JSON-RPC 2.0 request and awaits the correlated response.
    /// </summary>
    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ct.ThrowIfCancellationRequested();

        if (_stdoutClosed)
        {
            throw Volatile.Read(ref _stdoutCloseException)
                ?? new IOException($"MCP server '{_serverName}' closed stdout unexpectedly.");
        }

        if (!IsRunning)
        {
            throw new InvalidOperationException($"MCP server '{_serverName}' is not running.");
        }

        long id = Interlocked.Increment(ref _nextRequestId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRequests[id] = tcs;
        Interlocked.MemoryBarrier();

        if (_stdoutClosed)
        {
            _pendingRequests.TryRemove(id, out _);
            throw Volatile.Read(ref _stdoutCloseException)
                ?? new IOException($"MCP server '{_serverName}' closed stdout unexpectedly.");
        }

        var requestObj = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };

        if (parameters != null)
        {
            requestObj["params"] = parameters;
        }

        string json = JsonSerializer.Serialize(requestObj);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(json + "\n");

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        bool lockAcquired = false;
        try
        {
            await _stdinLock.WaitAsync(writeCts.Token).ConfigureAwait(false);
            lockAcquired = true;

            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(GlacierMcpClient));
            }
            if (_stdoutClosed)
            {
                throw Volatile.Read(ref _stdoutCloseException)
                    ?? new IOException($"MCP server '{_serverName}' closed stdout unexpectedly.");
            }

            if (_outputStream != null)
            {
                await _outputStream.WriteAsync(payloadBytes, 0, payloadBytes.Length, writeCts.Token).ConfigureAwait(false);
                await _outputStream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
            else if (_process?.StandardInput != null)
            {
                await _process.StandardInput.BaseStream.WriteAsync(payloadBytes, 0, payloadBytes.Length, writeCts.Token).ConfigureAwait(false);
                await _process.StandardInput.BaseStream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException($"StandardInput is not available for '{_serverName}'.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _isDisposed)
        {
            _pendingRequests.TryRemove(id, out _);
            throw new ObjectDisposedException(nameof(GlacierMcpClient));
        }
        catch
        {
            _pendingRequests.TryRemove(id, out _);
            throw;
        }
        finally
        {
            if (lockAcquired)
            {
                _stdinLock.Release();
            }
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token, _cts.Token);

        using var registration = linkedCts.Token.Register(() =>
        {
            if (_pendingRequests.TryRemove(id, out var removedTcs))
            {
                if (ct.IsCancellationRequested)
                {
                    removedTcs.TrySetCanceled(ct);
                }
                else if (timeoutCts.IsCancellationRequested)
                {
                    removedTcs.TrySetException(new TimeoutException($"Request '{method}' (id: {id}) to MCP server '{_serverName}' timed out after 45s. Stderr: {GetRecentStderr()}"));
                }
                else
                {
                    removedTcs.TrySetException(new ObjectDisposedException(nameof(GlacierMcpClient)));
                }
            }
        });

        JsonElement response;
        try
        {
            response = await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _pendingRequests.TryRemove(id, out _);
            throw;
        }

        if (response.TryGetProperty("error", out var errorProp) &&
            errorProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            int code = -32000;
            string message = errorProp.ToString();
            if (errorProp.ValueKind == JsonValueKind.Object)
            {
                if (errorProp.TryGetProperty("code", out var codeProp) &&
                    codeProp.ValueKind == JsonValueKind.Number &&
                    codeProp.TryGetInt32(out int parsedCode))
                {
                    code = parsedCode;
                }
                if (errorProp.TryGetProperty("message", out var msgProp))
                {
                    message = msgProp.ValueKind == JsonValueKind.String
                        ? msgProp.GetString() ?? "Unknown error"
                        : msgProp.ToString();
                }
            }
            throw new McpRpcException(code, message);
        }

        if (response.TryGetProperty("result", out var resultProp))
        {
            return resultProp.Clone();
        }

        return response;
    }

    /// <summary>
    /// Sends a JSON-RPC 2.0 notification without expecting a response.
    /// </summary>
    public async Task SendNotificationAsync(string method, object? parameters = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        ct.ThrowIfCancellationRequested();

        if (_stdoutClosed)
        {
            throw Volatile.Read(ref _stdoutCloseException)
                ?? new IOException($"MCP server '{_serverName}' closed stdout unexpectedly.");
        }

        if (!IsRunning)
        {
            throw new InvalidOperationException($"MCP server '{_serverName}' is not running.");
        }

        var notificationObj = new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };

        if (parameters != null)
        {
            notificationObj["params"] = parameters;
        }

        string json = JsonSerializer.Serialize(notificationObj);
        byte[] payloadBytes = Encoding.UTF8.GetBytes(json + "\n");

        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        bool lockAcquired = false;
        try
        {
            await _stdinLock.WaitAsync(writeCts.Token).ConfigureAwait(false);
            lockAcquired = true;

            if (_isDisposed)
            {
                throw new ObjectDisposedException(nameof(GlacierMcpClient));
            }
            if (_stdoutClosed)
            {
                throw Volatile.Read(ref _stdoutCloseException)
                    ?? new IOException($"MCP server '{_serverName}' closed stdout unexpectedly.");
            }

            if (_outputStream != null)
            {
                await _outputStream.WriteAsync(payloadBytes, 0, payloadBytes.Length, writeCts.Token).ConfigureAwait(false);
                await _outputStream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
            else if (_process?.StandardInput != null)
            {
                await _process.StandardInput.BaseStream.WriteAsync(payloadBytes, 0, payloadBytes.Length, writeCts.Token).ConfigureAwait(false);
                await _process.StandardInput.BaseStream.FlushAsync(writeCts.Token).ConfigureAwait(false);
            }
            else
            {
                throw new InvalidOperationException($"StandardInput is not available for '{_serverName}'.");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && _isDisposed)
        {
            throw new ObjectDisposedException(nameof(GlacierMcpClient));
        }
        finally
        {
            if (lockAcquired)
            {
                _stdinLock.Release();
            }
        }
    }

    /// <summary>
    /// Executes the MCP handshake: `initialize` (protocolVersion 2024-11-05) followed by `notifications/initialized`.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_isInitialized) return;

        if (!IsRunning)
        {
            await StartAsync(ct).ConfigureAwait(false);
        }

        var initParams = new
        {
            protocolVersion = "2024-11-05",
            capabilities = new
            {
                tools = new { listChanged = false }
            },
            clientInfo = new
            {
                name = "Glacier.Showcase",
                version = "1.0.0"
            }
        };

        await SendRequestAsync("initialize", initParams, ct).ConfigureAwait(false);
        await SendNotificationAsync("notifications/initialized", new { }, ct).ConfigureAwait(false);

        _isInitialized = true;
    }

    /// <summary>
    /// Discovers all available tools exposed by the MCP server over stdio.
    /// </summary>
    public async Task<List<McpToolDefinition>> ListToolsAsync(CancellationToken ct = default)
    {
        if (!_isInitialized)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
        }

        var result = await SendRequestAsync("tools/list", new { }, ct).ConfigureAwait(false);
        var tools = new List<McpToolDefinition>();

        if (result.TryGetProperty("tools", out var toolsArray) && toolsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in toolsArray.EnumerateArray())
            {
                string name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                string description = item.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
                JsonElement schema = item.TryGetProperty("inputSchema", out var s) ? s.Clone() : default;

                if (!string.IsNullOrEmpty(name))
                {
                    tools.Add(new McpToolDefinition
                    {
                        Name = name,
                        Description = description,
                        InputSchema = schema
                    });
                }
            }
        }

        return tools;
    }

    /// <summary>
    /// Calls a specific tool on the MCP server with JSON arguments and extracts the content.
    /// </summary>
    public async Task<string> CallToolAsync(string toolName, string argumentsJson, CancellationToken ct = default)
    {
        if (!_isInitialized)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
        }

        JsonElement parsedArguments;
        try
        {
            using var argDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            parsedArguments = argDoc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Invalid JSON arguments for MCP tool '{toolName}': {ex.Message}", nameof(argumentsJson), ex);
        }

        var callParams = new Dictionary<string, object?>
        {
            ["name"] = toolName,
            ["arguments"] = parsedArguments
        };

        var result = await SendRequestAsync("tools/call", callParams, ct).ConfigureAwait(false);
        bool isToolError = result.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;

        // Standard MCP tool return format: { content: [ { type: "text", text: "..." } ], isError?: false }
        if (result.TryGetProperty("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in contentElem.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var textElem) && textElem.ValueKind == JsonValueKind.String)
                {
                    sb.AppendLine(textElem.GetString());
                }
                else
                {
                    sb.AppendLine(item.ToString());
                }
            }
            string output = sb.ToString().TrimEnd();
            return isToolError && !string.IsNullOrEmpty(output) ? $"[MCP Tool Error] {output}" : output;
        }

        string raw = result.ToString();
        return isToolError && !string.IsNullOrEmpty(raw) ? $"[MCP Tool Error] {raw}" : raw;
    }

    public string GetRecentStderr()
    {
        lock (_stderrLock)
        {
            return _stderrBuffer.ToString();
        }
    }

    private (bool ShouldDispose, Process? Proc, Task? ReaderTask) BeginShutdown()
    {
        lock (_lifecycleLock)
        {
            if (_isDisposed) return (false, null, null);
            _isDisposed = true;
            _isStarted = false;

            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed during teardown
            }

            var proc = _process;
            _process = null;
            var readerTask = _stdoutReaderTask;
            _stdoutReaderTask = null;

            if (proc != null)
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
                    Trace.TraceWarning($"[GlacierMcpClient] Failed to terminate MCP process '{_serverName}': {ex.Message}");
                }
            }

            return (true, proc, readerTask);
        }
    }

    private void DisposeManagedResources(Process? proc)
    {
        FailAllPendingRequests(new ObjectDisposedException(nameof(GlacierMcpClient)));
        try { proc?.Dispose(); } catch { }
        try { _streamReader?.Dispose(); } catch { }
        try { _stdinLock.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        var (shouldDispose, proc, readerTask) = BeginShutdown();
        if (!shouldDispose)
        {
            return;
        }

        if (proc != null)
        {
            try { proc.WaitForExit(200); } catch { }
        }
        if (readerTask != null)
        {
            try { readerTask.Wait(200); } catch { }
        }

        DisposeManagedResources(proc);
    }

    public async ValueTask DisposeAsync()
    {
        var (shouldDispose, proc, readerTask) = BeginShutdown();
        if (!shouldDispose)
        {
            return;
        }

        if (proc != null)
        {
            try
            {
                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await proc.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        if (readerTask != null)
        {
            try
            {
                await readerTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch { }
        }

        DisposeManagedResources(proc);
    }
}
