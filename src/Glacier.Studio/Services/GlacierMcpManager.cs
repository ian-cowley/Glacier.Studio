using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Glacier.Studio.Services;

/// <summary>
/// Production Model Context Protocol (MCP) server manager.
/// Manages configured MCP servers from mcp_config.json, pools live child process clients,
/// dynamically discovers tools over stdio JSON-RPC 2.0, and executes tool calls against real processes.
/// </summary>
public class GlacierMcpManager : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions s_indentedJsonOptions = new() { WriteIndented = true };

    private readonly List<McpServerDefinition> _servers = new();
    private readonly object _serversLock = new();
    private readonly ConcurrentDictionary<string, GlacierMcpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _poolLock = new(1, 1);
    private string _workspaceRoot;
    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public IReadOnlyList<McpServerDefinition> Servers
    {
        get
        {
            lock (_serversLock)
            {
                return _servers.ToArray();
            }
        }
    }

    public GlacierMcpManager(string? workspaceRoot = null, bool discoverServers = true)
    {
        _workspaceRoot = !string.IsNullOrEmpty(workspaceRoot) && Directory.Exists(workspaceRoot)
            ? Path.GetFullPath(workspaceRoot)
            : GlacierWorkspaceResolver.ResolveWorkspaceRoot();

        if (discoverServers)
        {
            DiscoverConfiguredServers();
        }
    }

    public void DiscoverConfiguredServers()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string mcpConfigPath = Path.Combine(userProfile, ".gemini", "config", "mcp_config.json");
        DiscoverConfiguredServersFromPath(mcpConfigPath);
    }

    internal void DiscoverConfiguredServersFromPath(string? mcpConfigPath)
    {
        var parsedServers = new List<McpServerDefinition>();

        if (!string.IsNullOrWhiteSpace(mcpConfigPath) && File.Exists(mcpConfigPath))
        {
            try
            {
                string json = File.ReadAllText(mcpConfigPath);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("mcpServers", out var serversElement) &&
                    serversElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in serversElement.EnumerateObject())
                    {
                        var serverDef = ParseServerDefinition(prop.Name, prop.Value);
                        parsedServers.Add(serverDef);
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Trace.TraceWarning($"[GlacierMcpManager] Error reading '{mcpConfigPath}': {ex.Message}");
            }
        }

        // If no servers loaded from file, provide ecosystem defaults
        if (parsedServers.Count == 0)
        {
            parsedServers.Add(new McpServerDefinition
            {
                Name = "GlacierVectorEngine",
                Command = "dotnet",
                Args = new List<string> { "Glacier.Vector.Host.dll", "1536" },
                IsActive = true,
                AvailableTools = new List<string> { "add_vector", "search_vectors", "ping" },
                StatusMessage = "In-Process Ready"
            });
            parsedServers.Add(new McpServerDefinition
            {
                Name = "GlacierGraphEngine",
                Command = "dotnet",
                Args = new List<string> { "Glacier.Graph.Host.dll" },
                IsActive = true,
                AvailableTools = new List<string> { "add_node", "add_edge", "find_shortest_path", "find_neighborhood", "ping" },
                StatusMessage = "In-Process Ready"
            });
            parsedServers.Add(new McpServerDefinition
            {
                Name = "SharpTools",
                Command = "SharpTools.StdioServer.exe",
                IsActive = true,
                AvailableTools = new List<string> { "SharpTool_ViewDefinition", "SharpTool_FindReferences", "SharpTool_AnalyzeComplexity" },
                StatusMessage = "Roslyn Host Ready"
            });
        }

        lock (_serversLock)
        {
            _servers.Clear();
            _servers.AddRange(parsedServers);
        }

        // Evict any pooled clients that are no longer defined or became disabled
        var activeNames = new HashSet<string>(
            parsedServers.Where(s => !s.IsDisabled && !string.IsNullOrWhiteSpace(s.Command)).Select(s => s.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (var key in _clients.Keys.ToArray())
        {
            if (!activeNames.Contains(key) && _clients.TryRemove(key, out var staleClient))
            {
                staleClient.Dispose();
            }
        }
    }

    private static McpServerDefinition ParseServerDefinition(string name, JsonElement value)
    {
        var serverDef = new McpServerDefinition { Name = name };
        try
        {
            if (value.ValueKind != JsonValueKind.Object)
            {
                serverDef.IsDisabled = true;
                serverDef.IsActive = false;
                serverDef.StatusMessage = "Invalid config (expected JSON object)";
                return serverDef;
            }

            if (value.TryGetProperty("command", out var cmd))
            {
                if (cmd.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("'command' must be a string.");
                serverDef.Command = cmd.GetString() ?? "";
            }
            if (value.TryGetProperty("args", out var args))
            {
                if (args.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("'args' must be an array.");
                foreach (var a in args.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.String)
                        throw new InvalidOperationException("'args' elements must be strings.");
                    serverDef.Args.Add(a.GetString() ?? "");
                }
            }
            if (value.TryGetProperty("env", out var envElem))
            {
                if (envElem.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("'env' must be an object.");
                foreach (var e in envElem.EnumerateObject())
                {
                    serverDef.Env[e.Name] = e.Value.ValueKind == JsonValueKind.String
                        ? e.Value.GetString() ?? ""
                        : e.Value.ToString();
                }
            }
            if (value.TryGetProperty("disabled", out var dis))
            {
                if (dis.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException("'disabled' must be a boolean.");
                serverDef.IsDisabled = dis.GetBoolean();
            }
            if (value.TryGetProperty("disabledTools", out var disTools))
            {
                if (disTools.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("'disabledTools' must be an array.");
                foreach (var dt in disTools.EnumerateArray())
                {
                    if (dt.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(dt.GetString()))
                    {
                        serverDef.DisabledTools.Add(dt.GetString()!);
                    }
                }
            }

            var initialTools = GetInitialToolsForServer(name);
            serverDef.AvailableTools = initialTools
                .Where(t => !serverDef.DisabledTools.Contains(t, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (string.IsNullOrWhiteSpace(serverDef.Command))
            {
                serverDef.IsActive = false;
                serverDef.StatusMessage = "Unsupported transport (command required)";
            }
            else
            {
                serverDef.IsActive = !serverDef.IsDisabled;
                serverDef.StatusMessage = serverDef.IsDisabled ? "Disabled in config" : "Available";
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"[GlacierMcpManager] Invalid config for server '{name}': {ex.Message}");
            serverDef.IsDisabled = true;
            serverDef.IsActive = false;
            serverDef.StatusMessage = $"Invalid config: {ex.Message}";
        }

        return serverDef;
    }

    private McpServerDefinition? FindServer(string serverName)
    {
        lock (_serversLock)
        {
            return _servers.FirstOrDefault(s => string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Gets or lazily creates and starts an active GlacierMcpClient for the given server.
    /// Performs JSON-RPC handshake and discovers tools dynamically over stdio.
    /// </summary>
    public async Task<GlacierMcpClient> GetOrStartClientAsync(string serverName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);

        var serverDef = FindServer(serverName);
        if (serverDef == null)
        {
            throw new KeyNotFoundException($"MCP server '{serverName}' is not defined in configuration.");
        }

        if (serverDef.IsDisabled)
        {
            throw new InvalidOperationException($"MCP server '{serverName}' is disabled in configuration.");
        }

        if (string.IsNullOrWhiteSpace(serverDef.Command))
        {
            throw new InvalidOperationException($"MCP server '{serverName}' does not define a stdio command.");
        }

        if (_clients.TryGetValue(serverName, out var existingClient) && existingClient.IsRunning)
        {
            return existingClient;
        }

        await _poolLock.WaitAsync(ct).ConfigureAwait(false);
        GlacierMcpClient? client = null;
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            if (_clients.TryGetValue(serverName, out existingClient) && existingClient.IsRunning)
            {
                return existingClient;
            }

            // Clean up exited instance if any
            if (_clients.TryRemove(serverName, out var oldClient))
            {
                await oldClient.DisposeAsync().ConfigureAwait(false);
            }

            client = new GlacierMcpClient(
                serverDef.Name,
                serverDef.Command,
                serverDef.Args,
                serverDef.Env,
                _workspaceRoot);

            serverDef.StatusMessage = "Starting...";
            await client.StartAsync(ct).ConfigureAwait(false);
            await client.InitializeAsync(ct).ConfigureAwait(false);

            // Dynamically discover tools over stdio
            var tools = await client.ListToolsAsync(ct).ConfigureAwait(false);
            var activeToolNames = tools
                .Select(t => t.Name)
                .Where(name => !serverDef.DisabledTools.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (activeToolNames.Count > 0)
            {
                serverDef.AvailableTools = activeToolNames;
            }

            serverDef.IsActive = true;
            serverDef.StatusMessage = $"Running ({serverDef.AvailableTools.Count} tools)";

            _clients[serverName] = client;
            client = null;
            return _clients[serverName];
        }
        catch (Exception ex)
        {
            if (client != null)
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            serverDef.IsActive = false;
            serverDef.StatusMessage = $"Spawn failed: {ex.Message}";
            throw;
        }
        finally
        {
            _poolLock.Release();
        }
    }

    /// <summary>
    /// Dynamically discovers and refreshes tools for a configured server over stdio.
    /// </summary>
    public async Task<List<string>> DiscoverToolsAsync(string serverName, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        var client = await GetOrStartClientAsync(serverName, ct).ConfigureAwait(false);
        var tools = await client.ListToolsAsync(ct).ConfigureAwait(false);

        var serverDef = FindServer(serverName);
        var activeToolNames = tools
            .Select(t => t.Name)
            .Where(name => serverDef == null || !serverDef.DisabledTools.Contains(name, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (serverDef != null && activeToolNames.Count > 0)
        {
            serverDef.AvailableTools = activeToolNames;
        }

        return activeToolNames;
    }

    private static string FormatErrorJson(string serverName, string toolName, string message) =>
        JsonSerializer.Serialize(new
        {
            error = true,
            server = serverName,
            tool = toolName,
            message
        }, s_indentedJsonOptions);

    /// <summary>
    /// Executes an MCP tool call against the live server child process via stdio JSON-RPC 2.0.
    /// If the server is disabled or fails to spawn, returns structured diagnostic error JSON.
    /// </summary>
    public async Task<string> ExecuteMcpToolAsync(string serverName, string toolName, string argumentsJson, CancellationToken ct = default)
    {
        if (IsDisposed)
        {
            return FormatErrorJson(serverName, toolName, "MCP manager has been disposed.");
        }

        var serverDef = FindServer(serverName);
        if (serverDef == null)
        {
            return FormatErrorJson(serverName, toolName, $"MCP server '{serverName}' is not defined in configuration.");
        }

        if (serverDef.IsDisabled)
        {
            return FormatErrorJson(serverName, toolName, $"MCP server '{serverName}' is disabled in configuration.");
        }

        if (serverDef.DisabledTools.Contains(toolName, StringComparer.OrdinalIgnoreCase))
        {
            return FormatErrorJson(serverName, toolName, $"MCP tool '{toolName}' is disabled on server '{serverName}'.");
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var client = await GetOrStartClientAsync(serverName, ct).ConfigureAwait(false);
                return await client.CallToolAsync(toolName, argumentsJson, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt == 0 && (ex is IOException or InvalidOperationException) && !ct.IsCancellationRequested && !IsDisposed)
            {
                if (_clients.TryRemove(serverName, out var deadClient))
                {
                    try { await deadClient.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
            catch (Exception ex)
            {
                return FormatErrorJson(serverName, toolName, $"Failed to execute MCP tool '{toolName}' on '{serverName}': {ex.Message}");
            }
        }

        return FormatErrorJson(serverName, toolName, $"Failed to execute MCP tool '{toolName}' on '{serverName}'.");
    }

    private static List<string> GetInitialToolsForServer(string serverName) => serverName switch
    {
        "GlacierVectorEngine" => new List<string> { "add_vector", "search_vectors", "ping" },
        "GlacierGraphEngine" => new List<string> { "add_node", "add_edge", "find_shortest_path", "find_neighborhood", "save_graph", "load_graph", "ping" },
        "SharpTools" => new List<string> { "SharpTool_ViewDefinition", "SharpTool_FindReferences", "SharpTool_GetMembers", "SharpTool_AnalyzeComplexity", "SharpTool_ListImplementations", "SharpTool_SearchDefinitions" },
        "MCPSqlServer" => new List<string> { "get_databases", "get_tables", "get_columns", "get_procedures", "execute_database_query" },
        "everything" => new List<string> { "search_files", "get_file_info", "check_status" },
        "sequential-thinking" => new List<string> { "sequentialthinking" },
        "notebooklm" => new List<string> { "ask_question", "list_notebooks", "get_notebook", "search_notebooks" },
        "goog-dev-knowledge" => new List<string> { "search_documents", "answer_query", "get_documents" },
        "fetch" => new List<string> { "fetch" },
        _ => new List<string> { "ping" }
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        bool acquired = false;
        try { acquired = _poolLock.Wait(250); } catch { }
        try
        {
            foreach (var key in _clients.Keys.ToArray())
            {
                if (_clients.TryRemove(key, out var client))
                {
                    client.Dispose();
                }
            }
        }
        finally
        {
            if (acquired)
            {
                try { _poolLock.Release(); } catch { }
                _poolLock.Dispose();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        bool acquired = false;
        try { acquired = await _poolLock.WaitAsync(1000).ConfigureAwait(false); } catch { }
        try
        {
            foreach (var key in _clients.Keys.ToArray())
            {
                if (_clients.TryRemove(key, out var client))
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (acquired)
            {
                try { _poolLock.Release(); } catch { }
                _poolLock.Dispose();
            }
        }
    }
}
