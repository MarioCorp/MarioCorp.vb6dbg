using System.Runtime.InteropServices;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Vb6Debugger.Symbols.Jg;

namespace Vb6Debugger.Symbols.Dia;

/// <summary>
/// Reads VB6-generated PDB files through Microsoft's DIA COM interfaces.
///
/// DIA (Debug Interface Access) is the SDK that VS2010-era debuggers used to
/// read legacy PDBs produced by the VB6 linker. This provider obtains a
/// data source by trying each known CLSID_DiaSource (msdia140..msdia90) and
/// finally falls back to NoRegCoCreate on a discovered msdia*.dll, so it
/// works even without any registered DIA installation.
///
/// Data read: function/procedure list, their RVAs, and RVA→line mappings —
/// exactly the information we need for breakpoint resolution and source
/// step display against VB6 native PDBs.
/// </summary>
public sealed class DiaSymbolProvider : ISymbolProvider
{
    // CLSID_DiaSource per VS version (public knowledge from DIA SDK).
    // Ordered by VB6-PDB compatibility: msdia100/msdia90 understand the legacy
    // CodeView PDB output of the VB6 linker; msdia110 (VS2015) was the last
    // version able to load them; msdia120/140 reject them (0x806D000C).
    private sealed record DiaModule(Guid Clsid, string DllName);

    private static readonly DiaModule[] LegacyDia =
    {
        new(Guid.Parse("B86AE24D-BF2F-4AC9-B5A2-34B14E4CE11D"), "msdia100.dll"), // VS2010
        new(Guid.Parse("4C41678E-887B-4365-A09E-925D28DB33C2"), "msdia90.dll"),  // VS2008
        new(Guid.Parse("761D3BCD-1304-41D5-94E8-EAC54E4AC172"), "msdia110.dll")  // VS2015
    };

    private static readonly DiaModule[] NewerDia =
    {
        new(Guid.Parse("3BFCEA48-620F-4B6B-81F7-B9AF75454C7D"), "msdia120.dll"), // VS2013
        new(Guid.Parse("E6756135-1E65-4D17-8576-610761398C3C"), "msdia140.dll")  // VS2017+
    };private static readonly Guid IidIdiaDataSource = Guid.Parse("79F1BB5F-B66E-48E5-B6A9-1545C323CA3D");

    private IDiaDataSource? _source;
    private LegacyDiaSession? _session;
    private IDiaSymbol? _globalScope;
    private bool _loaded;

    private JgLineIndex? _jg;
    private IReadOnlyList<FunctionSymbol>? _cachedAllFunctions;

    private static readonly uint[] SegmentBaseCandidates = { 0x1000, 0x0000, 0x0400, 0x2000, 0x3000 };

    public bool IsLoaded => _loaded;

    public string? ProviderDll { get; private set; }
    public string? PdbPath { get; private set; }

    public string? JgLineInfoSummary
    {
        get
        {
            if (_jg == null) return null;
            return $"{_jg.Lines.Count} line records across {_jg.SourceFiles.Count} source files";
        }
    }

    public void Load(string imagePath, string? pdbPath)
    {
        if (string.IsNullOrEmpty(pdbPath) || !File.Exists(pdbPath))
            throw new FileNotFoundException($"PDB not found: {pdbPath}");

        PdbPath = pdbPath;
        var phase = System.Diagnostics.Stopwatch.StartNew();
        _source = CreateDataSource();
        long createMs = phase.ElapsedMilliseconds; phase.Restart();

        int hr = _source.loadDataFromPdb(pdbPath);
        long loadMs = phase.ElapsedMilliseconds; phase.Restart();
        if (hr != 0)
        {
            // 0x806D000C => invalid/incompatible PDB
            throw new InvalidOperationException(
                $"loadDataFromPdb('{pdbPath}') failed HRESULT 0x{hr:X8}. " +
                "This is typical for legacy VB6 PDBs when only msdia140 is registered. " +
                "Install/register a VS2010-era DIA (msdia100.dll) alongside and retry.");
        }

        _session = OpenSession();
        if (_session == null)
            throw new InvalidOperationException("openSession returned no session.");

        _session.get_globalScope(out _globalScope);
        _loaded = _globalScope != null;
        long sessionMs = phase.ElapsedMilliseconds; phase.Restart();
        // PDB signature/age are not read here: getting them requires the
        // get_guid/get_age vtable slots of IDiaSymbol, which are not part of
        // the minimal interop surface. Identity validation is instead performed
        // via IDiaDataSource::loadAndValidateDataFromPdb (see LoadValidated),
        // which compares against the executable's CodeView identity directly.
        LoadJgFallback(pdbPath);
        LoadTimings = $"createDataSource={createMs}ms loadDataFromPdb={loadMs}ms openSession={sessionMs}ms jgFallback={phase.ElapsedMilliseconds}ms";
    }

    /// <summary>Where the last <see cref="Load"/> spent its time (diagnostics).</summary>
    public string LoadTimings { get; private set; } = string.Empty;

    /// <summary>
    /// Load a PDB and validate it against the executable identity produced by
    /// <see cref="PeCodeViewReader"/>. Uses IDiaDataSource::loadAndValidateDataFromPdb,
    /// which compares the PDB's own signature+age against the supplied values.
    /// Returns the rejection reason when the PDB does not match, otherwise null.
    /// </summary>
    public string? LoadValidated(string imagePath, string? pdbPath,
        PeCodeViewIdentity identity, string? expectedPdbName = null)
    {
        if (string.IsNullOrEmpty(pdbPath) || !File.Exists(pdbPath))
            return $"PDB not found: {pdbPath}";
        if (identity.Kind == PeCodeViewKind.None)
            return $"no CodeView debug directory in image: {imagePath}";
        if (expectedPdbName != null &&
            !string.Equals(expectedPdbName, Path.GetFileName(pdbPath), StringComparison.OrdinalIgnoreCase))
            return $"image refers to '{expectedPdbName}' but candidate PDB is '{Path.GetFileName(pdbPath)}'";

        PdbPath = pdbPath;
        _source = CreateDataSource();

        Guid guid = identity.Guid;
        int hr = _source.loadAndValidateDataFromPdb(pdbPath, ref guid, identity.Signature, identity.Age);
        if (hr != 0)
        {
            string hrDesc = hr is unchecked((int)0x806D0002) or unchecked((int)0x806D0003)
                ? " (identity mismatch)" : "";
            return $"identity check failed for '{Path.GetFileName(pdbPath)}' against image '{imagePath}': " +
                   $"HRESULT 0x{hr:X8}{hrDesc}";
        }

        _session = OpenSession();
        if (_session == null)
            return "openSession returned no session.";

        _session.get_globalScope(out _globalScope);
        _loaded = _globalScope != null;
        LoadJgFallback(pdbPath);
        return _loaded ? null : "openSession produced no global scope.";
    }

