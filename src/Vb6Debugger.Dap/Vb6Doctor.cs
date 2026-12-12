using System.Text.RegularExpressions;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Core.Symbols;
using Vb6Debugger.Runtime.ComPlus;
using Vb6Debugger.Symbols;
using Vb6Debugger.Symbols.Dia;

namespace Vb6Debugger.Dap;

public sealed record DoctorRequest(
    string? SourceFile,
    string? Component,
    string? SymbolSearchPath,
    string? ComPlusApplication,
    IReadOnlyDictionary<string, string>? SourceFileMap,
    int? Line);

public sealed record DoctorCheck(string Name, string Status, string Detail);

public sealed record DoctorReport(string Verdict, IReadOnlyList<DoctorCheck> Checks, string NextAction);

/// <summary>
/// Read-only preflight: explains, before any attach, whether a VB6 source/component can be
/// debugged and what to fix. Never attaches to or patches a process.
/// </summary>
public static class Vb6Doctor
{
    public const string Ok = "ok";
    public const string Warn = "warn";
    public const string Fail = "fail";

    /// <summary>How many continuation line numbers the Fast Code warning lists before "and K more".</summary>
    private const int MaxListedContinuationLines = 20;

    private static readonly Regex ContinuationTail = new(@"\s_\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex RemStatement = new(@"^\s*Rem(\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Vb6SourceTargetResolver CreateResolver() => new(
        pdbPath =>
        {
            var provider = new DiaSymbolProvider();
            provider.Load(pdbPath, pdbPath);
            return provider;
        },
        identityValidator: (pdb, dll) =>
        {
            // Enforce the VB6-only boundary before DIA opens any PDB in the symbol folder:
            // non-VB6 DLLs or modern VC++ RSDS PDBs (which crash legacy msdia100) are rejected
            // up front; VB6 linker output always carries NB10 + MSF 2.00 ("JG").
            if (!Vb6ModuleVerifier.IsVb6Component(dll, out string? vb6Reason))
                return (false, $"not a VB6 component: {vb6Reason}");
            var identity = PeCodeViewReader.ReadCodeViewIdentity(dll);
            if (identity.Kind != PeCodeViewKind.Nb10)
                return (false, $"'{Path.GetFileName(dll)}' does not carry a VB6 NB10 CodeView directory (found {identity.Kind})");
            return CodeViewIdentity.ValidatePair(pdb, dll);
        });

    /// <summary>
    /// Reads the <c>CodeViewDebugInfo</c> key from .vbp text. Returns true for a non-zero value,
    /// false for 0, and null when the key is missing or not an integer.
    /// </summary>
    public static bool? ParseCodeViewDebugInfo(string vbpText)
    {
        foreach (string raw in vbpText.Split('\n'))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            if (!key.Equals("CodeViewDebugInfo", StringComparison.OrdinalIgnoreCase)) continue;
            string value = line[(eq + 1)..].Trim().Trim('"');
            return int.TryParse(value, out int v) ? v != 0 : null;
        }
        return null;
    }

    /// <summary>
    /// Reads the Path32 key (the build output folder VB6 writes when it differs from the project folder)
    /// from .vbp text. Returns null when the key is missing or empty.
    /// </summary>
    public static string? ParseOutputFolder(string vbpText)
    {
        foreach (string raw in vbpText.Split('\n'))
        {
            string line = raw.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            if (!line[..eq].Trim().Equals("Path32", StringComparison.OrdinalIgnoreCase)) continue;
            string value = line[(eq + 1)..].Trim().Trim('"');
            return value.Length == 0 ? null : value;
        }
        return null;
    }

    /// <summary>
    /// The folder the build writes the DLL and PDB to: the project's Path32 (relative to the .vbp
    /// folder) when set, otherwise the .vbp folder.
    /// </summary>
    public static string ResolveOutputFolder(string vbpPath)
    {
        string projectFolder = Path.GetDirectoryName(Path.GetFullPath(vbpPath)) ?? string.Empty;
        try
        {
            string? configured = ParseOutputFolder(File.ReadAllText(vbpPath));
            if (configured != null)
                return Path.GetFullPath(Path.Combine(projectFolder, configured));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Unreadable project or an invalid path: fall back to the project folder.
        }
        return projectFolder;
    }

    /// <summary>Reads CodeViewDebugInfo from the project's .vbp file; null when it cannot be read or the key is missing.</summary>
    public static bool? ReadProjectCodeViewDebugInfo(string vbpPath)
    {
        try { return ParseCodeViewDebugInfo(File.ReadAllText(vbpPath)); }
        catch { return null; }
    }

    /// <summary>
    /// Explains why the PDB that a project should produce is not usable. Returns null when there is no
    /// project (the caller keeps its existing text). "No PDB built" means the build did not produce one
    /// (CodeViewDebugInfo is 0 or missing, or no PDB sits beside the project). "PDB not deployed" means
    /// the build produced a PDB but it was not copied to the symbol search path or beside the DLL.
    /// </summary>
    public static string? DescribeMissingPdb(Vb6ProjectInfo? project, bool? codeViewDebugInfo, string pdbFileName)
    {
        if (project == null) return null;
        string vbp = Path.GetFileName(project.Path);
        if (codeViewDebugInfo == null)
            return $"no PDB built: {vbp} does not set CodeViewDebugInfo, so the build produces no PDB; rebuild with Create Symbolic Debug Info";
        if (codeViewDebugInfo == false)
            return $"no PDB built: {vbp} has CodeViewDebugInfo=0; rebuild with Create Symbolic Debug Info";

        string outputFolder = ResolveOutputFolder(project.Path);
        string builtPdb = Path.Combine(outputFolder, pdbFileName);
        if (!File.Exists(builtPdb))
            return $"no PDB built: {pdbFileName} is not in the build output folder {outputFolder}, so the build did not produce it; rebuild with Create Symbolic Debug Info";

        return $"PDB not deployed: the build produced {builtPdb}, but {pdbFileName} is not in symbolSearchPath or beside the deployed DLL; redeploy the PDB with the COM+ tooling";
    }

    /// <summary>
    /// Returns the 1-based line numbers that continue a statement from the previous line (the line
    /// before ends with a space and a VB6 line-continuation underscore). Those lines have no line
    /// record of their own, so a breakpoint there may never fire. Comments, string literals and
    /// underscores without a preceding space are not continuations.
    /// </summary>
    public static IReadOnlyList<int> FindContinuedLines(IReadOnlyList<string> lines)
    {
        var targets = new List<int>();
        for (int i = 0; i < lines.Count - 1; i++)
        {
            if (IsContinuation(lines[i]))
                targets.Add(i + 2); // the physical line after lines[i], 1-based
        }
        return targets;
    }

    private static bool IsContinuation(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return false;
        if (line.TrimStart().StartsWith('\'') || RemStatement.IsMatch(line)) return false;

        bool inString = false;
        foreach (char c in line)
        {
            if (c == '"') inString = !inString;
            else if (c == '\'' && !inString) return false; // trailing comment: the "_" is not a continuation
        }
        if (inString) return false; // "_" inside an open string literal

        return ContinuationTail.IsMatch(line);
    }

    /// <summary>Appended to the Fast Code warning: names the continuation lines that may never fire.</summary>
    private static string ContinuationSuffix(string sourceFile)
    {
        IReadOnlyList<int> lines;
        try { lines = FindContinuedLines(File.ReadAllLines(sourceFile)); }
        catch { return string.Empty; }
        if (lines.Count == 0) return string.Empty;

        string shown = string.Join(", ", lines.Take(MaxListedContinuationLines));
        string more = lines.Count > MaxListedContinuationLines
            ? $", and {lines.Count - MaxListedContinuationLines} more"
            : string.Empty;
        return $" Continuation lines that may never fire (no line record of their own; a breakpoint there may stay unbound): {shown}{more}.";
    }

    public static DoctorReport Run(DoctorRequest request)
    {
        var checks = new List<DoctorCheck>();
        void Add(string name, string status, string detail) => checks.Add(new DoctorCheck(name, status, detail));

        var searchPaths = (request.SymbolSearchPath ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => { try { return Path.GetFullPath(p); } catch { return p; } })
            .ToList();

        string? dllPath = null;
        string? pdbPath = null;
        string? componentName = request.Component;
        Vb6ProjectInfo? project = null;
        bool? codeViewDebugInfo = null;

        if (searchPaths.Count == 0)
            Add("symbolSearchPath", Fail, "no symbolSearchPath: set the folder holding the deployed DLL and PDB");
        else if (searchPaths.All(p => !Directory.Exists(p)))
            Add("symbolSearchPath", Fail, $"none of the folders exist: {string.Join("; ", searchPaths)}");
        else
            Add("symbolSearchPath", Ok, string.Join("; ", searchPaths.Where(Directory.Exists)));

        if (!string.IsNullOrWhiteSpace(request.SourceFile))
        {
            if (!File.Exists(request.SourceFile))
            {
                Add("source", Fail, $"source file not found: {request.SourceFile}");
            }
            else
            {
                Add("source", Ok, request.SourceFile);
                var result = CreateResolver().Resolve(request.SourceFile, searchPaths, request.SourceFileMap, request.Line);
                if (result.Resolved && result.Selected is { } selected)
                {
                    componentName ??= selected.ComponentName;
                    dllPath = selected.ComponentDllPath;
                    pdbPath = selected.PdbPath;
                    Add("sourceToComponent", Ok,
                        $"{Path.GetFileName(request.SourceFile)} -> {selected.ComponentName} ({selected.MatchTier}), pdb {selected.PdbPath}");
                    if (request.Line is > 0 && !selected.HasRequestedLine)
                    {
                        if (selected.RequestedLineBinds)
                            Add("sourceLine", Ok, $"line {request.Line} has no code of its own; a breakpoint there {selected.LineBinding} (bindKind snapped)");
                        else
                            Add("sourceLine", Warn, $"line {request.Line} has no code and will stay pending: {selected.LineBinding} (comment/declaration line, or stale build)");
                    }
                }
                else
                {
                    Add("sourceToComponent", Fail, result.Reason);
                }

                project = Vb6ProjectInfo.FindFor(request.SourceFile);
                codeViewDebugInfo = project == null ? null : ReadProjectCodeViewDebugInfo(project.Path);
                if (project == null)
                {
                    Add("buildSettings", Warn, "no .vbp referencing this source was found near it; cannot confirm native/no-optimization build");
                }
                else if (project.IsNativeCode != true)
                {
                    Add("buildSettings", Fail, $"{Path.GetFileName(project.Path)} compiles to P-Code: there is no native code to break on. Rebuild with Compile to Native Code.");
                }
                else if (project.IsUnoptimized != true)
                {
                    // Fast Code (OptimizationType=0) also drops line records for statement continuations.
                    string continuation = project.OptimizationType == 0 ? ContinuationSuffix(request.SourceFile) : string.Empty;
                    Add("buildSettings", Warn, $"{Path.GetFileName(project.Path)} uses optimization {project.OptimizationType}: locals and parameters may live in registers and read wrong. Rebuild with No Optimization and Create Symbolic Debug Info.{continuation}");
                }
                else
                {
                    Add("buildSettings", Ok, $"{Path.GetFileName(project.Path)}: native code, no optimization");
                }

                if (project != null && !checks.Any(c => c.Name == "sourceToComponent" && c.Status == Ok))
                {
                    string expected = !string.IsNullOrWhiteSpace(project.ExeName)
                        ? project.ExeName!
                        : (project.Name ?? Path.GetFileNameWithoutExtension(project.Path)) + ".dll";
                    string expectedPdb = Path.ChangeExtension(expected, ".pdb");
                    bool hasDll = searchPaths.Any(r => File.Exists(Path.Combine(r, expected)));
                    bool hasPdb = searchPaths.Any(r => File.Exists(Path.Combine(r, expectedPdb)));
                    string? pdbExplanation = hasPdb ? null : DescribeMissingPdb(project, codeViewDebugInfo, expectedPdb);
                    // The explanation already says how to fix the PDB, so do not repeat the rebuild advice after it.
                    string advice = pdbExplanation != null
                        ? pdbExplanation + "; then redeploy with the COM+ tooling."
                        : "build it with native code, No Optimization and Create Symbolic Debug Info, then redeploy with the COM+ tooling.";
                    Add("expectedArtifacts", hasDll && hasPdb ? Warn : Fail,
                        $"{project.Name ?? Path.GetFileName(project.Path)} should deploy {expected} (found: DLL {(hasDll ? "yes" : "no")}, PDB {(hasPdb ? "yes" : "no")}) in symbolSearchPath; {advice}");
                }
            }
        }

        if (dllPath == null && !string.IsNullOrWhiteSpace(componentName))
        {
            dllPath = searchPaths.Select(r => Path.Combine(r, componentName)).FirstOrDefault(File.Exists);
            if (dllPath == null)
                Add("componentDll", Fail, $"{componentName} not found in symbolSearchPath");
        }

        if (dllPath != null)
        {
            if (!File.Exists(dllPath))
            {
                Add("componentDll", Fail, $"deployed DLL missing: {dllPath}");
            }
            else
            {
                Add("componentDll", Ok, dllPath);
                if (Vb6ModuleVerifier.IsVb6Component(dllPath, out string? reason))
                    Add("vb6Gate", Ok, "32-bit image importing MSVBVM60.DLL and exporting DllGetClassObject");
                else
                    Add("vb6Gate", Fail, $"not a VB6 component, debugger will refuse it: {reason}");

                var identity = PeCodeViewReader.ReadCodeViewIdentity(dllPath);
                if (identity.Kind == PeCodeViewKind.Nb10)
                {
                    // Keep the existing gate: only the configured symbol search path counts as deployed.
                    string pdbFileName = Path.GetFileName(identity.PdbName);
                    pdbPath ??= searchPaths
                        .Select(r => Path.Combine(r, pdbFileName))
                        .FirstOrDefault(File.Exists);
                    if (pdbPath == null)
                        Add("pdb", Fail, DescribeMissingPdb(project, codeViewDebugInfo, pdbFileName)
                            ?? $"DLL expects '{identity.PdbName}' but no such file is in symbolSearchPath");
                    else
                    {
                        var (valid, mismatch) = CodeViewIdentity.ValidatePair(pdbPath, dllPath);
                        Add("pdb", valid ? Ok : Fail, valid ? $"{pdbPath} matches the DLL (NB10 identity)" : $"stale or wrong PDB: {mismatch}");
                    }
                }
                else
                {
                    Add("pdb", Fail, identity.Kind == PeCodeViewKind.None
                        ? "DLL has no CodeView debug info: rebuild with Create Symbolic Debug Info"
                        : $"DLL carries {identity.Kind} CodeView, not the VB6 NB10 form");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ComPlusApplication) && !string.IsNullOrWhiteSpace(componentName))
        {
            try
            {
                var registration = new ComPlusApplicationCatalog().FindComponentRegistration(request.ComPlusApplication, componentName);
                if (registration == null)
                    Add("comPlusRegistration", Fail, $"{componentName} is not registered in COM+ application '{request.ComPlusApplication}'");
                else
                {
                    bool same = dllPath != null && string.Equals(Path.GetFullPath(registration.DllPath), Path.GetFullPath(dllPath), StringComparison.OrdinalIgnoreCase);
                    Add("comPlusRegistration", same || dllPath == null ? Ok : Warn,
                        same || dllPath == null
                            ? $"registered at {registration.DllPath}"
                            : $"registered at {registration.DllPath}, which differs from the debugged DLL {dllPath}");
                }
            }
            catch (Exception ex)
            {
                Add("comPlusRegistration", Warn, $"could not read the COM+ catalog (run elevated?): {ex.Message}");
            }
        }
        else if (string.IsNullOrWhiteSpace(request.ComPlusApplication))
        {
            Add("comPlusRegistration", Warn, "no comPlusApplication given; registration and activation were not checked");
        }

        string verdict = checks.Any(c => c.Status == Fail) ? "not-ready" : checks.Any(c => c.Status == Warn) ? "ready-with-warnings" : "ready";
        string next = checks.FirstOrDefault(c => c.Status == Fail)?.Detail
            ?? checks.FirstOrDefault(c => c.Status == Warn)?.Detail
            ?? "Start the vb6dbg session, then trigger the component.";
        return new DoctorReport(verdict, checks, next);
    }
}
