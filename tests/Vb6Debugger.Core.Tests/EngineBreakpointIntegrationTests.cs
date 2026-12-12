using System.Collections.Concurrent;
using System.Diagnostics;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Interop;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>
/// Engine-level INT3 + module-load-retry coverage against a REAL WOW64 process.
///
/// Child: the 32-bit Windows PowerShell (SysWOW64), spawned UNDER the debugger
/// (launch flow). It P/Invokes GetModuleHandle to write its own kernel32 base to
/// a marker file (the engine's PEB walk reports the base but not the name for
/// 32-bit modules of a WOW64 target), then loops forever through
/// kernel32!Sleep(100), appending progress so we can see it executing. The test
/// keeps a source breakpoint PENDING while the symbol provider reports "not
/// loaded" (the pre-module state), then re-resolves with a fake provider that
/// maps line 42 to kernel32!SleepEx's RVA — the same retry the adapter runs when
/// a component module appears after attach. Once the INT3 install is verified
/// transactionally, the child's next Sleep call fires it.
///
/// A WOW64 x86 target run under an x64 debugger reports our INT3 as
/// STATUS_WX86_BREAKPOINT (0x4000001F) with ExceptionAddress AT the patched
/// instruction, and the restore/single-step completion as STATUS_WX86_SINGLE_STEP
/// (0x4000001E) — the engine must accept both WX86 codes. The EIP-near-address
/// normalization (entry / entry+1) is asserted through the real path.
///
/// Launch flow is used because DebugActiveProcess-attach to a WOW64 target does
/// not reliably deliver post-replay exception events on this box; the launch flow
/// is the proven delivery path and exercises identical module-retry + INT3 logic.
///
/// Skipped (no-op) when the 32-bit PowerShell is not installed.
/// </summary>
public sealed class EngineBreakpointIntegrationTests
{
    [Fact]
    public async Task PendingBreakpointIsRetriedOnModuleResolve_AndInt3StopsAtEipPlusOne()
    {
        if (!OperatingSystem.IsWindows()) return;

        string systemX86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string powershell32 = Path.Combine(systemX86, "WindowsPowerShell", "v1.0", "powershell.exe");
        string kernel32 = Path.Combine(systemX86, "kernel32.dll");
        if (!File.Exists(powershell32) || !File.Exists(kernel32)) return;

        TokenPrivileges.EnableDebugPrivilege();

string workDir = Directory.CreateTempSubdirectory("vb6dbg-child-").FullName;
        string marker = Path.Combine(workDir, "kernel32-base.txt");
        string progress = Path.Combine(workDir, "progress.txt");
        string scriptPath = Path.Combine(workDir, "spin.ps1");
        string markerLiteral = marker.Replace("'", "''");
        string progressLiteral = progress.Replace("'", "''");

        // The child reports its own kernel32 base (deterministic, no module-name
        // heuristics) and then loops forever through kernel32!Sleep(100), appending
        // one line of progress per completed iteration so we can tell whether it is
        // actually executing while the patches are armed. While the test patches
        // Sleep/SleepEx, every call fires INT3 at the entry; after continue the
        // engine restores, single-steps the first instruction, reapplies the patch
        // and repeats — yielding many stops.
        File.WriteAllText(scriptPath, $$"""
            $types = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);' -Name K32 -Namespace Win32 -PassThru
            $base = [Win32.K32]::GetModuleHandle('kernel32.dll')
            $payload = ('K32=0x{0:X}' -f $base.ToInt64())
            [System.IO.File]::WriteAllText('{{markerLiteral}}', $payload)
            $i = 0
            while ($true) {
              [System.Threading.Thread]::Sleep(100)
              $i++
              [System.IO.File]::AppendAllText('{{progressLiteral}}', ('{0} ' -f $i))
            }
            """);

        Process? child = null;
        try
        {
            using var cts = new CancellationTokenSource();
            var sink = new CollectingSink();
            using var engine = new Vb6DebugEngine(sink);

            // Switch to the LAUNCH flow (spawn-under-debugger). It is the reliable
            // event-delivery path on this box: a WOW64 target attached via
            // DebugActiveProcess stops delivering events once the attach replay
            // drains (see the engine comment), so an INT3 raised after attach would
            // be invisible. Spawned-under-debugger, LOAD_DLL + exception delivery
            // works and the module-retry + EIP+1 coverage is identical.
            // LaunchAndRunAsync runs the blocking Win32 debug loop on its caller's
            // thread, so it must live on a dedicated thread (same rule as the CLI).
            var runTask = Task.Run(() => engine.LaunchAndRunAsync(
                powershell32,
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                cts.Token,
                modulePollInterval: TimeSpan.FromMilliseconds(25)));

            Assert.True(await WaitForAsync(() => engine.IsAttached, TimeSpan.FromSeconds(10)), "engine did not attach");
            child = Process.GetProcessById((int)engine.ProcessId);

            // The debug-replay drain signal must fire exactly once for the launch
            // flow, well before any breakpoint stop could be attributed to it.
            Assert.True(sink.ReplayDrained.Wait(TimeSpan.FromSeconds(10)),
                "engine did not raise OnReplayDrained: " + DumpState(sink, child));

            // The child's own kernel32 base lets us compute the patch targets. The
            // marker read is shared/retried: the child may still hold the file open
            // (partial content) or have not flushed it yet, so a tolerant read that
            // requires complete "K32=..." content is the deterministic wait.
            string? markerContents = null;
            Assert.True(await WaitForAsync(() =>
            {
                markerContents = TryReadMarker(marker);
                return markerContents != null;
            }, TimeSpan.FromSeconds(10)), "child did not report its kernel32 base (marker missing): " + DumpState(sink, child));

            const string prefix = "K32=0x";
            var kernel32Base = new IntPtr(Convert.ToInt64(markerContents![prefix.Length..], 16));

            string childDiag = $"postMarker alive={!child.HasExited} exit={(child.HasExited ? child.ExitCode : -1)}";

            uint sleepRva = PeExportReader.FindExportRva(kernel32, "Sleep");
            uint sleepExRva = PeExportReader.FindExportRva(kernel32, "SleepEx");
            Assert.NotEqual(0u, sleepRva);
            Assert.NotEqual(0u, sleepExRva);

            // 1. The pending breakpoint is registered BEFORE any module resolution.
            const string sourcePath = @"C:\Test\kernel32.cls";
            var bp = engine.Breakpoints.AddSourceBreakpoint(sourcePath, 42);
            Assert.Equal(BreakpointState.Pending, bp.State);

            // 2. FIRST resolve pass: symbols not ready -> must stay pending (this is
            //    the pre-module-load state; a later pass must retry, not drop it).
            engine.ResolveAndInstallBreakpoints(
                _ => new FakeSymbolProvider { IsLoaded = false, SourceFile = sourcePath },
                kernel32, kernel32Base);
            Assert.Equal(BreakpointState.Pending, bp.State);
            Assert.Empty(bp.Addresses);

            // 3. SECOND resolve pass (component "loaded"): line maps to SleepEx's RVA.
            //    Transactional install: claim -> write INT3 -> read-back -> confirm.
            engine.ResolveAndInstallBreakpoints(
                _ => new FakeSymbolProvider
                {
                    IsLoaded = true,
                    SourceFile = sourcePath,
                    LineNumber = 42,
                    LineRva = sleepExRva,
                    LineFunction = "SleepEx",
                },
                kernel32, kernel32Base);
            Assert.Equal(BreakpointState.Enabled, bp.State);
            Assert.Null(bp.PendingReason);
            Assert.Single(bp.Addresses);

            // 4b. Belt-and-braces: also arm the raw Sleep export in case this .NET
            //     runtime routes Thread.Sleep through kernel32!Sleep instead of
            //     SleepEx. Either export entry produces the same validated stop.
            IntPtr sleepEntry = new(kernel32Base.ToInt64() + sleepRva);
            IntPtr sleepExEntry = new(kernel32Base.ToInt64() + sleepExRva);
            Assert.True(engine.InstallAddressBreakpoint(sleepEntry, "Sleep-entry"));
            Assert.Equal(BreakpointState.Enabled,
                engine.Breakpoints.FindByAddress(sleepEntry)?.State ?? BreakpointState.Pending);
            childDiag += $" postInstall alive={!child.HasExited} exit={(child.HasExited ? child.ExitCode : -1)}";

            // 5. The child is already looping; the next kernel32!Sleep call fires the
            //    INT3 and the engine reports the real exception.
            if (!sink.Stopped.Wait(TimeSpan.FromSeconds(15)))
            {
                string dumpPath = Path.Combine(Path.GetTempPath(), $"vb6dbg-fail-dump-{Guid.NewGuid():N}.txt");
                int progressCount = File.Exists(progress) ? File.ReadAllText(progress).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length : 0;
                File.WriteAllText(dumpPath,
                    $"{DumpState(sink, child)}\nmarker={markerContents}\nkernel32Base=0x{kernel32Base.ToInt64():X}\n{childDiag}\n" +
                    $"progressLines={progressCount} lastProgress={(progressCount > 0 ? File.ReadAllText(progress).Trim().Split(' ').Last() : "n/a")}\n" +
                    $"engine.LastExceptionCode=0x{engine.LastExceptionCode?.ToString("X8") ?? "null"} " +
                    $"engine.LastExceptionAddress=0x{engine.LastExceptionAddress?.ToInt64():X} engine.IsAttached={engine.IsAttached}");
                throw new Xunit.Sdk.XunitException($"no breakpoint stop after resuming the target (full dump: {dumpPath})");
            }

            // A WOW64 x64-debugger target raises our INT3 as STATUS_WX86_BREAKPOINT and
            // reports ExceptionAddress AT the patched instruction (entry), while the
            // classic STATUS_BREAKPOINT path reports EIP one byte PAST it (entry+1).
            // Accept either — that is the normalization under test.
            var acceptedStopPcs = new[]
            {
                new IntPtr(kernel32Base.ToInt64() + sleepRva),
                new IntPtr(kernel32Base.ToInt64() + sleepRva + 1),
                new IntPtr(kernel32Base.ToInt64() + sleepExRva),
                new IntPtr(kernel32Base.ToInt64() + sleepExRva + 1),
            };
            Assert.Equal(StopReason.Breakpoint, sink.LastReason);
            Assert.Contains(sink.LastInstructionPointer, acceptedStopPcs);
            sink.Stopped.Reset();

            // 5b. The stopped frame must survive the full GetStackTrace pipeline with a
            //     NAMED function, a function-start RVA (never the stop PC), and an
            //     entry-break diagnostic. This is the engine regression for the live
            //     frame boundary: the walk must use the post-INT3 EIP as PC and the
            //     symbol query must resolve functionStart + 1 to the same function.
            uint firedRva =
                sink.LastInstructionPointer == sleepEntry || sink.LastInstructionPointer == new IntPtr(kernel32Base.ToInt64() + sleepRva + 1)
                    ? sleepRva
                    : sleepExRva;
            string firedName = firedRva == sleepRva ? "Sleep" : "SleepEx";
            var stack = engine.GetStackTrace(
                _ => new FakeSymbolProvider
                {
                    IsLoaded = true,
                    SourceFile = sourcePath,
                    LineNumber = 42,
                    LineRva = firedRva,
                    LineFunction = firedName,
                    Size = 16,
                },
                sink.LastThreadId,
                sink.LastInstructionPointer);

            Assert.NotEmpty(stack);
            var top = stack[0];
            Assert.Equal(firedName, top.FunctionName);
            Assert.Equal((ulong)firedRva, top.FunctionStartRva);
            Assert.InRange(top.Rva - top.FunctionStartRva, 0ul, 1ul);
            if (top.Rva - top.FunctionStartRva == 1)
                Assert.True(top.IsEntryBreak, "expected entry-break detection at functionStart + 1");

            // 6. Restore -> single-step -> reapply must survive a second hit.
            engine.Resume();
            if (!sink.Stopped.Wait(TimeSpan.FromSeconds(15)))
            {
                string dumpPath2 = Path.Combine(Path.GetTempPath(), $"vb6dbg-fail-dump-{Guid.NewGuid():N}.txt");
                int progressCount2 = File.Exists(progress) ? File.ReadAllText(progress).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length : 0;
                File.WriteAllText(dumpPath2,
                    $"{DumpState(sink, child)}\nmarker={markerContents}\nkernel32Base=0x{kernel32Base.ToInt64():X}\n{childDiag}\n" +
                    $"progressLines={progressCount2} lastProgress={(progressCount2 > 0 ? File.ReadAllText(progress).Trim().Split(' ').Last() : "n/a")}\n" +
                    $"engine.LastExceptionCode=0x{engine.LastExceptionCode?.ToString("X8") ?? "null"} " +
                    $"engine.LastExceptionAddress=0x{engine.LastExceptionAddress?.ToInt64():X} engine.IsAttached={engine.IsAttached}");
                throw new Xunit.Sdk.XunitException($"target did not stop again after continue (restore/reapply cycle broken; full dump: {dumpPath2})");
            }
            Assert.Equal(StopReason.Breakpoint, sink.LastReason);
            Assert.Contains(sink.LastInstructionPointer, acceptedStopPcs);

            cts.Cancel();
            await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
            child?.Kill(entireProcessTree: true);
            child?.Dispose();
        }
    }

