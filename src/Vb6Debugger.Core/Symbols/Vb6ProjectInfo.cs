namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Build settings read from a VB6 project (.vbp) that decide whether native
/// debugging can report reliable values.
/// </summary>
public sealed record Vb6ProjectInfo(
    string Path,
    string? Name,
    bool? IsNativeCode,
    int? OptimizationType,
    string? ExeName = null)
{
    /// <summary>VB6 "No Optimization" (OptimizationType=2) keeps variables in memory.</summary>
    public bool? IsUnoptimized => OptimizationType is null ? null : OptimizationType == 2;

    public static Vb6ProjectInfo Parse(string path, string text)
    {
        string? name = null, exeName = null;
        bool? native = null;
        int? optimization = null;
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim().Trim('"');
            if (key.Equals("Name", StringComparison.OrdinalIgnoreCase)) name = value;
            else if (key.Equals("ExeName32", StringComparison.OrdinalIgnoreCase)) exeName = value;
            else if (key.Equals("CompilationType", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out int c))
                native = c == 0;
            else if (key.Equals("OptimizationType", StringComparison.OrdinalIgnoreCase) && int.TryParse(value, out int o))
                optimization = o;
        }

        // A project that never wrote CompilationType is the VB6 default: P-Code.
        return new Vb6ProjectInfo(path, name, native ?? false, optimization, exeName);
    }

    /// <summary>
    /// Finds the .vbp that references <paramref name="sourceFile"/>, searching the
    /// source folder and up to <paramref name="levels"/> parents (non-recursive per folder).
    /// </summary>
    public static Vb6ProjectInfo? FindFor(string sourceFile, int levels = 3)
    {
        string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(sourceFile));
        string fileName = System.IO.Path.GetFileName(sourceFile);
        for (int i = 0; i <= levels && dir != null; i++, dir = System.IO.Path.GetDirectoryName(dir))
        {
            string[] projects;
            try { projects = Directory.GetFiles(dir, "*.vbp"); }
            catch { continue; }

            foreach (string project in projects)
            {
                string text;
                try { text = File.ReadAllText(project); }
                catch { continue; }
                if (text.Contains(fileName, StringComparison.OrdinalIgnoreCase))
                    return Parse(project, text);
            }
        }
        return null;
    }
}
