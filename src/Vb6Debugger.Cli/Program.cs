using System.Text;
using Vb6Debugger.Runtime.ComPlus;

namespace Vb6Debugger.Cli;

/// <summary>
/// vb6dbg entry point.
///
/// Usage:
///   vb6dbg locate &lt;component-dll&gt;             Show which dllhost.exe hosts the component
///   vb6dbg locate --wait &lt;component-dll&gt;       Poll until the component is activated
///   vb6dbg apps                                 List every running COM+ surrogate
///   vb6dbg pdb &lt;pdb-path&gt;                      Try to open a PDB with DIA and print summary
///   vb6dbg serve --dap | --mcp                  Run as a server (DAP / MCP) on stdin/stdout
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            Vb6Debugger.Core.Interop.TokenPrivileges.EnableDebugPrivilege();

            if (args.Length == 0) { PrintUsage(); return 2; }
            if (args[0] is "--version" or "-v" or "version") return ShowVersion();

            return args[0] switch
            {
                "locate" => await LocateAsync(args.Skip(1).ToArray()),
                "apps"   => ListApps(),
                "dbg-procs" => DebugProcs(),
                "pdb"    => InspectPdb(args.Skip(1).FirstOrDefault() ?? string.Empty),
                "pdb-lines" => InspectPdbLines(args.Skip(1).ToArray()),
                "pdb-rva" => PdbRva(args.Skip(1).ToArray()),
                "pdb-symbols" => PdbSymbols(args.Skip(1).ToArray()),
                "pdb-globals" => PdbGlobals(args.Skip(1).ToArray()),
                "repair" => Repair(args.Skip(1).ToArray()),
                "check-expression" => CheckExpression(args.Skip(1).ToArray()),
                "pdb-match" => MatchPdb(args.Skip(1).ToArray()),
                "doctor" => Doctor(args.Skip(1).ToArray()),
                "test-attach-dllhost" => await E2EHarness.RunAsync(args.Skip(1).ToArray()),
                "test-launch" => await E2EHarness.RunLaunchAsync(args.Skip(1).ToArray()),
                "serve"  => await ServeAsync(args.Skip(1).ToArray()),
                "help" or "-h" or "--help" => ShowHelp(),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"vb6dbg: {ex.Message}");
            return 1;
        }
    }

    private static int ShowHelp() { PrintUsage(); return 0; }

    /// <summary>Prints <c>vb6dbg &lt;version&gt;</c>; the version comes from Directory.Build.props, the same source the MCP server reports.</summary>
    private static int ShowVersion()
    {
        Console.WriteLine($"vb6dbg {Vb6Debugger.Core.ProductVersion.Current}");
        return 0;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"vb6dbg: unknown command '{cmd}'");
        PrintUsage();
        return 2;
    }

    private static int PrintUsage()
    {
        Console.WriteLine("""
            vb6dbg - native debugger for VB6 COM+ components

            Commands:
              locate [--wait <sec>] <component-dll>   Find the dllhost.exe hosting a component
              apps                                     List every running COM+ surrogate
              pdb <pdb-path>                           Open a VB6 PDB with DIA and print a summary
              pdb-lines <pdb> <source-file> [line]     Show line records for a source file in a PDB
              pdb-rva <pdb> <rva-hex>                  Resolve an RVA to its source file and line
              pdb-symbols <pdb> <name-part>            List the arguments and locals the PDB records for matching procedures
              check-expression <expression>            Check a breakpoint condition / watch expression for syntax errors (exit 0 = ok)
              pdb-match <dll> <pdb>                    Check that a DLL and PDB share a CodeView identity
              doctor [--source <file>] [--line <n>] [--component <dll>] [--symbols <dirs>] [--app <name>] [--json]
                                                       Preflight: can this source/component be debugged, and what to fix
              test-attach-dllhost <appid> <dll> [exp]  Spawn surrogate under debugger, patch export, report stops
              test-launch <client-exe> <dll> [exp]     Spawn client under debugger, patch export, report stops
              serve [--dap] [--mcp] [--journal <file>]  Run as a DAP/MCP server on stdin/stdout
                       --journal <file>   archive the last vb6/status + DAP journal snapshot here
              --version                                Print the vb6dbg version
              help                                     Show this help
            """);
        return 0;
    }

    private static async Task<int> LocateAsync(string[] args)
    {
        int timeoutSec = -1;
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--wait" when i + 1 < args.Length && int.TryParse(args[i + 1], out var t):
                    timeoutSec = t; i++; break;
                default:
                    positional.Add(args[i]);
                    break;
            }
        }

        if (positional.Count == 0)
        {
            Console.Error.WriteLine("vb6dbg locate: missing <component-dll>");
            return 2;
        }

        var resolver = new ComPlusTargetResolver();
        ComPlusTarget? target = timeoutSec <= 0
            ? resolver.Resolve(positional[0])
            : await resolver.ResolveWithRetryAsync(
                positional[0], TimeSpan.FromSeconds(timeoutSec));

        if (target == null)
        {
            Console.WriteLine($"No live dllhost.exe has '{positional[0]}' loaded.");
            Console.WriteLine("COM+ surrogates spawn with a random PID at activation time.");
            Console.WriteLine("Call the component from a client (or use --wait), then retry.");
            return 1;
        }

        Console.WriteLine($"Component loaded in pid {target.Process.ProcessId}");
        Console.WriteLine($"  command line : {target.Process.CommandLine}");
        Console.WriteLine($"  app id       : {target.Process.AppId}");
        Console.WriteLine($"  wow64        : {target.Process.IsWow64}");
        return 0;
    }

    private static int ListApps()
    {
        var locator = new ComPlusProcessLocator();
        var hosts = locator.GetRunningDllHosts();
        if (hosts.Count == 0)
        {
            Console.WriteLine("No running COM+ surrogates found.");
            return 0;
        }

        Console.WriteLine($"{hosts.Count} COM+ surrogate(s):");
        foreach (var h in hosts)
        {
            Console.WriteLine($"  pid {h.ProcessId,-6} wow64={h.IsWow64,-5} appid={h.AppId ?? "-",-38} modules={h.LoadedModules.Count}");
            Console.WriteLine($"    cmdline=[{h.CommandLine}]");
            foreach (var m in h.LoadedModules)
                Console.WriteLine($"      {m}");
        }
        return 0;
    }

    private static int DebugProcs()
    {
        // Only present in Debug builds; used to inspect PEB/command-line reads.
        int n = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("dllhost"))
        {
            n++;
            try
            {
                uint pid = (uint)p.Id;
                var loc = new ComPlusProcessLocator();
                string cmdLine = loc.DebugReadCommandLine(pid) ?? "(null)";
                Console.WriteLine($"pid {pid,-6} cmd=[{cmdLine}]");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"pid {p.Id,-6} ERROR {ex.Message}");
            }
        }
        Console.WriteLine($"{n} process(es) seen by GetProcessesByName");
        return 0;
    }

    private static int InspectPdb(string pdbPath)
    {
        if (string.IsNullOrWhiteSpace(pdbPath) || !File.Exists(pdbPath))
        {
            Console.Error.WriteLine("vb6dbg pdb: file not found");
            return 2;
        }

        using var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        try
        {
            // imagePath: resolved Image name is not needed for pure PDB inspection;
            // use the PDB's own base name as a stand-in.
            provider.Load(pdbPath, pdbPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"vb6dbg pdb: could not open PDB: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"PDB: {pdbPath}");
        Console.WriteLine($"  provider:  {provider.ProviderDll}");
        Console.WriteLine($"  load time: {provider.LoadTimings}");
        Console.WriteLine($"  msf2-line fallback: {provider.JgLineInfoSummary ?? "not detected (DIA already provides line data)"}");
        var functions = provider.EnumerateFunctions();
        Console.WriteLine($"  functions: {functions.Count}");

        int withLines = functions.Count(f => f.Lines.Count > 0);
        int lineRecords = functions.Sum(f => f.Lines.Count);
        Console.WriteLine($"  functions with line records: {withLines} of {functions.Count}");
        Console.WriteLine($"  total line records: {lineRecords}");

        Console.WriteLine("  sample functions (name / RVA / length / lines):");
        foreach (var f in functions.Take(8))
        {
            Console.WriteLine($"    {f.Name,-48} RVA=0x{f.RelativeVirtualAddress:X8} len={f.Size} lines={f.Lines.Count}");
        }

        string? firstSourceFile = functions.SelectMany(f => f.Lines).Select(l => Path.GetFileName(l.File)).FirstOrDefault(n => !string.IsNullOrEmpty(n));
        string probeFile = firstSourceFile ?? "Class1.cls";
        Console.WriteLine($"  alternate line queries ({probeFile}):");
        Console.WriteLine($"    {provider.ProbeAlternateLineQueries(probeFile)}");
        return 0;
    }

    private static int Doctor(string[] rawArgs)
    {
        bool json = rawArgs.Contains("--json");
        var args = rawArgs.Where(a => a != "--json").ToArray();
        string? source = null, component = null, symbols = null, app = null;
        int? line = null;
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            switch (args[i])
            {
                case "--source": source = args[i + 1]; break;
                case "--component": component = args[i + 1]; break;
                case "--symbols": symbols = args[i + 1]; break;
                case "--app": app = args[i + 1]; break;
                case "--line" when int.TryParse(args[i + 1], out var n): line = n; break;
                default:
                    Console.Error.WriteLine($"vb6dbg doctor: unknown option '{args[i]}'");
                    return 2;
            }
        }

        if (source == null && component == null)
        {
            Console.Error.WriteLine("vb6dbg doctor: give --source <file> and/or --component <dll>");
            return 2;
        }

        var report = Vb6Debugger.Dap.Vb6Doctor.Run(new Vb6Debugger.Dap.DoctorRequest(source, component, symbols, app, null, line));
        if (json)
        {
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                version = Vb6Debugger.Core.ProductVersion.Current,
                verdict = report.Verdict,
                checks = report.Checks.Select(c => new { name = c.Name, status = c.Status, detail = c.Detail }),
                nextAction = report.NextAction,
            }));
            return 0;
        }
        Console.WriteLine($"vb6dbg {Vb6Debugger.Core.ProductVersion.Current} doctor");
        foreach (var check in report.Checks)
            Console.WriteLine($"[{check.Status,-4}] {check.Name}: {check.Detail}");
        Console.WriteLine($"verdict: {report.Verdict}");
        Console.WriteLine($"next: {report.NextAction}");
        return report.Verdict == "not-ready" ? 1 : 0;
    }

    private static int MatchPdb(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("vb6dbg pdb-match: usage: pdb-match <dll> <pdb>");
            return 2;
        }

        var identity = Vb6Debugger.Symbols.PeCodeViewReader.ReadCodeViewIdentity(args[0]);
        Console.WriteLine($"DLL: {args[0]}");
        Console.WriteLine($"  codeview: {identity.Kind} pdb='{identity.PdbName}' sig=0x{identity.Signature:X8} guid={identity.Guid} age={identity.Age}");
        var (valid, reason) = Vb6Debugger.Symbols.CodeViewIdentity.ValidatePair(args[1], args[0]);
        Console.WriteLine(valid ? "  MATCH" : $"  MISMATCH: {reason}");
        return valid ? 0 : 1;
    }

    private static int PdbRva(string[] args)
    {
        if (args.Length < 2 || !File.Exists(args[0]) ||
            !uint.TryParse(args[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase),
                System.Globalization.NumberStyles.HexNumber, null, out uint rva))
        {
            Console.Error.WriteLine("vb6dbg pdb-rva: usage: pdb-rva <pdb-path> <rva-hex>");
            return 2;
        }

        using var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        provider.Load(args[0], args[0]);
        var found = provider.ResolveLineByRva(rva);
        Console.WriteLine(found is not { } line
            ? $"RVA 0x{rva:X}: no line"
            : $"RVA 0x{rva:X}: {line.File}:{line.Line} (line starts at 0x{line.Address.ToInt64():X})");
        return found == null ? 1 : 0;
    }

    private static int CheckExpression(string[] args)
    {
        string expression = string.Join(" ", args);
        string? problem = Vb6Debugger.Core.Evaluation.ExpressionEvaluator.Validate(expression);
        if (problem == null)
        {
            Console.WriteLine("ok");
            return 0;
        }
        Console.WriteLine(problem);
        return 1;
    }

    /// <summary>
    /// Puts back the original bytes where a debugger that died abruptly left INT3 patches in a target (from the patch journals in
    /// %LOCALAPPDATA%\vb6dbg\patches). A journal whose debugger is still running belongs to a live session and is left alone.
    /// </summary>
    private static int Repair(string[] args)
    {
        uint? pid = null;
        bool force = args.Contains("--force");
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == "--pid" && uint.TryParse(args[i + 1], out uint parsed)) pid = parsed;
        var results = Vb6Debugger.Core.Engine.PatchRepair.Run(pid, force);
        if (results.Count == 0) { Console.WriteLine("nothing to repair: no stale patch journal"); return 0; }
        foreach (var r in results) Console.WriteLine($"pid {r.TargetPid}: {r.Message}");
        return results.Any(r => r.Skipped > 0 && r.Restored == 0 && r.Message.Contains("could not")) ? 1 : 0;
    }

    /// <summary>Diagnostic: the standard-module variables the PDB records (name, kind, RVA, type).</summary>
    private static int PdbGlobals(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("vb6dbg pdb-globals: usage: pdb-globals <pdb-path>");
            return 2;
        }
        using var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        provider.Load(args[0], args[0]);
        foreach (var g in provider.EnumerateGlobalData())
        {
            Console.WriteLine($"{g.Name,-28} kind={g.DataKind} rva=0x{g.RelativeVirtualAddress:X} type={g.DataType} name={g.TypeName ?? "-"} deref={g.DerefCount} size={g.Size}");
            if (g.DataType == Vb6Debugger.Core.Model.Vb6DataType.Udt && g.TypeName != null && string.Equals(g.Name, g.TypeName, StringComparison.OrdinalIgnoreCase))
                foreach (var m in provider.FindDataMembersByName(g.TypeName))
                    Console.WriteLine($"    member {m.Name,-20} offset={m.Offset,4} type={m.DataType} name={m.TypeName ?? "-"} deref={m.DerefCount}");
        }
        return 0;
    }

    private static int PdbSymbols(string[] args)
    {
        if (args.Length < 2 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("vb6dbg pdb-symbols: usage: pdb-symbols <pdb-path> <procedure-name-part>");
            return 2;
        }

        using var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        provider.Load(args[0], args[0]);
        int matches = 0;
        foreach (var function in provider.EnumerateFunctions())
        {
            if (function.Name.IndexOf(args[1], StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            matches++;
            Console.WriteLine($"{function.Name}  rva=0x{function.RelativeVirtualAddress:X} size={function.Size} lines={function.Lines.Count}");
            if (args.Contains("--lines"))
                foreach (var line in function.Lines.OrderBy(l => l.Address.ToInt64()).ThenBy(l => l.Line))
                    Console.WriteLine($"  line  rva=0x{line.Address.ToInt64():X} {Path.GetFileName(line.File)}:{line.Line}");
            foreach (var p in provider.FindParametersByRva(function.RelativeVirtualAddress))
                Console.WriteLine($"  arg   {p.Name,-24} off={p.Offset,5} reg={(p.IsInRegister ? p.RegisterId.ToString() : "-")} type={p.DataType} name={p.TypeName ?? "-"} deref={p.DerefCount}");
            foreach (var l in provider.FindLocalsByRva(function.RelativeVirtualAddress))
                Console.WriteLine($"  local {l.Name,-24} off={l.Offset,5} reg={(l.IsInRegister ? l.RegisterId.ToString() : "-")} type={l.DataType} name={l.TypeName ?? "-"} deref={l.DerefCount}");
        }
        if (matches == 0)
            Console.Error.WriteLine($"vb6dbg pdb-symbols: no procedure name contains '{args[1]}'");
        return matches == 0 ? 1 : 0;
    }

    private static int InspectPdbLines(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("vb6dbg pdb-lines: usage: pdb-lines <pdb-path> <source-file> [line]");
            return 2;
        }

        string pdbPath = args[0];
        string sourceFile = args[1];
        int? requestedLine = args.Length >= 3 && int.TryParse(args[2], out var parsedLine) ? parsedLine : null;

        if (!File.Exists(pdbPath))
        {
            Console.Error.WriteLine($"vb6dbg pdb-lines: PDB not found: {pdbPath}");
            return 2;
        }

        using var provider = new Vb6Debugger.Symbols.Dia.DiaSymbolProvider();
        try
        {
            provider.Load(pdbPath, pdbPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"vb6dbg pdb-lines: could not open PDB: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"PDB: {pdbPath}");
        Console.WriteLine($"  provider:  {provider.ProviderDll}");
        Console.WriteLine($"  source:    {sourceFile}");

        var sourceFiles = provider.EnumerateSourceFiles();
        Console.WriteLine($"  source files in PDB: {sourceFiles.Count}");
        foreach (var f in sourceFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            bool isMatch = Vb6Debugger.Core.Symbols.Vb6PathNormalizer.AreSameSourceFile(f, sourceFile);
            Console.WriteLine($"    {(isMatch ? "MATCH" : "     ")}  {f}");
        }

        var lines = provider.FindLinesBySourceFile(sourceFile);
        Console.WriteLine($"  line records for '{Path.GetFileName(sourceFile)}': {lines.Count}");

        if (requestedLine is { } targetLine)
        {
            var match = provider.FindLineBySourceFileAndLine(sourceFile, targetLine);
            if (match != null)
            {
                Console.WriteLine($"  LINE {targetLine} => RVA=0x{match.Rva:X} in {match.FunctionName}");
                return 0;
            }

            Console.WriteLine($"  LINE {targetLine} NOT FOUND");
            var nearest = lines.OrderBy(l => Math.Abs(l.LineNumber - targetLine)).FirstOrDefault();
            if (nearest != null)
                Console.WriteLine($"  nearest record: line {nearest.LineNumber} RVA=0x{nearest.Rva:X} in {nearest.FunctionName}");
            Console.WriteLine("  REASON: PDB has no line record for this source file+line.");
            return 1;
        }

        foreach (var line in lines.OrderBy(l => l.LineNumber))
            Console.WriteLine($"  L{line.LineNumber,-6} RVA=0x{line.Rva:X8}  {line.FunctionName}");

        if (lines.Count == 0)
        {
            Console.WriteLine("  REASON: no line records found. The PDB may lack CodeView line");
            Console.WriteLine("          data for this source file (or the file does not exist).");
            return 1;
        }

        return 0;
    }

    private static async Task<int> ServeAsync(string[] args)
    {
        bool dap = args.Contains("--dap", StringComparer.OrdinalIgnoreCase);
        bool mcp = args.Contains("--mcp", StringComparer.OrdinalIgnoreCase);
        string? journalPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--journal", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                journalPath = args[i + 1];
        }

        if (dap)
        {
            using var cts = new CancellationTokenSource();
            RegisterConsoleCancellation(cts);

            using Stream stdin = Console.OpenStandardInput();
            using Stream stdout = Console.OpenStandardOutput();

            if (journalPath != null)
                Console.Error.WriteLine($"serve: journal archive -> {journalPath}");

            var adapter = new Vb6Debugger.Dap.Vb6DebugAdapter(stdin, stdout, cts.Token, journalPath);
            await adapter.RunAsync().ConfigureAwait(false);
            return 0;
        }
        if (mcp)
        {
            using var cts = new CancellationTokenSource();
            RegisterConsoleCancellation(cts);

            using Stream stdin = Console.OpenStandardInput();
            using Stream stdout = Console.OpenStandardOutput();

            // stdout carries MCP messages only: anything written through Console.Out goes to stderr.
            Console.SetOut(Console.Error);

            if (journalPath != null)
                Console.Error.WriteLine($"serve: journal archive -> {journalPath}");

            var server = new Vb6Debugger.Mcp.Vb6McpServer(stdin, stdout, cts.Token, journalPath);
            await server.RunAsync().ConfigureAwait(false);
            return 0;
        }

        Console.Error.WriteLine("vb6dbg serve: pick --dap or --mcp");
        return 2;
    }

    private static void RegisterConsoleCancellation(CancellationTokenSource cts)
    {
        if (!Environment.UserInteractive || Console.IsInputRedirected)
            return;

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    }
}