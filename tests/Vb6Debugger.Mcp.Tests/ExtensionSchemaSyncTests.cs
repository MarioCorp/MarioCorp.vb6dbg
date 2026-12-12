using System.Text.Json;
using Vb6Debugger.Mcp;
using Xunit;

namespace Vb6Debugger.Mcp.Tests;

/// <summary>
/// The VS Code extension (Copilot tools) and the MCP server describe the same tools twice: tools/vb6dbg-vscode/package.json
/// and ToolCatalog.cs. When they drift, a client is offered a different set of options than the implementation has
/// (this happened with the stop limit, which only one of them offered). For every tool both define, the property
/// names and the required list must match.
/// </summary>
public sealed class ExtensionSchemaSyncTests
{
    private static string RepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Vb6Debugger.sln")))
            dir = Path.GetDirectoryName(dir)!;
        return dir ?? throw new InvalidOperationException("repository root not found");
    }

    private static Dictionary<string, JsonElement> ExtensionTools()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "tools", "vb6dbg-vscode", "package.json")));
        return doc.RootElement.GetProperty("contributes").GetProperty("languageModelTools").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("inputSchema").Clone());
    }

    private static string[] PropertyNames(JsonElement schema)
        => schema.TryGetProperty("properties", out var p) ? p.EnumerateObject().Select(x => x.Name).OrderBy(x => x).ToArray() : Array.Empty<string>();

    private static string[] Required(JsonElement schema)
        => schema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(x => x.GetString()!).OrderBy(x => x).ToArray() : Array.Empty<string>();

    [Fact]
    public void SharedTools_OfferTheSameOptions_InTheExtensionAndTheMcpServer()
    {
        var extension = ExtensionTools();
        var mismatches = new List<string>();
        int compared = 0;
        foreach (var tool in ToolCatalog.All())
        {
            if (!extension.TryGetValue(tool.name, out var extensionSchema)) continue;
            compared++;
            var mcp = PropertyNames(tool.inputSchema);
            var ext = PropertyNames(extensionSchema);
            if (!mcp.SequenceEqual(ext))
                mismatches.Add($"{tool.name}: MCP [{string.Join(",", mcp)}] vs extension [{string.Join(",", ext)}]");
            if (!Required(tool.inputSchema).SequenceEqual(Required(extensionSchema)))
                mismatches.Add($"{tool.name}: required differs");
        }

        Assert.True(compared >= 15, $"only {compared} shared tools were compared; the schema files moved?");
        Assert.True(mismatches.Count == 0, "extension and MCP tool schemas drifted:\n" + string.Join("\n", mismatches));
    }

    [Fact]
    public void TheStopSafetyNet_IsOfferedByBothClients()
    {
        Assert.Contains("maxStopSeconds", PropertyNames(ExtensionTools()["vb6_debug_start"]));
        var mcpStart = ToolCatalog.All().Single(t => t.name == "vb6_debug_start");
        Assert.Contains("maxStopSeconds", PropertyNames(mcpStart.inputSchema));
    }
}
