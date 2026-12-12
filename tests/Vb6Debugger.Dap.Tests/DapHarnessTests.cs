using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Vb6Debugger.Core.Interop;
using Vb6Debugger.Core.Pefile;
using Vb6Debugger.Dap;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

/// <summary>
/// DAP client harness exercising the full adapter cycle against a REAL WOW64
/// target: vb6dbg.exe serve --dap --journal &lt;path&gt; spawns a raw program under
/// the debugger (launch flow, the only reliable exception-delivery path on this
/// box), the harness installs address breakpoints on kernel32!Sleep/SleepEx,
/// observes a verified -> stopped -> stackTrace -> continue -> stopped -> disconnect
/// cycle, and asserts the --journal archive written on stop and session end.
///
/// This is the same protocol shape a VS Code launch.json or the COM+ post-mortem
/// client uses, minus the VB6 source-line resolution (covered by the engine-level
/// and unit tests).
///
/// Skipped (no-op) when the 32-bit PowerShell or the CLI output is unavailable.
/// </summary>
public sealed class DapHarnessTests
{
    [Fact]
    public async Task LaunchRawTarget_VerifiedStoppedStackContinue_AndJournalArchived()
    {
        if (!OperatingSystem.IsWindows()) return;

        string systemX86 = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);
        string powershell32 = Path.Combine(systemX86, "WindowsPowerShell", "v1.0", "powershell.exe");
        string kernel32 = Path.Combine(systemX86, "kernel32.dll");
        string cli = Path.Combine(AppContext.BaseDirectory, "cli", "vb6dbg.exe");
        if (!File.Exists(powershell32) || !File.Exists(kernel32) || !File.Exists(cli)) return;

        TokenPrivileges.EnableDebugPrivilege();

        string workDir = Directory.CreateTempSubdirectory("vb6dbg-dap-").FullName;
        string marker = Path.Combine(workDir, "kernel32-base.txt");
        string scriptPath = Path.Combine(workDir, "spin.ps1");
        string journal = Path.Combine(workDir, "journal.json");
        string spawnedLog = Path.Combine(workDir, "spawn-done.log");
        string markerLiteral = marker.Replace("'", "''");
        string spawnedLiteral = spawnedLog.Replace("'", "''");

        // Child: report own kernel32 base + pid, then spin through Sleep(100) so the
        // patched Sleep/SleepEx entries fire INT3 on every call. Every step writes a
        // probe file so a missing card can be attributed to "not launched" vs
        // "marker write failed".
        File.WriteAllText(scriptPath, $$"""
            [System.IO.File]::WriteAllText('{{spawnedLiteral}}', ('' + $PID))
            try {
              $types = Add-Type -MemberDefinition '[DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);' -Name K32 -Namespace Win32 -PassThru
              $base = [Win32.K32]::GetModuleHandle('kernel32.dll')
              [System.IO.File]::WriteAllText('{{markerLiteral}}', ('K32=0x{0:X};PID={1}' -f $base.ToInt64(), $PID))
            } catch {
              [System.IO.File]::WriteAllText('{{markerLiteral}}', ('ERR=' + $_.Exception.Message))
            }
            while ($true) {
              [System.Threading.Thread]::Sleep(100)
            }
            """);