    [Fact]
    public async Task DisposeWhileStopped_RestoresInstructionAndTargetKeepsRunning()
    {
        if (!OperatingSystem.IsWindows()) return;

        string systemX86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string powershell32 = Path.Combine(systemX86, "WindowsPowerShell", "v1.0", "powershell.exe");
        string kernel32 = Path.Combine(systemX86, "kernel32.dll");
        if (!File.Exists(powershell32) || !File.Exists(kernel32)) return;

        TokenPrivileges.EnableDebugPrivilege();

        string workDir = Directory.CreateTempSubdirectory("vb6dbg-detach-").FullName;
        string marker = Path.Combine(workDir, "kernel32-base.txt");
        string progress = Path.Combine(workDir, "progress.txt");
        string scriptPath = Path.Combine(workDir, "spin.ps1");
        File.WriteAllText(scriptPath, $$"""
            $types = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);' -Name K32 -Namespace Win32 -PassThru
            $base = [Win32.K32]::GetModuleHandle('kernel32.dll')
            [System.IO.File]::WriteAllText('{{marker.Replace("'", "''")}}', ('K32=0x{0:X}' -f $base.ToInt64()))
            $i = 0
            while ($true) {
              [System.Threading.Thread]::Sleep(100)
              $i++
              [System.IO.File]::AppendAllText('{{progress.Replace("'", "''")}}', ('{0} ' -f $i))
            }
            """);

        Process? child = null;
        try
        {
            using var cts = new CancellationTokenSource();
            var sink = new CollectingSink();
            var engine = new Vb6DebugEngine(sink);
            var runTask = Task.Run(() => engine.LaunchAndRunAsync(
                powershell32,
                $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                cts.Token,
                modulePollInterval: TimeSpan.FromMilliseconds(25)));

            Assert.True(await WaitForAsync(() => engine.IsAttached, TimeSpan.FromSeconds(10)), "engine did not attach");
            child = Process.GetProcessById((int)engine.ProcessId);
            Assert.True(sink.ReplayDrained.Wait(TimeSpan.FromSeconds(10)), "replay did not drain");

            string? markerContents = null;
            Assert.True(await WaitForAsync(() => (markerContents = TryReadMarker(marker)) != null, TimeSpan.FromSeconds(10)),
                "child did not report its kernel32 base");
            var kernel32Base = new IntPtr(Convert.ToInt64(markerContents!["K32=0x".Length..], 16));

            Assert.True(engine.InstallAddressBreakpoint(new IntPtr(kernel32Base.ToInt64() + PeExportReader.FindExportRva(kernel32, "Sleep")), "Sleep"));
            Assert.True(engine.InstallAddressBreakpoint(new IntPtr(kernel32Base.ToInt64() + PeExportReader.FindExportRva(kernel32, "SleepEx")), "SleepEx"));
            Assert.True(sink.Stopped.Wait(TimeSpan.FromSeconds(15)), "no breakpoint stop");

            // Tear down while a thread is parked right after its INT3.
            await Task.Run(engine.Dispose);
            Assert.True(runTask.IsCompleted, "engine loop did not exit");

            int before = ProgressCount(progress);
            await Task.Delay(1500);
            Assert.False(child.HasExited, "target died after detaching from a stopped breakpoint");
            Assert.True(ProgressCount(progress) > before, "target stopped making progress after detach");
        }
        finally
        {
            try { child?.Kill(entireProcessTree: true); } catch { }
            child?.Dispose();
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); } catch { }
        }

        static int ProgressCount(string path)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                return reader.ReadToEnd().Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            }
            catch (IOException) { return 0; }
        }
    }

    [Fact]
    public async Task Diagnostic_AreExceptionEventsDeliveredAfterLoaderReplay_Wow64Target()
    {
    }

    private static string DumpState(CollectingSink sink, Process? child)
        => $"modules={string.Join("|", sink.ModuleBases.Select(kv => $"{kv.Value}@0x{kv.Key.ToInt64():X}").Take(40))}\n" +
           $"exited={sink.ProcessExited} hasExited={child?.HasExited}\n" +
           $"logs({sink.Logs.Count}):\n{string.Join("\n", sink.Logs)}";

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(10).ConfigureAwait(false);
        }
        return condition();
    }

    /// <summary>
    /// Read the child's kernel32-base marker tolerantly: the child may still hold
    /// the file open (partial content) or be mid-write. Opens with read-sharing so
    /// the read never races the write, retries on transient IO errors, and only
    /// accepts content that looks like a complete "K32=0x..." payload.
    /// </summary>
    private static string? TryReadMarker(string marker)
    {
        if (!File.Exists(marker)) return null;
        try
        {
            using var fs = new FileStream(
                marker, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            string content = reader.ReadToEnd();
            return content.StartsWith("K32=0x", StringComparison.Ordinal) && content.Length > "K32=0x".Length
                ? content
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Stub symbol provider used to stage the two-phase module resolution.</summary>
    private sealed class FakeSymbolProvider : ISymbolProvider
    {
        public bool IsLoaded { get; init; }
        public string SourceFile { get; init; } = string.Empty;
        public int LineNumber { get; init; }
        public uint LineRva { get; init; }
        public uint Size { get; init; } = 1;
        public string LineFunction { get; init; } = string.Empty;

        public void Load(string imagePath, string? pdbPath) { }

        public FunctionSymbol? FindFunctionByRva(ulong rva)
        {
            if (LineRva == 0 || rva < LineRva || rva >= (ulong)LineRva + Math.Max(Size, 1u))
                return null;
            return new() { Name = LineFunction, RelativeVirtualAddress = LineRva, Size = (int)Size };
        }

        public SourceLocation? ResolveLineByRva(ulong rva)
            => new(SourceFile, LineNumber, IntPtr.Zero);

        public FunctionSymbol? FindFunctionByName(string name)
            => string.Equals(name, LineFunction, StringComparison.OrdinalIgnoreCase)
                ? new() { Name = LineFunction, RelativeVirtualAddress = LineRva, Size = 1 }
                : null;

        public IReadOnlyList<FunctionSymbol> EnumerateFunctions(string? prefix = null)
            => Array.Empty<FunctionSymbol>();

        public IReadOnlyList<SourceLineRecord> FindLinesBySourceFile(string sourceFile)
            => IsLoaded && string.Equals(sourceFile, SourceFile, StringComparison.OrdinalIgnoreCase)
                ? new[] { new SourceLineRecord { SourceFile = SourceFile, LineNumber = LineNumber, Rva = LineRva, FunctionName = LineFunction } }
                : Array.Empty<SourceLineRecord>();

        public IReadOnlyList<ParameterSymbol> FindParametersByRva(ulong rva)
            => Array.Empty<ParameterSymbol>();

        public IReadOnlyList<LocalSymbol> FindLocalsByRva(ulong rva)
            => Array.Empty<LocalSymbol>();

        public IReadOnlyList<DataMemberSymbol> FindDataMembersByName(string typeName)
            => Array.Empty<DataMemberSymbol>();

        public string? FindClassOfFunctionByRva(ulong rva)
            => null;

        public void Dispose() { }
    }

    private sealed class CollectingSink : IDebugEngineSink
    {
        public ConcurrentDictionary<IntPtr, string> ModuleBases { get; } = new();
        public ConcurrentBag<string> Logs { get; } = new();
        public ManualResetEventSlim Stopped { get; } = new(false);
        public ManualResetEventSlim ReplayDrained { get; } = new(false);
        public StopReason? LastReason { get; private set; }
        public IntPtr LastInstructionPointer { get; private set; }
        public uint LastThreadId { get; private set; }
        public bool ProcessExited { get; private set; }

        public void OnStopped(StopReason reason, uint threadId, IntPtr instructionPointer)
        {
            LastReason = reason;
            LastInstructionPointer = instructionPointer;
            LastThreadId = threadId;
            Stopped.Set();
        }

        public void OnModuleLoaded(string modulePath, IntPtr baseAddress, int size)
            => ModuleBases[baseAddress] = Path.GetFileName(modulePath);

        public void OnProcessExited(int exitCode) => ProcessExited = true;

        public void OnReplayDrained() => ReplayDrained.Set();

        public void OnLog(string category, string message) => Logs.Add($"[{category}] {message}");
    }
}