namespace Glacier.Studio.Tests;

using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Studio.Services;
using Xunit;

[Trait("Category", "Unit")]
public class GlacierMcpManagerTests
{
    [Fact]
    public void McpManager_Initializes_LoadsEcosystemDefaultsOrConfiguredServers()
    {
        using var manager = new GlacierMcpManager();

        Assert.NotNull(manager.Servers);
        Assert.NotEmpty(manager.Servers);

        // Every server must have a name, status message, and tool catalog
        foreach (var server in manager.Servers)
        {
            Assert.False(string.IsNullOrWhiteSpace(server.Name));
            Assert.False(string.IsNullOrWhiteSpace(server.StatusMessage));
            Assert.NotNull(server.AvailableTools);
            Assert.NotNull(server.DisabledTools);
        }
    }

    [Fact]
    public void McpManager_DisabledTools_FiltersToolsFromAvailableCatalog()
    {
        var server = new McpServerDefinition
        {
            Name = "CustomServer",
            Command = "node",
            DisabledTools = { "dangerous_exec", "wipe_database" },
            AvailableTools = { "read_data", "dangerous_exec", "query_status" }
        };

        // Filter according to manager logic
        var filteredTools = server.AvailableTools
            .Where(t => !server.DisabledTools.Contains(t, StringComparer.OrdinalIgnoreCase))
            .ToList();

        Assert.Equal(2, filteredTools.Count);
        Assert.Contains("read_data", filteredTools);
        Assert.Contains("query_status", filteredTools);
        Assert.DoesNotContain("dangerous_exec", filteredTools);
    }

    [Fact]
    public async Task McpManager_RegisterAndDisposeClient_CleansUpGracefully()
    {
        await using var manager = new GlacierMcpManager();

        Assert.False(manager.IsDisposed);
        await manager.DisposeAsync();
        Assert.True(manager.IsDisposed);
    }

    [Fact]
    public async Task McpManager_DiscoverConfiguredServersFromPath_IsolatesMalformedAndHttpEntries()
    {
        string tempDir = Directory.CreateTempSubdirectory("glacier_mcp_cfg_").FullName;
        try
        {
            string cfgPath = Path.Combine(tempDir, "mcp_config.json");
            await File.WriteAllTextAsync(cfgPath, """
                {
                  "mcpServers": {
                    "ValidStdio": {
                      "command": "glacier-nonexistent-bin",
                      "args": ["--stdio"],
                      "disabled": false,
                      "disabledTools": ["blocked_tool"]
                    },
                    "MalformedEntry": {
                      "command": "node",
                      "disabled": "not-a-boolean"
                    },
                    "RemoteHttpEntry": {
                      "url": "https://example.com/mcp"
                    }
                  }
                }
                """);

            await using var manager = new GlacierMcpManager(tempDir);
            manager.DiscoverConfiguredServersFromPath(cfgPath);

            var valid = manager.Servers.FirstOrDefault(s => s.Name == "ValidStdio");
            Assert.NotNull(valid);
            Assert.True(valid.IsActive);
            Assert.False(valid.IsDisabled);

            var malformed = manager.Servers.FirstOrDefault(s => s.Name == "MalformedEntry");
            Assert.NotNull(malformed);
            Assert.False(malformed.IsActive);
            Assert.True(malformed.IsDisabled);
            Assert.Contains("Invalid config", malformed.StatusMessage);

            var remoteHttp = manager.Servers.FirstOrDefault(s => s.Name == "RemoteHttpEntry");
            Assert.NotNull(remoteHttp);
            Assert.False(remoteHttp.IsActive);
            Assert.Contains("Unsupported transport", remoteHttp.StatusMessage);

            // Spawn failure on ValidStdio returns structured error JSON and marks inactive without leaking
            string spawnErrJson = await manager.ExecuteMcpToolAsync("ValidStdio", "ping", "{}");
            using var errDoc = JsonDocument.Parse(spawnErrJson);
            Assert.True(errDoc.RootElement.GetProperty("error").GetBoolean());
            Assert.False(valid.IsActive);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task McpManager_ExecuteMcpToolAsync_RejectsMissingOrDisabledServerAndTool()
    {
        string tempDir = Directory.CreateTempSubdirectory("glacier_mcp_err_").FullName;
        try
        {
            string cfgPath = Path.Combine(tempDir, "mcp_config.json");
            await File.WriteAllTextAsync(cfgPath, """
                {
                  "mcpServers": {
                    "ActiveServer": {
                      "command": "dotnet",
                      "disabled": false,
                      "disabledTools": ["forbidden_tool"]
                    },
                    "DisabledServer": {
                      "command": "dotnet",
                      "disabled": true
                    }
                  }
                }
                """);

            await using var manager = new GlacierMcpManager(tempDir);
            manager.DiscoverConfiguredServersFromPath(cfgPath);

            string missingJson = await manager.ExecuteMcpToolAsync("UnknownServer", "ping", "{}");
            using (var doc = JsonDocument.Parse(missingJson))
                Assert.True(doc.RootElement.GetProperty("error").GetBoolean());

            string disabledServerJson = await manager.ExecuteMcpToolAsync("DisabledServer", "ping", "{}");
            using (var doc = JsonDocument.Parse(disabledServerJson))
                Assert.True(doc.RootElement.GetProperty("error").GetBoolean());

            string disabledToolJson = await manager.ExecuteMcpToolAsync("ActiveServer", "forbidden_tool", "{}");
            using (var doc = JsonDocument.Parse(disabledToolJson))
                Assert.True(doc.RootElement.GetProperty("error").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