    private void LoadJgFallback(string pdbPath)
    {
        try
        {
            _jg = JgLineIndex.TryLoad(pdbPath);
        }
        catch (Exception)
        {
            _jg = null;
        }
    }

    private static DiaModule? _knownGoodModule;

    private IDiaDataSource CreateDataSource()
    {
        // 0) The DLL that worked last time. Searching for it is expensive (see FindMsDiaDlls) and the
        //    answer does not change while the process runs.
        if (_knownGoodModule is { } known && TryPrivateCreate(known, out var cached))
        {
            ProviderDll = $"private:{known.DllName}";
            return cached;
        }

        // 1) Privately activate an unregistered msdia*.dll. Legacy builds may
        //    expose either NoRegCoCreate or the standard DllGetClassObject.
        foreach (var dll in FindMsDiaDlls())
        {
            if (TryPrivateCreate(dll, out var ds))
            {
                _knownGoodModule = dll;
                ProviderDll = $"private:{dll.DllName}";
                return ds;
            }
        }

        // 2) Registered legacy DIA engines (most VB6-compatible first).
        foreach (var dll in LegacyDia)
        {
            if (TryCreateRegistered(dll.Clsid, out var ds)) return ds;
        }

        // 3) Newer registered engines (msdia120/140) — almost certainly fail on
        //    legacy VB6 PDBs, but produce the canonical informative error.
        foreach (var dll in NewerDia)
        {
            if (TryCreateRegistered(dll.Clsid, out var ds)) return ds;
        }

        throw new InvalidOperationException(
            "No DIA data source is available. Install a DIA SDK (Visual Studio component) " +
            "or drop msdia100.dll (VS2010 DIA SDK, redistributable per VS license terms) " +
            "into the vb6dbg diagnostics directory.");
    }

    private bool TryCreateRegistered(Guid clsid, out IDiaDataSource ds)
    {
        ds = null!;
        try
        {
            var type = Type.GetTypeFromCLSID(clsid);
            if (type != null && Activator.CreateInstance(type) is IDiaDataSource instance)
            {
                ProviderDll = $"registered:{{{clsid}}}";
                ds = instance;
                return true;
            }
        }
        catch (Exception ex) when (ex is COMException or FileNotFoundException)
        {
            // keep trying older DIA
        }
        return false;
    }

    private static bool TryPrivateCreate(DiaModule dll, out IDiaDataSource ds)
    {
        ds = null!;
        try
        {
            using var loader = new NoRegDiaLoader(dll.DllName);
            ds = loader.CreateDataSource(dll.Clsid, IidIdiaDataSource);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            return false;
        }
    }

    private LegacyDiaSession OpenSession()
    {
        int hr = _source!.openSession(out var sessionPtr);
        if (hr != 0)
            throw new InvalidOperationException($"openSession failed HRESULT 0x{hr:X8}.");
        if (sessionPtr == IntPtr.Zero)
            throw new InvalidOperationException("openSession returned a null session pointer.");

        try
        {
            return LegacyDiaSession.FromPointer(sessionPtr);
        }
        catch
        {
            Marshal.Release(sessionPtr);
            throw;
        }
    }

    public FunctionSymbol? FindFunctionByRva(ulong rva)
    {
        EnsureLoaded();
        var sym = FindFunctionSymbolByRva(rva);
        return sym == null ? null : ToFunctionSymbol(sym);
    }

    /// <summary>
    /// Resolve the DIA function symbol containing <paramref name="rva"/>. The direct
    /// DIA lookup may miss the post-INT3 address (entry + 1), so unless it returns a
    /// function symbol we scan every compiland's functions and select the narrowest
    /// range [start, start + size) that covers the RVA.
    /// </summary>
    private IDiaSymbol? FindFunctionSymbolByRva(ulong rva)
    {
        if (rva > uint.MaxValue) return null;

        IDiaSymbol? direct = null;
        if (_session!.findSymbolByRVA((uint)rva, SymTagEnum.SymTagFunction, out direct) == 0 && direct != null)
            return direct;

        var globalScope = _globalScope!;
        var session = _session!;
        IDiaSymbol? best = null;
        ulong bestSpan = ulong.MaxValue;
        if (session.findChildren(globalScope, SymTagEnum.SymTagCompiland, null!, 0, out var compsObj) == 0)
        {
            var comps = (IDiaEnumSymbols)compsObj;
            int cCount = 0;
            comps.get_Count(ref cCount);
            for (long i = 0; i < cCount; i++)
            {
                comps.Item((uint)i, out var compiland);
                if (compiland == null) continue;
                if (session.findChildren(compiland, SymTagEnum.SymTagFunction, null!, 0, out var funcsObj) != 0) continue;
                var funcs = (IDiaEnumSymbols)funcsObj;
                int fCount = 0;
                funcs.get_Count(ref fCount);
                for (long j = 0; j < fCount; j++)
                {
                    funcs.Item((uint)j, out var funcSym);
                    if (funcSym == null) continue;

                    uint start = 0;
                    ulong length = 0;
                    if (funcSym.get_relativeVirtualAddress(ref start) != 0) continue;
                    if (rva < start) continue;
                    if (funcSym.get_length(ref length) != 0 || length == 0) continue;
                    ulong end = start + length;
                    if (rva >= end) continue;

                    ulong span = end - rva;
                    if (span < bestSpan)
                    {
                        bestSpan = span;
                        best = funcSym;
                    }
                }
            }
        }
        return best;
    }

    public SourceLocation? ResolveLineByRva(ulong rva)
    {
        EnsureLoaded();
        var jgLine = JgResolveLineByRva(rva);
        if (jgLine != null || UseBuiltInLineReaderOnly) return jgLine;

        if (_session!.findLinesByRVA((uint)rva, 0, out var enumLinesObj) != 0 &&
            _session.findLinesByRVA((uint)rva, 1, out enumLinesObj) != 0)
            return JgResolveLineByRva(rva);

        var enumLines = (IDiaEnumLineNumbers)enumLinesObj;
        int count = 0;
        enumLines.get_Count(ref count);
        if (count == 0) return JgResolveLineByRva(rva);

        var buffer = new IDiaLineNumber[1];
        uint fetched = 0;
        enumLines.Next(1, buffer, ref fetched);
        if (fetched == 0 || buffer[0] == null) return null;

        var line = buffer[0];
        uint lineNumber = 0;
        line.get_lineNumber(ref lineNumber);
        uint rvaVal = 0;
        line.get_relativeVirtualAddress(ref rvaVal);
        IDiaSourceFile? sourceFile = null;
        line.get_sourceFile(out sourceFile);
        string file = sourceFile?.get_fileName(out var name) == 0 ? name : string.Empty;
        if (string.IsNullOrEmpty(file)) return JgResolveLineByRva(rva);
        return new SourceLocation(file, (int)lineNumber, new IntPtr((long)rvaVal));
    }

