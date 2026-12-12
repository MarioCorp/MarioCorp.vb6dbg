namespace Vb6Debugger.Runtime.ComPlus;

/// <summary>
/// Describes a running COM+ surrogate (dllhost.exe) and the components it hosts.
/// </summary>
public sealed class ComPlusProcess
{
    public required uint ProcessId { get; init; }
    public required string ProcessName { get; init; }
    public required string CommandLine { get; init; }
    public required long StartTimeUtcTicks { get; init; }

    /// <summary>Component DLL full paths observed loaded in this host (may be empty on access deny).</summary>
    public IReadOnlyList<string> LoadedModules { get; init; } = Array.Empty<string>();

    /// <summary>The COM+ AppID parsed from the command line (if present).</summary>
    public string? AppId { get; init; }

    public bool IsWow64 { get; init; }

    public override string ToString() => $"{ProcessName} (pid {ProcessId})";
}

/// <summary>
/// Locates the dllhost.exe surrogate that hosts a specific VB6 COM+ component.
///
/// Every COM+ activated component runs inside a randomly-PID'd dllhost.exe
/// launched as:   dllhost.exe /Processid:{AppID}.
///
/// PID is non-deterministic (the surrogate is spawned at activation time), so
/// this class locates the live host by two independent signals:
///   * AppID  — parsed from the process command line (covers multi-app hosts,
///              useful when the caller knows the COM+ application's GUID)
///   * Module — which component DLLs are actually loaded into the host
///              (the authoritative ground truth via EnumProcessModulesEx,
///              WOW64-aware, so a 64-bit host can still read 32-bit dllhost)
/// </summary>
public sealed class ComPlusProcessLocator
{
    private readonly string _surrogateExe;

    public ComPlusProcessLocator(string surrogateExe = "dllhost.exe")
        => _surrogateExe = surrogateExe;

    /// <summary>
    /// Find the live dllhost.exe that currently has the given component DLL
    /// loaded, e.g. "Customer.dll". Returns null when the component is not
    /// currently activated (nothing has called it yet / host already recycled).
    /// </summary>
    public ComPlusProcess? FindHostingComponent(string componentDllName)
    {
        ArgumentNullException.ThrowIfNull(componentDllName);
        string dll = Path.GetFileName(componentDllName);

        return GetRunningDllHosts()
            .FirstOrDefault(p => p.LoadedModules.Any(m =>
                string.Equals(Path.GetFileName(m), dll, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Find the live dllhost.exe running the given COM+ application GUID.
    /// </summary>
    public ComPlusProcess? FindHostingApplication(Guid appId)
    {
        string id = appId.ToString().ToUpperInvariant();
        return GetRunningDllHosts().FirstOrDefault(p => p.AppId == id);
    }

    /// <summary>
    /// Enumerate all dllhost.exe processes that are COM+ application surrogates.
    /// </summary>
    public IReadOnlyList<ComPlusProcess> GetRunningDllHosts()
    {
        var result = new List<ComPlusProcess>();

        foreach (var p in System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(_surrogateExe)))
        {
            try
            {
                uint pid = (uint)p.Id;
                string cmd;
                try { cmd = NativeProcess.ReadCommandLine(pid); }
                catch { cmd = string.Empty; }

                // Only treat as COM+ surrogate if we can identify it as one.
                var appId = ParseAppId(cmd);

                if (appId == null && cmd.Length == 0)
                    continue; // uninspectable and uninspectable identity: skip

                result.Add(new ComPlusProcess
                {
                    ProcessId = pid,
                    ProcessName = p.ProcessName,
                    CommandLine = cmd,
                    AppId = appId,
                    StartTimeUtcTicks = StartTimeUtcSafe(p),
                    IsWow64 = NativeProcess.IsWow64(pid),
                    LoadedModules = NativeProcess.EnumerateModulesEx(pid)
                });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                        or InvalidOperationException)
            {
                // Process exited mid-enumeration; skip.
            }
        }

        return result;
    }

    private static string? ParseAppId(string cmd)
    {
        // dllhost.exe /Processid:{GUID} — case-insensitive switch.
        const string token = "/processid:";
        int idx = cmd.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        string rest = cmd[(idx + token.Length)..].Trim();
        int nextSpace = rest.IndexOf(' ');
        if (nextSpace >= 0) rest = rest[..nextSpace];
        rest = rest.Replace("{", "").Replace("}", "");
        return Guid.TryParse(rest, out var g) ? g.ToString().ToUpperInvariant() : null;
    }

    /// <summary>Public test hook: raw command line string for a pid (Debug/verification).</summary>
    public string? DebugReadCommandLine(uint pid)
        => NativeProcess.ReadCommandLine(pid);

    public static long StartTimeUtcSafe(System.Diagnostics.Process p)
    {
        try { return p.StartTime.ToUniversalTime().Ticks; }
        catch { return 0; }
    }
}