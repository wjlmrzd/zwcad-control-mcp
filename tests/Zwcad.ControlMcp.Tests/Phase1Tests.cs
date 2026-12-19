using System.Text.Json;
using Zwcad.ControlMcp.Contracts;
using Zwcad.ControlMcp.Server;
using Xunit;

namespace Zwcad.ControlMcp.Tests;

public sealed class Phase1Tests
{
    [Fact]
    public void ToolResultKeepsOutputAndResultTogether()
    {
        var result = McpServer.ToToolResult(new CadResponse
        {
            RequestId = "request-1",
            Status = "completed",
            ResultJson = "{\"a\":1}",
            Output = new List<string> { "ok" },
            ElapsedMilliseconds = 12,
            Document = "drawing1.dwg"
        });

        var json = JsonSerializer.Serialize(result, ServerJson.Options);
        using var envelope = JsonDocument.Parse(json);
        var text = envelope.RootElement
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString()!;
        var payloadText = text.Substring(text.IndexOf('\n') + 1);
        using var payload = JsonDocument.Parse(payloadText);
        var root = payload.RootElement;

        Assert.Equal("completed", root.GetProperty("status").GetString());
        Assert.Equal("drawing1.dwg", root.GetProperty("document").GetString());
        Assert.Equal(12, root.GetProperty("elapsed_ms").GetInt64());
        Assert.Equal("ok", root.GetProperty("output")[0].GetString());
        Assert.Equal(1, root.GetProperty("result").GetProperty("a").GetInt32());
    }

    [Fact]
    public void InitializeFallsBackToSupportedDefaultVersion()
    {
        using var document = JsonDocument.Parse(
            "{\"id\":1,\"method\":\"initialize\",\"params\":{}}");

        var result = McpServer.HandleInitialize(document.RootElement);
        var json = JsonSerializer.Serialize(result, ServerJson.Options);

        Assert.Contains("\"protocolVersion\":\"2025-03-26\"", json);

        using var empty = JsonDocument.Parse("{\"id\":1,\"method\":\"initialize\"}");
        var fallback = McpServer.HandleInitialize(empty.RootElement);
        Assert.Contains(
            "\"protocolVersion\":\"2025-03-26\"",
            JsonSerializer.Serialize(fallback, ServerJson.Options));
    }

    [Fact]
    public void RoslynCompilerReusesCachedAssemblyForIdenticalCode()
    {
        var repositoryRoot = FindRepositoryRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? "Debug";
        var pluginPath = Path.Combine(
            repositoryRoot,
            "src",
            "Zwcad.ControlMcp.Plugin",
            "bin",
            configuration,
            "net48",
            "Zwcad.ControlMcp.Plugin.dll");
        Environment.SetEnvironmentVariable("ZWCAD_CONTROL_PLUGIN_PATH", pluginPath);

        var compiler = new RoslynCompiler();
        var first = compiler.Compile("return new { ok = true };");
        var second = compiler.Compile("return new { ok = true };");

        Assert.True(first.Success);
        Assert.Same(first.Assembly, second.Assembly);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "zwcad-control-mcp.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Cannot find the repository root.");
    }
}