    private SourceLocation? JgResolveLineByRva(ulong rva)
    {
        if (_jg == null || rva == 0 || rva > uint.MaxValue) return null;

        // Each module stream has its own segment base, so entries from unrelated streams can land on
        // or just below any RVA. Trust only the line window of the function that contains the RVA,
        // read with the same base selection JgReadLines uses for function line lists.
        var function = FindFunctionByRva(rva);
        if (function == null || function.Size <= 0) return null;

        SourceLocation? best = null;
        foreach (var location in JgReadLines((uint)function.RelativeVirtualAddress, (ulong)function.Size, function.Name))
        {
            long address = location.Address.ToInt64();
            if (address > (long)rva) continue;
            if (best == null || address > best.Value.Address.ToInt64()) best = location;
        }
        return best;
    }

    public FunctionSymbol? FindFunctionByName(string name)
        => EnumerateFunctions().FirstOrDefault(f =>
            string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Find all line records for a given source file, returning them as
    /// (lineNumber, rva, function name) tuples. This is the core diagnostic
    /// query for verifying whether a VB6 PDB contains usable source-line data.
    /// </summary>
    public IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile)
    {
        EnsureLoaded();
        var result = new List<SourceLineRecord>();
        string targetBasename = Path.GetFileName(sourceFile);

        if (_jg != null)
        {
            bool anyMatchedJg = _jg.Lines.Any(l =>
                string.Equals(Path.GetFileName(l.SourceFile), targetBasename, StringComparison.OrdinalIgnoreCase) ||
                Vb6PathNormalizer.AreSameSourceFile(l.SourceFile, sourceFile));
            if (!anyMatchedJg)
                return result;
        }

        foreach (var fn in EnumerateFunctions())
        {
            foreach (var line in fn.Lines)
            {
                string lineBasename = Path.GetFileName(line.File);
                if (string.Equals(lineBasename, targetBasename, StringComparison.OrdinalIgnoreCase) ||
                    Vb6PathNormalizer.AreSameSourceFile(line.File, sourceFile))
                {
                    result.Add(new SourceLineRecord
                    {
                        SourceFile = line.File,
                        LineNumber = line.Line,
                        Rva = (uint)line.Address.ToInt64(),
                        FunctionName = fn.Name,
                        FunctionRva = (uint)fn.RelativeVirtualAddress,
                    });
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Find the specific line record for a source file and line number.
    /// Returns null when the PDB has no matching record.
    /// </summary>
    public SourceLineRecord? FindLineBySourceFileAndLine(string sourceFile, int lineNumber)
    {
        return FindLinesBySourceFile(sourceFile)
            .FirstOrDefault(l => l.LineNumber == lineNumber);
    }

    /// <summary>
    /// Probe the alternate DIA line-query paths (findLinesByName /
    /// findLinesByLinenum) for a source file. Used to determine whether a PDB
    /// contains line data that findLinesByRVA cannot reach. Returns a
    /// descriptive string for diagnostics.
    /// </summary>
    public string ProbeAlternateLineQueries(string sourceFile)
    {
        EnsureLoaded();
        string basename = Path.GetFileName(sourceFile);
        var report = new System.Text.StringBuilder();

        try
        {
            int hr = _session!.findLinesByName(basename, 2 /*nsCaseInsensitive*/, _globalScope!, out var byNameObj);
            int byNameCount = byNameObj is IDiaEnumLineNumbers byName ? (CountLines(byName)) : 0;
            report.Append($"findLinesByName('{basename}') hr=0x{hr:X8} count={byNameCount}; ");
        }
        catch (Exception ex)
        {
            report.Append($"findLinesByName failed: {ex.Message}; ");
        }

        try
        {
            int hr = _session!.findLinesByName(basename, 0 /*nsNone*/, _globalScope!, out var byNameObj);
            int byNameCount = byNameObj is IDiaEnumLineNumbers byName ? (CountLines(byName)) : 0;
            report.Append($"findLinesByName('{basename}',nsNone) hr=0x{hr:X8} count={byNameCount}; ");
        }
        catch (Exception ex)
        {
            report.Append($"findLinesByName(nsNone) failed: {ex.Message}; ");
        }

        // Try per-compiland findLinesByLinenum(null file) over each compiland:
        // the documented way to enumerate ALL line numbers in a compiland.
        if (_session!.findChildren(_globalScope!, SymTagEnum.SymTagCompiland, null!, 0, out var compsObj) == 0 &&
            compsObj is IDiaEnumSymbols comps)
        {
            long allLines = 0;
            int cCount = 0;
            comps.get_Count(ref cCount);
            var sweep = new System.Text.StringBuilder();
            for (long i = 0; i < cCount; i++)
            {
                comps.Item((uint)i, out var compiland);
                if (compiland == null) continue;
                try
                {
                    int hr = _session!.findLinesByLinenum(compiland, null!, 0, 0, out var linesObj);
                    int n = linesObj is IDiaEnumLineNumbers lines ? CountLines(lines) : 0;
                    allLines += n;
                    if (hr != 0) sweep.Append($"C{i}hr=0x{hr:X8}; ");
                }
                catch (Exception)
                {
                    sweep.Append($"C{i}EX; ");
                }
            }
            report.Append($"lineSweep(compilands={cCount}) total={allLines} {sweep}");
            if (allLines > 0)
            {
                var samples = new System.Text.StringBuilder();
                for (long i = 0; i < cCount; i++)
                {
                    comps.Item((uint)i, out var compiland);
                    if (compiland == null) continue;
                    var detail = new System.Text.StringBuilder();
                    try
                    {
                        int hr = _session!.findLinesByLinenum(compiland, null!, 0, 0, out var linesObj);
                        if (hr == 0 && linesObj is IDiaEnumLineNumbers lines)
                        {
                            CountLinesSlow(lines, ln =>
                            {
                                if (detail.Length < 400)
                                {
                                    uint l = 0; ulong va = 0; uint rva = 0; uint sec = 0; uint off = 0;
                                    try
                                    {
                                        ln.get_lineNumber(ref l);
                                        ln.get_addressSection(ref sec);
                                        ln.get_addressOffset(ref off);
                                        ln.get_virtualAddress(ref va);
                                        ln.get_relativeVirtualAddress(ref rva);
                                        string file = "?";
                                        try
                                        {
                                            ln.get_sourceFile(out var sf);
                                            if (sf != null) sf.get_fileName(out file);
                                        }
                                        catch { }
                                        detail.Append($"L{l}(rva=0x{rva:X} va=0x{va:X} {System.IO.Path.GetFileName(file)}) ");
                                    }
                                    catch { }
                                }
                            });
                        }
                    }
                    catch { }
                    if (detail.Length > 0) samples.Append($"C{i}: {detail}; ");
                }
                report.Append($" samples: {samples}");
            }
        }

        return report.ToString();
    }

    private static int CountLines(IDiaEnumLineNumbers lines)
    {
        int count = 0;
        lines.get_Count(ref count);
        return count;
    }

    private static int CountLinesSlow(IDiaEnumLineNumbers lines, Action<IDiaLineNumber> inspect)
    {
        int count = 0;
        lines.get_Count(ref count);
        for (long i = 0; i < count; i++)
        {
            lines.Item((uint)i, out var ln);
            if (ln != null) inspect(ln);
        }
        return count;
    }

    private static int CountSymbols(IDiaEnumSymbols symbols)
    {
        int count = 0;
        symbols.get_Count(ref count);
        return count;
    }

    /// <summary>
    /// List every distinct source file referenced in the PDB.
    /// </summary>
    public IReadOnlyList<string> EnumerateSourceFiles()
    {
        EnsureLoaded();
        if (_jg is { SourceFiles.Count: > 0 })
            return _jg.SourceFiles;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fn in EnumerateFunctions())
        {
            foreach (var line in fn.Lines)
            {
                if (!string.IsNullOrWhiteSpace(line.File))
                    seen.Add(line.File);
            }
        }
        return seen.ToList();
    }

    public IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null)
    {
        EnsureLoaded();
        if (prefix == null && _cachedAllFunctions != null)
            return _cachedAllFunctions;

        var result = new List<FunctionSymbol>();
        var session = _session!;
        var globalScope = _globalScope!;
        // Query all compilands' functions via global findChildren-like traversal.
        if (session.findChildren(globalScope, SymTagEnum.SymTagCompiland, null!, 0, out var compsObj) == 0)
        {
            var comps = (IDiaEnumSymbols)compsObj;
            int cCount = 0;
            comps.get_Count(ref cCount);
            for (long i = 0; i < cCount; i++)
            {
                comps.Item((uint)i, out var compiland);
                if (compiland == null) continue;
                if (session.findChildren(compiland, SymTagEnum.SymTagFunction, null!, 0, out var funcsObj) == 0)
                {
                    var funcs = (IDiaEnumSymbols)funcsObj;
                    int fCount = 0;
                    funcs.get_Count(ref fCount);
                    for (long j = 0; j < fCount; j++)
                    {
                        funcs.Item((uint)j, out var funcSym);
                        if (funcSym == null) continue;
                        var fs = ToFunctionSymbol(funcSym);
                        if (fs == null) continue;
                        if (prefix == null || fs.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            result.Add(fs);
                    }
                }
            }
        }
        if (prefix == null)
            _cachedAllFunctions = result;
        return result;
    }

    private FunctionSymbol? ToFunctionSymbol(IDiaSymbol sym)
    {
        string name = string.Empty;
        sym.get_name(out name);
        uint rva = 0;
        sym.get_relativeVirtualAddress(ref rva);
        ulong length = 0;
        sym.get_length(ref length);
        return new FunctionSymbol
        {
            Name = name ?? string.Empty,
            RelativeVirtualAddress = rva,
            Size = (int)Math.Min(length, int.MaxValue),
            Lines = ReadLines(rva, length, name)
        };
    }

    /// <summary>Diagnostic: <c>VB6DBG_DIA_TRACE=1</c> logs every native line lookup before it runs (a native fault leaves no managed trace).</summary>
    private static readonly bool DiaTrace = Environment.GetEnvironmentVariable("VB6DBG_DIA_TRACE") == "1";

    /// <summary>
    /// Where line records come from. <c>auto</c> (default): the built-in legacy-PDB reader whenever it could parse the PDB (every VB6
    /// component's PDB), the native DIA call only for a PDB it could not parse. The native call is the risk: on some VB6 PDBs
    /// (a procedure with an empty body, 9 bytes of code) <c>msdia100!findLinesByRVA</c> faults inside the DLL, which no managed code can
    /// catch and which would end the debug session with patches left in the target. The built-in reader gave exactly the same
    /// records as DIA on every function of every VB6 PDB it was compared on. <c>jg</c>: built-in reader only. <c>dia</c>: DIA only
    /// (diagnostics).
    /// </summary>
    private static readonly string LineSourceMode = Environment.GetEnvironmentVariable("VB6DBG_LINE_SOURCE")?.ToLowerInvariant() ?? "auto";

    private bool UseBuiltInLineReaderOnly => LineSourceMode == "jg" || (LineSourceMode != "dia" && _jg != null);

    private IReadOnlyList<SourceLocation> ReadLines(uint rva, ulong length, string? functionName = null)
    {
        if (rva == 0) return Array.Empty<SourceLocation>();
        if (UseBuiltInLineReaderOnly) return JgReadLines(rva, length, functionName);

        uint count = length == 0
            ? 1u
            : (uint)Math.Min(length, uint.MaxValue);

        if (DiaTrace) Console.Error.WriteLine($"[dia] findLinesByRVA rva=0x{rva:X} count={count} function={functionName}");
        if (_session!.findLinesByRVA(rva, count, out var linesObject) != 0 ||
            linesObject is not IDiaEnumLineNumbers lines)
            return JgReadLines(rva, length, functionName);

        int total = 0;
        lines.get_Count(ref total);
        if (total <= 0) return JgReadLines(rva, length, functionName);

        var result = new List<SourceLocation>((int)Math.Min(total, 4096));
        for (uint index = 0; index < total; index++)
        {
            if (lines.Item(index, out var line) != 0 || line == null) continue;

            uint lineNumber = 0;
            uint lineRva = 0;
            if (line.get_lineNumber(ref lineNumber) != 0 ||
                line.get_relativeVirtualAddress(ref lineRva) != 0)
                continue;

            if (line.get_sourceFile(out var sourceFile) != 0 || sourceFile == null) continue;
            if (sourceFile.get_fileName(out var fileName) != 0 || string.IsNullOrWhiteSpace(fileName)) continue;

            var location = new SourceLocation(fileName, (int)lineNumber, new IntPtr(lineRva));
            if (!result.Contains(location)) result.Add(location);
        }

        return result;
    }

    private IReadOnlyList<SourceLocation> JgReadLines(uint rva, ulong length, string? functionName = null)
    {
        if (_jg == null || rva == 0) return Array.Empty<SourceLocation>();
        long end = (long)rva + (long)length;

        // Each module stream (one per source file) is laid out under its own 32-bit segment base, so a record of another file's
        // stream can land inside this function's address window under some base. A procedure lives in exactly ONE source file,
        // so the candidates are grouped by file and only one file's records are kept: the file named like the function's own
        // module ("Class::Proc" -> Class.cls) when it has any record in the window, otherwise the file/base with the most
        // records. Mixing files made a line number of another class a second candidate for a breakpoint ("ambiguous", pending).
        string? ownModule = functionName != null && functionName.IndexOf("::", StringComparison.Ordinal) is var cut and > 0
            ? functionName[..cut] : null;

        List<SourceLocation>? best = null;
        bool bestOwn = false;
        int bestExact = -1;
        int bestHits = 0;
        foreach (uint segBase in SegmentBaseCandidates)
        {
            var byFile = new Dictionary<string, (List<SourceLocation> Matched, int Exact)>(StringComparer.OrdinalIgnoreCase);
            foreach (var lg in _jg.Lines)
            {
                long abs = (long)lg.SegmentOffset + segBase;
                if (abs < rva || abs >= end) continue;
                string key = Path.GetFileName(lg.SourceFile);
                if (!byFile.TryGetValue(key, out var entry)) entry = (new List<SourceLocation>(), 0);
                if (abs == (long)rva) entry.Exact++;
                var loc = new SourceLocation(lg.SourceFile, lg.LineNumber, new IntPtr(abs));
                if (!entry.Matched.Contains(loc)) entry.Matched.Add(loc);
                byFile[key] = entry;
            }

            foreach (var (file, (matched, exact)) in byFile)
            {
                bool own = ownModule != null &&
                           string.Equals(Path.GetFileNameWithoutExtension(file), ownModule, StringComparison.OrdinalIgnoreCase);
                if (best == null ||
                    (own && !bestOwn) ||
                    (own == bestOwn && (exact > bestExact || (exact == bestExact && matched.Count > bestHits))))
                {
                    best = matched;
                    bestOwn = own;
                    bestExact = exact;
                    bestHits = matched.Count;
                }
            }
        }
        return best ?? (IReadOnlyList<SourceLocation>)Array.Empty<SourceLocation>();
    }

    private void EnsureLoaded()
    {
        if (!_loaded || _session == null || _globalScope == null)
            throw new InvalidOperationException("Symbol provider is not loaded.");
    }

    /// <summary>
    /// Ordered search for an available legacy msdia*.dll to use with
    /// NoRegCoCreate. Returns full-path candidates most compatible with VB6
    /// PDBs first (msdia100, msdia90, then msdia110+). Search roots are the
    /// vs6dbg app directory (drop a copy there for portability) and any
    /// Visual Studio / DIA SDK install on the machine.
    /// </summary>
    /// <summary>
    /// Candidate DIA DLLs, cheapest first. Lazy on purpose: the caller stops at the first one that
    /// loads, so the recursive Program Files scan at the end runs only when nothing cheaper works. Built
    /// eagerly, it ran for every provider creation and cost about 6 seconds with security software.
    /// </summary>
    private static IEnumerable<DiaModule> FindMsDiaDlls()
    {
        var names = new[] { "msdia100.dll", "msdia90.dll", "msdia110.dll" };

        // Targeted VS install paths first (fast), then a recursive scan.
        var roots = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "diag", "dia")
        };
        var targeted = new[]
        {
            @"Microsoft Visual Studio\10.0\DIA SDK\bin",
            @"Microsoft Visual Studio 10.0\DIA SDK\bin",
            @"Microsoft Visual Studio 9.0\Common7\Packages\Debugger",
            @"Microsoft Visual Studio\Common7\Packages\Debugger",
        };
        roots.AddRange(rootedTargets(targeted));

        foreach (var name in names)
        {
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                string candidate = Path.Combine(root, name);
                if (File.Exists(candidate))
                    yield return NewModule(name, Path.GetFullPath(candidate));
            }
        }

        // Deep scan as a last resort (find msdia100.dll anywhere under Program Files).
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                 })
        {
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            foreach (var name in names)
            {
                string? hit = null;
                try
                {
                    hit = Directory.EnumerateFiles(root, name, SearchOption.AllDirectories).FirstOrDefault();
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // keep scanning other roots
                }
                if (hit != null) yield return NewModule(name, hit);
            }
        }

        DiaModule NewModule(string name, string path)
        {
            var clsid = LegacyDia.First(m => m.DllName == name).Clsid;
            return new DiaModule(clsid, Path.GetFullPath(path));
        }
    }

    private static IEnumerable<string> rootedTargets(string[] relative)
    {
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var r in relative)
        {
            if (!string.IsNullOrEmpty(pf86)) yield return Path.Combine(pf86, r);
            if (!string.IsNullOrEmpty(pf)) yield return Path.Combine(pf, r);
        }
    }

    public void Dispose()
    {
        _session?.Dispose();
        foreach (var obj in new object?[] { _globalScope, _source })
        {
            if (obj != null)
            {
                try { Marshal.ReleaseComObject(obj); }
                catch { /* already released or disappearing object */ }
            }
        }
        _globalScope = null;
        _source = null;
        _loaded = false;
    }

    // ---- parameter / local / data-member location queries ------------------

    public IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva)
    {
        if (_session == null || rva == 0) return Array.Empty<ParameterSymbol>();
        IDiaSymbol? funcSym = FindFunctionSymbolByRva(rva);
        if (funcSym == null) return Array.Empty<ParameterSymbol>();
        return ReadParameterSymbols(funcSym);
    }

    public IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva)
    {
        if (_session == null || rva == 0) return Array.Empty<LocalSymbol>();
        IDiaSymbol? funcSym = FindFunctionSymbolByRva(rva);
        if (funcSym == null) return Array.Empty<LocalSymbol>();
        return ReadLocalSymbols(funcSym);
    }

    public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName)
    {
        if (_session == null || string.IsNullOrWhiteSpace(typeName))
            return Array.Empty<DataMemberSymbol>();

        var global = GetGlobalScope();
        if (global == null) return Array.Empty<DataMemberSymbol>();

        _session.findChildren(global, SymTagEnum.SymTagUDT, typeName, 0, out var enumObj);

        IDiaSymbol? udtSym = null;
        if (enumObj is IDiaEnumSymbols udtEnum)
        {
            int udtCount = 0;
            udtEnum.get_Count(ref udtCount);
            if (udtCount > 0)
                udtEnum.Item(0, out udtSym);
            Marshal.ReleaseComObject(udtEnum);
        }

        udtSym ??= FindMatchingUdt(global, typeName);
        if (udtSym == null) return Array.Empty<DataMemberSymbol>();

        try
        {
            var members = ReadDataMemberSymbols(udtSym);
            if (members.Count > 0) return members;
        }
        finally
        {
            Marshal.ReleaseComObject(udtSym);
        }

        udtSym = FindMatchingUdt(global, typeName);
        if (udtSym == null) return Array.Empty<DataMemberSymbol>();
        try
        {
            return ReadDataMemberSymbols(udtSym);
        }
        finally
        {
            Marshal.ReleaseComObject(udtSym);
        }
    }

    private IDiaSymbol? FindMatchingUdt(IDiaSymbol global, string typeName)
    {
        if (_session!.findChildren(global, SymTagEnum.SymTagUDT, null!, 0, out var allObj) != 0 ||
            allObj is not IDiaEnumSymbols allUdts)
            return FindMatchingUdtInCompilands(global, typeName);

        int count = 0;
        allUdts.get_Count(ref count);
        for (long i = 0; i < count; i++)
        {
            allUdts.Item((uint)i, out var candidate);
            if (candidate == null) continue;

            candidate.get_name(out var candidateName);
            string normalized = candidateName?.Replace("::", ".") ?? string.Empty;
            if (string.Equals(candidateName, typeName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(normalized, typeName, StringComparison.OrdinalIgnoreCase) ||
                normalized.EndsWith($".{typeName}", StringComparison.OrdinalIgnoreCase))
            {
                if (ReadDataMemberSymbols(candidate).Count > 0)
                {
                    Marshal.ReleaseComObject(allUdts);
                    return candidate;
                }
            }

            Marshal.ReleaseComObject(candidate);
        }

        Marshal.ReleaseComObject(allUdts);
        return FindMatchingUdtInCompilands(global, typeName);
    }

    private IDiaSymbol? FindMatchingUdtInCompilands(IDiaSymbol global, string typeName)
    {
        if (_session!.findChildren(global, SymTagEnum.SymTagCompiland, null!, 0, out var compilandsObj) != 0 ||
            compilandsObj is not IDiaEnumSymbols compilands)
            return null;

        try
        {
            int compilandCount = 0;
            compilands.get_Count(ref compilandCount);
            for (long compilandIndex = 0; compilandIndex < compilandCount; compilandIndex++)
            {
                compilands.Item((uint)compilandIndex, out var compiland);
                if (compiland == null) continue;
                try
                {
                    if (_session.findChildren(compiland, SymTagEnum.SymTagUDT, null!, 0, out var udtsObj) != 0 ||
                        udtsObj is not IDiaEnumSymbols udts)
                        continue;

                    try
                    {
                        int udtCount = 0;
                        udts.get_Count(ref udtCount);
                        for (long udtIndex = 0; udtIndex < udtCount; udtIndex++)
                        {
                            udts.Item((uint)udtIndex, out var candidate);
                            if (candidate == null) continue;
                            string candidateName = "";
                            candidate.get_name(out candidateName);
                            string normalized = candidateName?.Replace("::", ".") ?? string.Empty;
                            if ((string.Equals(candidateName, typeName, StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(normalized, typeName, StringComparison.OrdinalIgnoreCase) ||
                                 normalized.EndsWith($".{typeName}", StringComparison.OrdinalIgnoreCase)) &&
                                ReadDataMemberSymbols(candidate).Count > 0)
                            {
                                return candidate;
                            }
                            Marshal.ReleaseComObject(candidate);
                        }
                    }
                    finally { Marshal.ReleaseComObject(udts); }
                }
                finally { Marshal.ReleaseComObject(compiland); }
            }
        }
        finally { Marshal.ReleaseComObject(compilands); }

        return null;
    }

    public string? FindClassOfFunctionByRva(ulong rva)
    {
        if (_session == null || rva == 0) return null;
        IDiaSymbol? sym = FindFunctionSymbolByRva(rva);
        if (sym == null) return null;
        try
        {
            // Preferred: the DIA class parent (full UDT parent).
            if (sym.get_classParent(out var parent) == 0 && parent != null)
            {
                try
                {
                    string parentName = "";
                    parent.get_name(out parentName);
                    if (!string.IsNullOrWhiteSpace(parentName)) return parentName;
                }
                finally
                {
                    Marshal.ReleaseComObject(parent);
                }
            }

            // VB6-generated PDBs do not always retain the class parent on the
            // function symbol; the MSVC symbol name is `ClassName::Method` and the
            // runtime exposes `ClassName.Method`, so derive the class from the name.
            string name = "";
            sym.get_name(out name);
            foreach (string separator in new[] { "::", "." })
            {
                int index = name.IndexOf(separator, StringComparison.Ordinal);
                if (index > 0)
                {
                    string className = name[..index];
                    if (!string.IsNullOrWhiteSpace(className)) return className;
                }
            }
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(sym);
        }
    }

    public IReadOnlyList<GlobalDataSymbol> EnumerateGlobalData()
    {
        if (!_loaded || _globalScope == null) return Array.Empty<GlobalDataSymbol>();
        const uint nsNone = 0;
        _session!.findChildren(_globalScope, SymTagEnum.SymTagData, null!, nsNone, out var dataEnum);
        if (dataEnum is not IDiaEnumSymbols enumSym) return Array.Empty<GlobalDataSymbol>();

        int count = 0;
        enumSym.get_Count(ref count);
        var results = new List<GlobalDataSymbol>(Math.Min(count, 4096));
        for (int i = 0; i < count; i++)
        {
            enumSym.Item((uint)i, out var child);
            if (child == null) continue;
            uint kind = 0;
            child.get_dataKind(ref kind);
            if (kind != 5 && kind != 6) continue;              // file static or global
            string name = "";
            child.get_name(out name);
            uint rva = 0;
            child.get_relativeVirtualAddress(ref rva);
            if (rva == 0 || string.IsNullOrEmpty(name)) continue;
            ulong length = 0;
            child.get_length(ref length);
            int pointerDepth = 0;
            Vb6DataType dataType = ResolveDataType(child, ref pointerDepth, out string? typeName);
            results.Add(new GlobalDataSymbol
            {
                Name = name, RelativeVirtualAddress = rva, DataType = dataType, TypeName = typeName,
                DerefCount = ComputeDerefCount(dataType, pointerDepth), DataKind = kind, Size = length,
            });
        }
        return results;
    }

    private IReadOnlyList<ParameterSymbol> ReadParameterSymbols(IDiaSymbol funcSym)
    {
        const uint nsNone = 0;
        const uint dataIsParam = 3;

        _session!.findChildren(funcSym, SymTagEnum.SymTagData, null!, nsNone, out var dataEnum);
        if (dataEnum is not IDiaEnumSymbols enumSym) return Array.Empty<ParameterSymbol>();

        int count = 0;
        enumSym.get_Count(ref count);
        var results = new List<ParameterSymbol>(Math.Min(count, 128));

        for (int i = 0; i < count; i++)
        {
            enumSym.Item((uint)i, out var child);
            if (child == null) continue;

            uint dk = 0;
            child.get_dataKind(ref dk);
            if (dk != dataIsParam) continue;

            string name = "";
            child.get_name(out name);
            long offset = 0;
            child.get_offset(ref offset);
            uint locType = 0;
            child.get_locationType(ref locType);
            uint regId = 0;
            child.get_registerId(ref regId);

            int pointerDepth = 0;
            string? udtName = null;
            Vb6DataType dataType = ResolveDataType(child, ref pointerDepth, out udtName);
            if (dataType == Vb6DataType.Udt && pointerDepth >= 1) dataType = Vb6DataType.Object;
            int derefCount = ComputeDerefCount(dataType, pointerDepth);

            results.Add(new ParameterSymbol
            {
                Name = name ?? $"param_{i}",
                DataType = dataType,
                TypeName = udtName,
                Offset = (int)offset,
                IsInRegister = locType == 2,
                RegisterId = regId,
                DerefCount = derefCount,
            });
        }
        return results;
    }

    private IReadOnlyList<LocalSymbol> ReadLocalSymbols(IDiaSymbol funcSym)
    {
        const uint nsNone = 0;
        const uint dataIsLocal = 1;
        const uint dataIsStaticLocal = 2;

        _session!.findChildren(funcSym, SymTagEnum.SymTagData, null!, nsNone, out var dataEnum);
        if (dataEnum is not IDiaEnumSymbols enumSym) return Array.Empty<LocalSymbol>();

        int count = 0;
        enumSym.get_Count(ref count);
        var results = new List<LocalSymbol>(Math.Min(count, 128));

        for (int i = 0; i < count; i++)
        {
            enumSym.Item((uint)i, out var child);
            if (child == null) continue;

            uint dk = 0;
            child.get_dataKind(ref dk);
            if (dk != dataIsLocal && dk != dataIsStaticLocal) continue;

            string name = "";
            child.get_name(out name);
            long offset = 0;
            child.get_offset(ref offset);
            uint locType = 0;
            child.get_locationType(ref locType);
            uint regId = 0;
            child.get_registerId(ref regId);

            int pointerDepth = 0;
            string? udtName = null;
            Vb6DataType dataType = ResolveDataType(child, ref pointerDepth, out udtName);
            if (dataType == Vb6DataType.Udt && pointerDepth >= 1) dataType = Vb6DataType.Object;
            int derefCount = ComputeDerefCount(dataType, pointerDepth);

            results.Add(new LocalSymbol
            {
                Name = name ?? $"local_{i}",
                DataType = dataType,
                TypeName = udtName,
                Offset = (int)offset,
                IsInRegister = locType == 2,
                RegisterId = regId,
                DerefCount = derefCount,
            });
        }
        return results;
    }

    private IReadOnlyList<DataMemberSymbol> ReadDataMemberSymbols(IDiaSymbol udtSym)
    {
        const uint nsNone = 0;

        _session!.findChildren(udtSym, SymTagEnum.SymTagData, null!, nsNone, out var dataEnum);
        if (dataEnum is not IDiaEnumSymbols enumSym) return Array.Empty<DataMemberSymbol>();

        int count = 0;
        enumSym.get_Count(ref count);
        var results = new List<DataMemberSymbol>(Math.Min(count, 256));

        for (int i = 0; i < count; i++)
        {
            enumSym.Item((uint)i, out var child);
            if (child == null) continue;

            string name = "";
            child.get_name(out name);
            long offset = 0;
            child.get_offset(ref offset);

            int pointerDepth = 0;
            string? udtName = null;
            Vb6DataType dataType = ResolveDataType(child, ref pointerDepth, out udtName);
            if (dataType == Vb6DataType.Udt && pointerDepth >= 1) dataType = Vb6DataType.Object;
            int derefCount = ComputeDerefCount(dataType, pointerDepth);

            results.Add(new DataMemberSymbol
            {
                Name = name ?? $"member_{i}",
                DataType = dataType,
                TypeName = udtName,
                Offset = (int)offset,
                DerefCount = derefCount,
            });
        }
        return results;
    }

    /// <summary>
    /// Resolve the VB6 data type and the number of pointer indirections from a DIA
    /// type symbol chain. <paramref name="pointerDepth"/> counts every pointer hop;
    /// <paramref name="typeName"/> receives the class/UDT name when the chain ends
    /// in a class (used to locate <c>Me</c> members).
    /// </summary>
    private Vb6DataType ResolveDataType(IDiaSymbol dataSym, ref int pointerDepth, out string? typeName)
    {
        typeName = null;
        IDiaSymbol? typeSym = null;
        dataSym.get_type(out typeSym);
        if (typeSym == null) return Vb6DataType.Unknown;

        try
        {
            return ResolveTypeInfo(typeSym, ref pointerDepth, ref typeName);
        }
        finally
        {
            Marshal.ReleaseComObject(typeSym);
        }
    }

    private Vb6DataType ResolveTypeInfo(IDiaSymbol typeSym, ref int pointerDepth, ref string? typeName)
    {
        SymTagEnum tag = 0;
        typeSym.get_symTag(ref tag);

        if (tag == SymTagEnum.SymTagPointerType)
        {
            pointerDepth++;
            IDiaSymbol? pointee = null;
            typeSym.get_type(out pointee);
            if (pointee != null)
            {
                try { return ResolveTypeInfo(pointee, ref pointerDepth, ref typeName); }
                finally { Marshal.ReleaseComObject(pointee); }
            }
            return Vb6DataType.Object;
        }

        if (tag == SymTagEnum.SymTagBaseType)
        {
            uint baseType = 0;
            typeSym.get_baseType(ref baseType);
            ulong length = 0;
            typeSym.get_length(ref length);
            return MapDiaBaseType(baseType, (int)length);
        }

        if (tag == SymTagEnum.SymTagUDT)
        {
            string name = "";
            typeSym.get_name(out name);
            // VB6 PDBs name the Variant UDT plainly "Variant"; C/C++ debug info calls it tagVARIANT / VARIANT.
            if (name == "tagVARIANT" || name == "VARIANT" || name == "Variant") return Vb6DataType.Variant;
            if (name == "tagDECIMAL" || name == "DECIMAL") return Vb6DataType.Decimal;
            if (!string.IsNullOrWhiteSpace(name)) typeName = name;
            return Vb6DataType.Udt;
        }

        return Vb6DataType.Unknown;
    }

    /// <summary>
    /// Finalise type + pointer depth into a deref count: the number of pointer hops
    /// to walk before the memory cell holding the VALUE. Reference kinds (String,
    /// Object, Array) conceptually hold a pointer, so their last hop is the value
    /// itself (ByRef adds exactly one deref); value kinds add one deref per hop.
    /// </summary>
    private static int ComputeDerefCount(Vb6DataType dataType, int pointerDepth)
    {
        int referenceBias = dataType is Vb6DataType.String or Vb6DataType.Object or Vb6DataType.Array ? 1 : 0;
        int deref = pointerDepth - referenceBias;
        return deref < 0 ? 0 : deref;
    }

    /// <summary>Map DIA baseType enum values to VB6 data types.</summary>
    private static Vb6DataType MapDiaBaseType(uint baseType, int length) => baseType switch
    {
        1  => Vb6DataType.Empty,     // btVoid
        2  => Vb6DataType.Integer,   // btChar (UTF-16 unit)
        3  => Vb6DataType.Integer,   // btWChar
        6  => length == 1 ? Vb6DataType.Byte : length == 2 ? Vb6DataType.Integer : Vb6DataType.Long,  // btInt
        7  => length == 1 ? Vb6DataType.Byte : length == 2 ? Vb6DataType.Integer : Vb6DataType.Long,  // btUInt
        8  => Vb6DataType.Single,    // btFloat
        9  => Vb6DataType.Currency,  // btBCD (packed decimal ≈ Currency)
        10 => Vb6DataType.Boolean,   // btBool
        13 => length == 1 ? Vb6DataType.Byte : length == 2 ? Vb6DataType.Integer : Vb6DataType.Long,  // btLong
        14 => length == 1 ? Vb6DataType.Byte : length == 2 ? Vb6DataType.Integer : Vb6DataType.Long,  // btULong
        25 => Vb6DataType.Currency,  // btCurrency (CY)
        26 => Vb6DataType.Date,      // btDate
        27 => Vb6DataType.Variant,   // btVariant
        30 => Vb6DataType.String,    // btBSTR
        31 => Vb6DataType.Long,      // btHresult
        _  => Vb6DataType.Unknown,
    };

    private IDiaSymbol? GetGlobalScope()
    {
        if (_session == null) return null;
        int hr = _session.get_globalScope(out var global);
        return hr == 0 ? global : null;
    }
}

/// <summary>
/// Loads an unregistered msdia*.dll and creates an IDiaDataSource without
/// touching the registry.
/// </summary>
internal sealed class NoRegDiaLoader : IDisposable
{
    private readonly string _dllPath;

    public NoRegDiaLoader(string dllPath) => _dllPath = dllPath;

    /// <summary>
    /// True when the given msdia*.dll exports NoRegCoCreate.
    /// </summary>
    public static bool HasNoRegCoCreate(string dllPath)
    {
        IntPtr module = LoadLibrary(dllPath);
        if (module == IntPtr.Zero) return false;
        try
        {
            return GetProcAddress(module, "NoRegCoCreate") != IntPtr.Zero;
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    public static bool TryCreate<TInterface>(string dllPath, Guid clsid, Guid iid, out TInterface iface) where TInterface : class
    {
        iface = null!;
        try
        {
            using var loader = new NoRegDiaLoader(dllPath);
            iface = (TInterface)loader.CreateDataSource(clsid, iid);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }

    public IDiaDataSource CreateDataSource(Guid clsid, Guid iid)
    {
        IntPtr module = LoadLibrary(_dllPath);
        if (module == IntPtr.Zero)
            throw new InvalidOperationException($"LoadLibrary('{_dllPath}') failed (Win32 {Marshal.GetLastWin32Error():X}).");

        try
        {
            IntPtr outPtr;
            IntPtr noRegProc = GetProcAddress(module, "NoRegCoCreate");
            if (noRegProc != IntPtr.Zero)
            {
                var fn = (NoRegCoCreateProc)Marshal.GetDelegateForFunctionPointer(noRegProc, typeof(NoRegCoCreateProc));
                int hr = fn(_dllPath, clsid, iid, out outPtr);
                if (outPtr == IntPtr.Zero || hr != 0)
                    throw new InvalidOperationException($"NoRegCoCreate failed HRESULT 0x{hr:X8}.");
            }
            else
            {
                IntPtr classFactoryProc = GetProcAddress(module, "DllGetClassObject");
                if (classFactoryProc == IntPtr.Zero)
                    throw new InvalidOperationException("Neither NoRegCoCreate nor DllGetClassObject is exported by the DIA module.");

                var getClassObject = (DllGetClassObjectProc)Marshal.GetDelegateForFunctionPointer(
                    classFactoryProc, typeof(DllGetClassObjectProc));
                Guid classFactoryIid = IidIClassFactory;
                int hr = getClassObject(ref clsid, ref classFactoryIid, out IntPtr factoryPtr);
                if (factoryPtr == IntPtr.Zero || hr != 0)
                    throw new InvalidOperationException($"DllGetClassObject failed HRESULT 0x{hr:X8}.");

                try
                {
                    var factory = (IClassFactory)Marshal.GetTypedObjectForIUnknown(factoryPtr, typeof(IClassFactory));
                    Guid requestedIid = iid;
                    int createHr = factory.CreateInstance(IntPtr.Zero, ref requestedIid, out outPtr);
                    if (outPtr == IntPtr.Zero || createHr != 0)
                        throw new InvalidOperationException($"IClassFactory.CreateInstance failed HRESULT 0x{createHr:X8}.");
                }
                finally
                {
                    Marshal.Release(factoryPtr);
                }
            }
            var dataSource = (IDiaDataSource)Marshal.GetTypedObjectForIUnknown(
                outPtr, typeof(IDiaDataSource));
            Marshal.Release(outPtr);
            return dataSource;
        }
        catch
        {
            FreeLibrary(module);
            throw;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string path);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string proc);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);

    // NoRegCoCreate(LPCOLESTR szDll, const CLSID& rclsid, const IID& riid, void** ppv)
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int NoRegCoCreateProc(
        [MarshalAs(UnmanagedType.LPWStr)] string dllPath,
        in Guid clsid,
        in Guid iid,
        out IntPtr ppv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DllGetClassObjectProc(
        ref Guid clsid,
        ref Guid iid,
        out IntPtr ppv);

    private static readonly Guid IidIClassFactory = Guid.Parse("00000001-0000-0000-C000-000000000046");

    [ComImport]
    [Guid("00000001-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactory
    {
        [PreserveSig] int CreateInstance(
            IntPtr pUnkOuter,
            ref Guid riid,
            out IntPtr ppvObject);

        [PreserveSig] int LockServer(bool fLock);
    }

    public void Dispose() { }
}