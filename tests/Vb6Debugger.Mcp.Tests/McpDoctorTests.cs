using Xunit;

namespace Vb6Debugger.Mcp.Tests;

public class McpDoctorTests
{
    private const string SourceName = "Customer.cls";

    private static string NewTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "mcp-doctor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public async Task Doctor_OnTempProjectWithoutDebugInfo_ReturnsVerdictAndReportsTheMissingPdb()
    {
        string root = NewTempRoot();
        try
        {
            string search = Path.Combine(root, "deploy");
            Directory.CreateDirectory(search);
            File.WriteAllText(Path.Combine(root, "MyApp.vbp"), string.Join("\r\n", new[]
            {
                "Type=OleDll",
                $"Class=Customer; {SourceName}",
                "Name=\"MyApp\"",
                "ExeName32=\"MyApp.dll\"",
                "CompilationType=0",
                "OptimizationType=0",
                "CodeViewDebugInfo=0",
            }) + "\r\n");
            string source = Path.Combine(root, SourceName);
            File.WriteAllText(source, "Public Sub Run()\r\n    Dim n As Long\r\n    n = 1\r\nEnd Sub\r\n");

            await using var h = new McpServerHarness();
            var result = await h.CallToolAsync("vb6_debug_doctor", new
            {
                sourceFile = source,
                line = 3,
                symbolSearchPath = search,
            });

            Assert.False(McpServerHarness.IsError(result), McpServerHarness.Text(result));
            var report = McpServerHarness.Payload(result);

            Assert.Equal("not-ready", report.GetProperty("verdict").GetString());
            Assert.False(string.IsNullOrWhiteSpace(report.GetProperty("nextAction").GetString()));

            var checks = report.GetProperty("checks").EnumerateArray().ToList();
            Assert.NotEmpty(checks);
            Assert.All(checks, c =>
            {
                Assert.False(string.IsNullOrEmpty(c.GetProperty("name").GetString()));
                Assert.Contains(c.GetProperty("status").GetString(), new[] { "ok", "warn", "fail" });
            });

            // The missing PDB is reported as a failing check that names the project setting.
            Assert.Contains(checks, c =>
                c.GetProperty("status").GetString() == "fail"
                && (c.GetProperty("detail").GetString() ?? "").Contains("PDB", StringComparison.OrdinalIgnoreCase)
                && (c.GetProperty("detail").GetString() ?? "").Contains("CodeViewDebugInfo=0", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public async Task Doctor_WithoutSourceOrComponent_IsAnError()
    {
        await using var h = new McpServerHarness();
        var result = await h.CallToolAsync("vb6_debug_doctor", new { });
        Assert.True(McpServerHarness.IsError(result));
        Assert.Contains("sourceFile", McpServerHarness.Text(result));
    }
}