        using var server = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = cli,
                Arguments = $"serve --dap --journal \"{journal}\"",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            },
        };

        try
        {
            server.Start();
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException($"failed to start vb6dbg.exe: {ex.Message}");
        }

        using var stdin = new StreamWriter(server.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
        using var stdout = new StreamReader(server.StandardOutput.BaseStream, new UTF8Encoding(false));
        var stderrTask = server.StandardError.ReadToEndAsync();

        using var protocol = new DapProtocol(stdout.BaseStream, stdin.BaseStream);
        int? childPid = null;

        try
        {
            // --- initialize ---
            protocol.Send(Dap.Initialize, new { adapterID = "vb6dbg" });
            var initResponse = await protocol.ExpectResponseAsync(Dap.Initialize, TimeSpan.FromSeconds(10));
            Assert.True(initResponse.success != false, "initialize was rejected");
            var banner = await protocol.ExpectEventAsync(Dap.Output, TimeSpan.FromSeconds(10));
            Assert.Equal("console", banner.BodyValue("category").GetString());
            string bannerText = banner.BodyValue("output").GetString()!;
            Assert.Contains("VB6 COM+ Debugger (vb6dbg)", bannerText);
            Assert.Contains("AGPLv3", bannerText);

            // --- launch: raw 32-bit PowerShell under the debugger ---
            protocol.Send(Dap.Launch, new
            {
                program = powershell32,
                args = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                symbolSearchPath = systemX86,
            });
            _ = await protocol.ExpectEventAsync(Dap.Initialized, TimeSpan.FromSeconds(10));
            var launchResponse = await protocol.ExpectResponseAsync(Dap.Launch, TimeSpan.FromSeconds(10));
            Assert.True(launchResponse.success != false,
                "launch was rejected: " + DumpServerLogs(server, stderrTask, protocol));

            // --- child reports its own kernel32 base + pid ---
            // Tolerant read: the child may still hold the marker open (partial
            // content), so only a complete "K32=0x" payload satisfies the wait.
            string? markerContents = null;
            Assert.True(await WaitForAsync(() =>
            {
                markerContents = TryReadMarker(marker);
                return markerContents != null;
            }, TimeSpan.FromSeconds(10), protocol), "child did not report its kernel32 base (marker missing): " + DumpWorkDir(workDir) + DumpServerLogs(server, stderrTask, protocol));

            const string prefix = "K32=0x";
            string markerText = markerContents ?? throw new Xunit.Sdk.XunitException("marker contents lost");
            var kernel32Base = new IntPtr(Convert.ToInt64(markerText[prefix.Length..markerText.IndexOf(';')], 16));
            int.TryParse(markerText[(markerText.IndexOf("PID=") + 4)..], out int parsedPid);
            childPid = parsedPid;

            uint sleepRva = PeExportReader.FindExportRva(kernel32, "Sleep");
            uint sleepExRva = PeExportReader.FindExportRva(kernel32, "SleepEx");
            Assert.NotEqual(0u, sleepRva);
            Assert.NotEqual(0u, sleepExRva);
            long sleep = kernel32Base.ToInt64() + sleepRva;
            long sleepEx = kernel32Base.ToInt64() + sleepExRva;

            // --- verified: vb6/setAddressBreakpoints reports transactional install ---
            protocol.Send(Dap.SetAddressBreakpoints, new
            {
                breakpoints = new object[]
                {
                    new { address = $"0x{sleep:X}", tag = "Sleep-entry" },
                    new { address = $"0x{sleepEx:X}", tag = "SleepEx-entry" },
                },
            });
            var sab = await protocol.ExpectResponseAsync(Dap.SetAddressBreakpoints, TimeSpan.FromSeconds(10));
            bool anyInstalled = false;
            foreach (var bp in sab.BodyValue("breakpoints").EnumerateArray())
            {
                anyInstalled |= bp.TryGetProperty("installed", out var installedElement) && installedElement.GetBoolean();
            }
            Assert.True(anyInstalled, "no address breakpoint was verified installed through the adapter (full dump: " + DumpServerLogs(server, stderrTask) + ")");

            // vb6/status: breakpoint state + patch byte visible through the protocol.
            protocol.Send(Dap.Vb6Status, new { });
            var status = await protocol.ExpectResponseAsync(Dap.Vb6Status, TimeSpan.FromSeconds(10));
            bool sawEnabledCc = false;
            foreach (var bp in status.BodyValue("breakpoints").EnumerateArray())
            {
                if (bp.TryGetProperty("state", out var stateElement) && stateElement.GetString() == "Enabled" &&
                    bp.TryGetProperty("patchByte", out var patchElement) && patchElement.GetString() == "0xCC")
                    sawEnabledCc = true;
            }
            Assert.True(sawEnabledCc, "vb6/status did not report an Enabled breakpoint with patchByte 0xCC (full dump: " + DumpServerLogs(server, stderrTask) + ")");

            // --- stopped ---
            var stopped1 = await protocol.ExpectEventAsync(Dap.Stopped, TimeSpan.FromSeconds(20));
            Assert.Equal(Dap.ReasonBreakpoint, stopped1.BodyValue("reason").GetString());
            int stoppedThreadId = stopped1.BodyValue("threadId").GetInt32();
            Assert.True(stoppedThreadId > 0);

            // The engine's stopped pc (reported through vb6/status) must be at a
            // patched Sleep/SleepEx entry. On WOW64 the exception address IS the
            // patched instruction, so accept entry and entry+1.
            protocol.Send(Dap.Vb6Status, new { });
            var stoppedStatus = await protocol.ExpectResponseAsync(Dap.Vb6Status, TimeSpan.FromSeconds(10));
            string ip = stoppedStatus.BodyValue("instructionPointer").GetString()!;
            long stoppedPc = Convert.ToInt64(ip[2..], 16);
            bool pcNearPatch = stoppedPc == sleep - 1 || stoppedPc == sleep || stoppedPc == sleep + 1 ||
                               stoppedPc == sleepEx - 1 || stoppedPc == sleepEx || stoppedPc == sleepEx + 1;
            Assert.True(pcNearPatch,
                $"stopped pc 0x{stoppedPc:X} is not near Sleep (0x{sleep:X}) or SleepEx (0x{sleepEx:X}) (full dump: {DumpServerLogs(server, stderrTask)})");

            // --- vb6/stack -> vb6/scopes -> vb6/variables -> vb6/evaluate (read-only tools) ---
            protocol.Send(Dap.Vb6Stack, new { });
            var stackTool = await protocol.ExpectResponseAsync(Dap.Vb6Stack, TimeSpan.FromSeconds(10));
            Assert.Equal("stopped", stackTool.BodyValue("state").GetString());
            Assert.True(stackTool.BodyValue("stopped").GetBoolean());
            JsonElement toolFrames = stackTool.BodyValue("frames");
            Assert.True(toolFrames.ValueKind == JsonValueKind.Array && toolFrames.GetArrayLength() > 0,
                "vb6/stack returned no frames (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            int toolFrameId = toolFrames[0].GetProperty("id").GetInt32();

            protocol.Send(Dap.Vb6Scopes, new { frameId = toolFrameId });
            var scopesTool = await protocol.ExpectResponseAsync(Dap.Vb6Scopes, TimeSpan.FromSeconds(10));
            Assert.True(scopesTool.success != false, "vb6/scopes was rejected: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement toolScopes = scopesTool.BodyValue("scopes");
            Assert.True(toolScopes.ValueKind == JsonValueKind.Array && toolScopes.GetArrayLength() > 0,
                "vb6/scopes returned no scopes (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            int toolVariablesRef = toolScopes[0].GetProperty("variablesReference").GetInt32();

            protocol.Send(Dap.Vb6Variables, new { variablesReference = toolVariablesRef });
            var variablesTool = await protocol.ExpectResponseAsync(Dap.Vb6Variables, TimeSpan.FromSeconds(10));
            Assert.True(variablesTool.success != false, "vb6/variables was rejected: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement toolVariables = variablesTool.BodyValue("variables");
            Assert.True(toolVariables.ValueKind == JsonValueKind.Array && toolVariables.GetArrayLength() > 0,
                "vb6/variables returned no variables (full dump: " + DumpServerLogs(server, stderrTask) + ")");

            protocol.Send(Dap.Vb6Evaluate, new { expression = "1+(2*3)", frameId = toolFrameId });
            var evaluateTool = await protocol.ExpectResponseAsync(Dap.Vb6Evaluate, TimeSpan.FromSeconds(10));
            Assert.True(evaluateTool.success != false, "vb6/evaluate rejected a valid constant expression: " + DumpServerLogs(server, stderrTask, protocol));
            Assert.Equal("7", evaluateTool.BodyValue("result").GetString());
            Assert.Equal("Long", evaluateTool.BodyValue("type").GetString());

            // Agent-facing one-call view and compact status must agree with the stop.
            protocol.Send(Dap.Vb6Snapshot, new { maxFrames = 4 });
            var snapshot = await protocol.ExpectResponseAsync(Dap.Vb6Snapshot, TimeSpan.FromSeconds(10));
            Assert.True(snapshot.BodyValue("stopped").GetBoolean());
            Assert.Equal(toolFrameId, snapshot.BodyValue("topFrameId").GetInt32());
            Assert.True(snapshot.BodyValue("frames").GetArrayLength() <= 4);
            Assert.Equal(JsonValueKind.Array, snapshot.BodyValue("arguments").ValueKind);

            protocol.Send(Dap.Vb6Status, new { compact = true });
            var compactStatus = await protocol.ExpectResponseAsync(Dap.Vb6Status, TimeSpan.FromSeconds(10));
            Assert.True(compactStatus.BodyValue("stopped").GetBoolean());
            Assert.True(compactStatus.BodyValue("stopSequence").GetInt32() >= 1);
            Assert.Equal(0, compactStatus.BodyValue("modules").GetArrayLength());

            // Read-only tools must fail explicitly on stale ids / unknown names.
            protocol.Send(Dap.Vb6Scopes, new { frameId = 999999 });
            var staleScopes = await protocol.ExpectResponseAsync(Dap.Vb6Scopes, TimeSpan.FromSeconds(10));
            Assert.False(staleScopes.success != false, "vb6/scopes must reject an unknown frameId");
            protocol.Send(Dap.Vb6Variables, new { variablesReference = 999999 });
            var staleVariables = await protocol.ExpectResponseAsync(Dap.Vb6Variables, TimeSpan.FromSeconds(10));
            Assert.False(staleVariables.success != false, "vb6/variables must reject an unknown variablesReference");
            protocol.Send(Dap.Vb6Evaluate, new { expression = "totallyUnknownSymbol", frameId = toolFrameId });
            var failedEvaluate = await protocol.ExpectResponseAsync(Dap.Vb6Evaluate, TimeSpan.FromSeconds(10));
            Assert.False(failedEvaluate.success != false, "vb6/evaluate must reject an unresolvable expression");

            // --- stack ---
            protocol.Send(Dap.StackTrace, new { threadId = stoppedThreadId });
            var stack = await protocol.ExpectResponseAsync(Dap.StackTrace, TimeSpan.FromSeconds(10));
            JsonElement stackFrames = stack.BodyValue("stackFrames");
            Assert.True(stackFrames.ValueKind == JsonValueKind.Array && stackFrames.GetArrayLength() > 0,
                "stackTrace returned no frames (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            int standardTopFrameId = stackFrames[0].GetProperty("id").GetInt32();

            // --- interleaved standard/custom stack must NOT stale the stop's ids.
            // Regression: BuildStackFrames() used to clear and rebuild frame ids on
            // every stack request, so VS Code's held frame/variablesReference died
            // ("frame is no longer available") as soon as either interface was
            // re-requested during the same stop.
            protocol.Send(Dap.StackTrace, new { threadId = stoppedThreadId });
            var stack2 = await protocol.ExpectResponseAsync(Dap.StackTrace, TimeSpan.FromSeconds(10));
            JsonElement stackFrames2 = stack2.BodyValue("stackFrames");
            Assert.True(stackFrames2.ValueKind == JsonValueKind.Array && stackFrames2.GetArrayLength() > 0,
                "repeated stackTrace returned no frames (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            Assert.Equal(stackFrames[0].GetProperty("id").GetInt32(), stackFrames2[0].GetProperty("id").GetInt32());
            Assert.Equal(stackFrames[0].GetProperty("name").GetString(), stackFrames2[0].GetProperty("name").GetString());

            // custom stack interface must agree with the standard one.
            protocol.Send(Dap.Vb6Stack, new { });
            var stackTool2 = await protocol.ExpectResponseAsync(Dap.Vb6Stack, TimeSpan.FromSeconds(10));
            JsonElement toolFrames2 = stackTool2.BodyValue("frames");
            Assert.True(toolFrames2.ValueKind == JsonValueKind.Array && toolFrames2.GetArrayLength() > 0,
                "vb6/stack returned no frames after a repeated stackTrace (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            Assert.Equal(standardTopFrameId, toolFrames2[0].GetProperty("id").GetInt32());

            // the FIRST frame id handed out (before any repetition) must still resolve,
            // and its scope/variables references must still read the same values.
            protocol.Send(Dap.Vb6Scopes, new { frameId = toolFrameId });
            var scopesAgain = await protocol.ExpectResponseAsync(Dap.Vb6Scopes, TimeSpan.FromSeconds(10));
            Assert.True(scopesAgain.success != false,
                "vb6/scopes rejected the original frameId after interleaved stack requests: " + DumpServerLogs(server, stderrTask, protocol));
            int variablesRefAgain = scopesAgain.BodyValue("scopes")[0].GetProperty("variablesReference").GetInt32();
            Assert.Equal(toolVariablesRef, variablesRefAgain);

            protocol.Send(Dap.Vb6Variables, new { variablesReference = variablesRefAgain });
            var variablesAgain = await protocol.ExpectResponseAsync(Dap.Vb6Variables, TimeSpan.FromSeconds(10));
            Assert.True(variablesAgain.success != false,
                "vb6/variables rejected the original variablesReference after interleaved stack requests: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement variablesAgainList = variablesAgain.BodyValue("variables");
            Assert.True(variablesAgainList.ValueKind == JsonValueKind.Array && variablesAgainList.GetArrayLength() > 0,
                "vb6/variables returned no variables on re-read (full dump: " + DumpServerLogs(server, stderrTask) + ")");

            protocol.Send(Dap.Vb6Evaluate, new { expression = "1+(2*3)", frameId = toolFrameId });
            var evaluateAgain = await protocol.ExpectResponseAsync(Dap.Vb6Evaluate, TimeSpan.FromSeconds(10));
            Assert.True(evaluateAgain.success != false,
                "vb6/evaluate rejected the original frameId after interleaved stack requests: " + DumpServerLogs(server, stderrTask, protocol));

            // standard scopes/variables must work on the same frame too.
            protocol.Send(Dap.Scopes, new { frameId = standardTopFrameId });
            var standardScopes = await protocol.ExpectResponseAsync(Dap.Scopes, TimeSpan.FromSeconds(10));
            Assert.True(standardScopes.success != false,
                "standard scopes rejected the frameId: " + DumpServerLogs(server, stderrTask, protocol));
            int standardVariablesRef = standardScopes.BodyValue("scopes")[0].GetProperty("variablesReference").GetInt32();
            protocol.Send(Dap.Variables, new { variablesReference = standardVariablesRef });
            var standardVariables = await protocol.ExpectResponseAsync(Dap.Variables, TimeSpan.FromSeconds(10));
            Assert.True(standardVariables.success != false,
                "standard variables rejected the reference from scopes: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement standardVariablesList = standardVariables.BodyValue("variables");
            Assert.True(standardVariablesList.ValueKind == JsonValueKind.Array && standardVariablesList.GetArrayLength() > 0,
                "standard variables returned no variables (full dump: " + DumpServerLogs(server, stderrTask) + ")");

            // --- canonical stopped sequence: stack -> scopes -> variables -> evaluate,
            // asserted IN ORDER with values captured before continue. Standard DAP
            // evaluate with a frameId is the Watch/Variables expression path that
            // failed in the live run ("frame is no longer available").
            protocol.Send(Dap.StackTrace, new { threadId = stoppedThreadId });
            var canonicalStack = await protocol.ExpectResponseAsync(Dap.StackTrace, TimeSpan.FromSeconds(10));
            JsonElement canonicalFrames = canonicalStack.BodyValue("stackFrames");
            Assert.True(canonicalFrames.ValueKind == JsonValueKind.Array && canonicalFrames.GetArrayLength() > 0,
                "canonical stackTrace returned no frames (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            int canonicalFrameId = canonicalFrames[0].GetProperty("id").GetInt32();
            // Frames must expose the inspection contract fields the UI consumes.
            Assert.True(canonicalFrames[0].TryGetProperty("entryBreak", out _),
                "stack frame is missing entryBreak (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            Assert.True(canonicalFrames[0].TryGetProperty("name", out var canonicalName) &&
                        !string.IsNullOrWhiteSpace(canonicalName.GetString()),
                "stack frame must have a non-empty name");

            protocol.Send(Dap.Scopes, new { frameId = canonicalFrameId });
            var canonicalScopes = await protocol.ExpectResponseAsync(Dap.Scopes, TimeSpan.FromSeconds(10));
            Assert.True(canonicalScopes.success != false,
                "canonical scopes failed: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement canonicalScopesList = canonicalScopes.BodyValue("scopes");
            Assert.True(canonicalScopesList.ValueKind == JsonValueKind.Array && canonicalScopesList.GetArrayLength() > 0,
                "canonical scopes returned no scopes");
            int canonicalVariablesRef = canonicalScopesList[0].GetProperty("variablesReference").GetInt32();

            protocol.Send(Dap.Variables, new { variablesReference = canonicalVariablesRef });
            var canonicalVariables = await protocol.ExpectResponseAsync(Dap.Variables, TimeSpan.FromSeconds(10));
            Assert.True(canonicalVariables.success != false,
                "canonical variables failed: " + DumpServerLogs(server, stderrTask, protocol));
            JsonElement canonicalVariablesList = canonicalVariables.BodyValue("variables");
            Assert.True(canonicalVariablesList.ValueKind == JsonValueKind.Array && canonicalVariablesList.GetArrayLength() > 0,
                "canonical variables returned no variables");
            string firstReadRaw = canonicalVariablesList.GetRawText();

            protocol.Send(Dap.Evaluate, new { expression = "1+(2*3)", frameId = canonicalFrameId });
            var canonicalEvaluate = await protocol.ExpectResponseAsync(Dap.Evaluate, TimeSpan.FromSeconds(10));
            Assert.True(canonicalEvaluate.success != false,
                "standard evaluate rejected a valid expression on the stopped frame: " + DumpServerLogs(server, stderrTask, protocol));
            Assert.Equal("7", canonicalEvaluate.BodyValue("result").GetString());

            // Value stability: another stack-interface round-trip mid-stop must not
            // change ids or the rendered values behind them.
            protocol.Send(Dap.Vb6Stack, new { });
            _ = await protocol.ExpectResponseAsync(Dap.Vb6Stack, TimeSpan.FromSeconds(10));
            protocol.Send(Dap.Variables, new { variablesReference = canonicalVariablesRef });
            var canonicalVariablesReread = await protocol.ExpectResponseAsync(Dap.Variables, TimeSpan.FromSeconds(10));
            Assert.True(canonicalVariablesReread.success != false,
                "variables re-read failed after another stack request: " + DumpServerLogs(server, stderrTask, protocol));
            Assert.Equal(firstReadRaw, canonicalVariablesReread.BodyValue("variables").GetRawText());

            protocol.Send(Dap.Evaluate, new { expression = "1+(2*3)", frameId = canonicalFrameId });
            var canonicalEvaluateReread = await protocol.ExpectResponseAsync(Dap.Evaluate, TimeSpan.FromSeconds(10));
            Assert.True(canonicalEvaluateReread.success != false,
                "standard evaluate failed on re-read: " + DumpServerLogs(server, stderrTask, protocol));
            Assert.Equal("7", canonicalEvaluateReread.BodyValue("result").GetString());

            // --- continue -> second stopped (restore/reapply cycle through the adapter) ---
            protocol.Send(Dap.ContinueValue, new { threadId = stoppedThreadId });
            _ = await protocol.ExpectEventAsync(Dap.Continued, TimeSpan.FromSeconds(10));
            _ = await protocol.ExpectResponseAsync(Dap.ContinueValue, TimeSpan.FromSeconds(10));
            _ = await protocol.ExpectEventAsync(Dap.Stopped, TimeSpan.FromSeconds(20));

            // --- stale-after-resume: ids from the FIRST stop must be rejected once a
            // new stop supersedes them (invalidation is scoped to stop lifetime). ---
            protocol.Send(Dap.Vb6Scopes, new { frameId = toolFrameId });
            var staleAfterResume = await protocol.ExpectResponseAsync(Dap.Vb6Scopes, TimeSpan.FromSeconds(10));
            Assert.False(staleAfterResume.success != false,
                "vb6/scopes must reject a frameId from a superseded stop");
            protocol.Send(Dap.Vb6Evaluate, new { expression = "1+(2*3)", frameId = toolFrameId });
            var staleEvalAfterResume = await protocol.ExpectResponseAsync(Dap.Vb6Evaluate, TimeSpan.FromSeconds(10));
            Assert.False(staleEvalAfterResume.success != false,
                "vb6/evaluate must reject a frameId from a superseded stop");
            protocol.Send(Dap.Evaluate, new { expression = "1+(2*3)", frameId = toolFrameId });
            var staleStandardEval = await protocol.ExpectResponseAsync(Dap.Evaluate, TimeSpan.FromSeconds(10));
            Assert.False(staleStandardEval.success != false,
                "standard evaluate must reject a frameId from a superseded stop");
            protocol.Send(Dap.Scopes, new { frameId = toolFrameId });
            var staleStandardScopes = await protocol.ExpectResponseAsync(Dap.Scopes, TimeSpan.FromSeconds(10));
            Assert.False(staleStandardScopes.success != false,
                "standard scopes must reject a frameId from a superseded stop");

            // the NEW stop must hand out fresh, working ids.
            protocol.Send(Dap.Vb6Stack, new { });
            var stackToolNew = await protocol.ExpectResponseAsync(Dap.Vb6Stack, TimeSpan.FromSeconds(10));
            JsonElement toolFramesNew = stackToolNew.BodyValue("frames");
            Assert.True(toolFramesNew.ValueKind == JsonValueKind.Array && toolFramesNew.GetArrayLength() > 0,
                "vb6/stack returned no frames for the second stop (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            int newFrameId = toolFramesNew[0].GetProperty("id").GetInt32();
            Assert.NotEqual(toolFrameId, newFrameId);
            protocol.Send(Dap.Vb6Scopes, new { frameId = newFrameId });
            var scopesNewStop = await protocol.ExpectResponseAsync(Dap.Vb6Scopes, TimeSpan.FromSeconds(10));
            Assert.True(scopesNewStop.success != false,
                "vb6/scopes rejected the new stop's frameId: " + DumpServerLogs(server, stderrTask, protocol));
            protocol.Send(Dap.Evaluate, new { expression = "1+(2*3)", frameId = newFrameId });
            var evaluateNewStop = await protocol.ExpectResponseAsync(Dap.Evaluate, TimeSpan.FromSeconds(10));
            Assert.True(evaluateNewStop.success != false,
                "standard evaluate rejected the new stop's frameId: " + DumpServerLogs(server, stderrTask, protocol));
            Assert.Equal("7", evaluateNewStop.BodyValue("result").GetString());

            // --- disconnect -> terminated; journal archived at session end ---
            protocol.Send(Dap.Disconnect, new { });
            _ = await protocol.ExpectEventAsync(Dap.Exited, TimeSpan.FromSeconds(10));
            _ = await protocol.ExpectEventAsync(Dap.Terminated, TimeSpan.FromSeconds(10));

            // --- journal archive assertions ---
            Assert.True(File.Exists(journal), "journal file was not written (full dump: " + DumpServerLogs(server, stderrTask) + ")");
            using var doc = JsonDocument.Parse(File.ReadAllText(journal));
            Assert.Equal("vb6dbg", doc.RootElement.GetProperty("app").GetString());
            Assert.Equal("stopped", doc.RootElement.GetProperty("status").GetProperty("state").GetString());

            bool sawStoppedJournalEntry = false;
            foreach (var entry in doc.RootElement.GetProperty("status").GetProperty("journal").EnumerateArray())
            {
                if (entry.GetString()!.Contains("stopped reason=breakpoint"))
                    sawStoppedJournalEntry = true;
            }
            Assert.True(sawStoppedJournalEntry, "journal archive does not record the breakpoint stop (full dump: " + DumpServerLogs(server, stderrTask) + ")");
        }
        catch (TimeoutException ex)
        {
            throw new Xunit.Sdk.XunitException(
                $"{ex.Message} (full dump: {DumpServerLogs(server, stderrTask)})");
        }
        finally
        {
            try { server.Kill(entireProcessTree: true); } catch { }
            server.WaitForExit(2000);
            if (childPid is { } pid && pid > 0)
            {
                try
                {
                    using var child = Process.GetProcessById(pid);
                    child.Kill(entireProcessTree: true);
                }
                catch { }
            }
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private static async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout, DapProtocol? drain = null)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            if (drain != null)
                await drain.DrainAsync(TimeSpan.FromMilliseconds(100));
            else
                await Task.Delay(100);
        }
        return condition();
    }

    /// <summary>
    /// Read the child's kernel32-base marker tolerantly, resolving the WOW64
    /// child-marker race: the child may still hold the file open (partial content)
    /// or be mid-write. Opens with read-sharing so the read never races the write,
    /// retries on transient IO errors, and only accepts the complete "K32=0x..."
    /// payload the child produces.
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
            return content.StartsWith("K32=0x", StringComparison.Ordinal) && content.IndexOf(";PID=", StringComparison.Ordinal) > "K32=0x".Length
                ? content
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string DumpWorkDir(string workDir)
        => string.Join(Environment.NewLine, Directory.Exists(workDir)
            ? Directory.GetFiles(workDir).Select(f => $"  {Path.GetFileName(f)}: {(new FileInfo(f).Length == 0 ? "<empty>" : File.ReadAllText(f))}")
            : new[] { "  <no workdir>" }) + Environment.NewLine;

    private static string DumpServerLogs(Process server, Task<string> stderrTask, DapProtocol? protocol = null)
    {
        var exited = server.HasExited;
        string stderr = stderrTask.IsCompleted ? stderrTask.Result : "stderr-not-yet-drained";
        string pending = protocol == null
            ? string.Empty
            : " pendingEvents=" + string.Join(" | ", protocol.PendingEventNames());
        return $"serverAlive={!exited} exitCode={(exited ? server.ExitCode : -1)}{pending} stderr={Environment.NewLine}{stderr}";
    }

    /// <summary>Minimal DAP client over the framed pipe. A single dedicated reader
    /// consumes every frame into a bounded inbox (so the server's stdout pipe never
    /// fills while we poll a side channel, exactly like a real client); all waiters
    /// block on the inbox with timeouts, and never race the stream.</summary>
    private sealed class DapProtocol : IDisposable
    {
        private readonly BlockingCollection<string> _inbox = new(
            new ConcurrentQueue<string>(), boundedCapacity: 8192);
        private readonly Stream _input;
        private readonly Task _readerTask;
        private readonly List<DapMessage> _pendingEvents = new();
        private long _seq;

        public DapProtocol(Stream output, Stream input)
        {
            _input = input;     // what the server reads (our stdin)
            _readerTask = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        string? json = DapFraming.ReadMessage(output);
                        if (json == null) break;
                        _inbox.Add(json, CancellationToken.None);
                    }
                }
                catch { }
                _inbox.CompleteAdding();
            });
        }

        public void Dispose()
        {
            try { _inbox.CompleteAdding(); _readerTask.Wait(500); } catch { }
            _inbox.Dispose();
        }

        public string[] PendingEventNames()
            => _pendingEvents.Select(e =>
            {
                string? text = null;
                if (e.body is { } body && body.TryGetProperty("output", out var outputElement))
                    text = outputElement.GetString();
                return e.type == "event" ? $"{e.@event}:{text}" : $"{e.command}:success={e.success}";
            }).ToArray();

        /// <summary>Keeps pulling currently-available frames for the window even
        /// though we are not waiting on a specific one yet.</summary>
        public async Task DrainAsync(TimeSpan window)
        {
            var deadline = DateTime.UtcNow + window;
            while (DateTime.UtcNow < deadline)
            {
                if (!_inbox.TryTake(out string? json, TimeSpan.FromMilliseconds(50)))
                    return; // nothing pending right now
                var msg = JsonSerializer.Deserialize<DapMessage>(json);
                if (msg != null) _pendingEvents.Add(msg);
            }
        }

        public void Send(string command, object? arguments)
        {
            string json = JsonSerializer.Serialize(new
            {
                seq = ++_seq,
                type = "request",
                command,
                arguments,
            });
            DapFraming.WriteMessage(_input, json);
        }

        public Task<DapMessage> ExpectEventAsync(string name, TimeSpan timeout)
            => WaitMessageAsync("event", name, null, timeout);

        public Task<DapMessage> ExpectResponseAsync(string command, TimeSpan timeout)
            => WaitMessageAsync("response", null, command, timeout);

        private async Task<DapMessage> WaitMessageAsync(string type, string? name, string? command, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                foreach (var ev in _pendingEvents)
                {
                    if (Matches(ev, type, name, command)) { _pendingEvents.Remove(ev); return ev; }
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    throw new TimeoutException($"timed out waiting for {type}:{(name ?? command)}");

                if (!_inbox.TryTake(out string? json, remaining))
                    throw new TimeoutException($"timed out waiting for {type}:{(name ?? command)}");
                var msg = JsonSerializer.Deserialize<DapMessage>(json);
                if (msg != null) _pendingEvents.Add(msg);
            }
        }

        private static bool Matches(DapMessage msg, string type, string? name, string? command)
        {
            if (msg.type != type) return false;
            if (type == "event") return msg.@event == name;
            return command == null || msg.command == command;
        }
    }
}

internal static class DapMessageExtensions
{
    public static JsonElement BodyValue(this DapMessage message, string name)
    {
        if (message.body is not { } body)
            throw new InvalidOperationException($"response/event has no body for '{name}'");
        return body.TryGetProperty(name, out var value)
            ? value
            : throw new InvalidOperationException($"body has no '{name}'");
    }
}