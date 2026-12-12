using Vb6Debugger.Dap;

namespace Vb6Debugger.Dap.Tests;

/// <summary>Temporary .vbp, source and folder fixtures shared by the Doctor tests. Callers delete the root in finally.</summary>
internal static class DoctorTestFixtures
{
    public const string SourceName = "DoctorFixture.cls";

    /// <summary>Line 2 continues onto line 3, and line 3 continues onto line 4; lines 3 and 4 are the continuation lines.</summary>
    public const string ContinuedSource =
        "Public Sub Run()\r\n" +
        "    Dim total As Long: total = 1 + _\r\n" +
        "        2 + _\r\n" +
        "        3\r\n" +
        "End Sub\r\n";

    public static string NewTempRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "doctor-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>Creates an empty symbol folder under the root, used as the symbolSearchPath.</summary>
    public static string NewSearchFolder(string root)
    {
        string folder = Path.Combine(root, "deploy");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>Writes DoctorFixture.vbp. A null <paramref name="codeView"/> omits the CodeViewDebugInfo key.</summary>
    public static string WriteProject(string folder, string optimization, string? codeView, string? path32 = null)
    {
        var lines = new List<string>
        {
            "Type=OleDll",
            $"Class=DoctorFixture; {SourceName}",
            "Name=\"DoctorFixture\"",
            "ExeName32=\"DoctorFixture.dll\"",
            "CompilationType=0",
            $"OptimizationType={optimization}",
        };
        if (path32 != null)
            lines.Add($"Path32=\"{path32}\"");
        if (codeView != null)
            lines.Add($"CodeViewDebugInfo={codeView}");
        string path = Path.Combine(folder, "DoctorFixture.vbp");
        File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n");
        return path;
    }

    public static string WriteSource(string folder, string text = ContinuedSource)
    {
        string path = Path.Combine(folder, SourceName);
        File.WriteAllText(path, text);
        return path;
    }

    public static DoctorReport RunFor(string sourcePath, string searchPath) =>
        Vb6Doctor.Run(new DoctorRequest(sourcePath, null, searchPath, null, null, null));

    public static DoctorCheck? FindCheck(DoctorReport report, string name) =>
        report.Checks.FirstOrDefault(c => c.Name == name);
}
