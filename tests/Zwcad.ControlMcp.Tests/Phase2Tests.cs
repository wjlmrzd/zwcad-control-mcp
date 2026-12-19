using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Zwcad.ControlMcp.Contracts;
using Zwcad.ControlMcp.Server;
using Xunit;

namespace Zwcad.ControlMcp.Tests;

public sealed class Phase2Tests
{
    [Fact]
    public void HighLevelToolsAreRegisteredWithGuardProperties()
    {
        var json = JsonSerializer.Serialize(ToolDefinitions.All, ServerJson.Options);
        using var document = JsonDocument.Parse(json);
        var byName = new Dictionary<string, JsonElement>();
        foreach (var tool in document.RootElement.EnumerateArray())
        {
            byName[tool.GetProperty("name").GetString()!] = tool;
        }

        foreach (var readTool in new[] { "scan_sheets", "query_region" })
        {
            Assert.True(byName.ContainsKey(readTool));
            Assert.True(byName[readTool].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        }

        var writeTools = new[]
        {
            "draw_geometry_batch",
            "edit_geometry_ops",
            "create_dimensions_batch",
            "create_rich_mtext",
            "create_table",
            "clone_and_update_blocks",
            "define_or_sync_block",
            "layout_blocks_along_curve",
            "import_from_template"
        };
        foreach (var name in writeTools)
        {
            Assert.True(byName.ContainsKey(name), name);
            var tool = byName[name];
            Assert.False(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            var properties = tool.GetProperty("inputSchema").GetProperty("properties");
            Assert.True(properties.TryGetProperty("dry_run", out _), name);
            Assert.True(properties.TryGetProperty("timeout_ms", out var timeout), name);
            Assert.Equal(60000, timeout.GetProperty("default").GetInt32());
        }
    }

    [Fact]
    public void ConfigurationLoadsProtectedLayersAndReadOnlyFlag()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "zwcad-control-mcp-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "zwcad-control-mcp.json"),
                "{\"data_directory\":\"data\",\"read_only\":true,\"protected_layers\":[\"*红线*\",\"Defpoints\"]}");
            var configuration = ControlStorage.LoadConfiguration(directory);
            Assert.True(configuration.ReadOnly);
            Assert.Equal(new[] { "*红线*", "Defpoints" }, configuration.ProtectedLayers);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void MissingConfigurationFallsBackToSafeDefaults()
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            "zwcad-control-mcp-config-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var configuration = ControlStorage.LoadConfiguration(directory);
            Assert.False(configuration.ReadOnly);
            Assert.Null(configuration.ProtectedLayers);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}