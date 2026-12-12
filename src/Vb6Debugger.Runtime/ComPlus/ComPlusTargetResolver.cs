namespace Vb6Debugger.Runtime.ComPlus;

/// <summary>
/// Result of <see cref="ComPlusTargetResolver.ResolveAsync"/>.
/// </summary>
public sealed class ComPlusTarget
{
    public required ComPlusProcess Process { get; init; }
    public required string ComponentDll { get; init; }
}

/// <summary>
/// Resolves "which process should I attach to" for a VB6 COM+ component.
///
/// A COM+ component is a DLL activated on demand; the surrogate dllhost.exe
/// that hosts it gets a brand new random PID at activation time. Attaching by
/// a fixed PID is therefore impossible. This resolver instead:
///   1. looks for a live dllhost that already has the component DLL loaded;
///   2. if not found, offers retry semantics — the caller re-activates the
///      component (client call), then resolves again.
/// </summary>
public sealed class ComPlusTargetResolver
{
    private readonly ComPlusProcessLocator _locator;

    public ComPlusTargetResolver(ComPlusProcessLocator? locator = null)
        => _locator = locator ?? new ComPlusProcessLocator();

    /// <summary>
    /// Locate the live host for <paramref name="componentDllName"/>.
    /// </summary>
    public ComPlusTarget? Resolve(string componentDllName)
    {
        ArgumentNullException.ThrowIfNull(componentDllName);
        return ResolveCore(componentDllName, listHosts: false);
    }

    public ComPlusTarget? Resolve(Guid applicationId, string componentDllName)
    {
        ArgumentNullException.ThrowIfNull(componentDllName);
        string component = Path.GetFileName(componentDllName);
        var host = _locator.GetRunningDllHosts().FirstOrDefault(process =>
            string.Equals(process.AppId, applicationId.ToString().ToUpperInvariant(), StringComparison.Ordinal) &&
            process.LoadedModules.Any(module =>
                string.Equals(Path.GetFileName(module), component, StringComparison.OrdinalIgnoreCase)));
        return host == null ? null : new ComPlusTarget
        {
            Process = host,
            ComponentDll = component
        };
    }

    /// <summary>
    /// Locate the live host, and if absent, return all running COM+ hosts so a
    /// UI can report "not activated yet — call the client, then retry".
    /// </summary>
    public ComPlusTarget? ResolveWithDiagnostics(string componentDllName, out IReadOnlyList<ComPlusProcess> allHosts)
    {
        allHosts = _locator.GetRunningDllHosts();
        return ResolveCore(componentDllName, listHosts: false);
    }

    private ComPlusTarget? ResolveCore(string componentDll, bool listHosts)
    {
        var host = _locator.FindHostingComponent(componentDll);
        if (host == null) return null;
        return new ComPlusTarget { Process = host, ComponentDll = Path.GetFileName(componentDll) };
    }

    /// <summary>
    /// Selects the activation-owned surrogate from a set of live COM+ hosts already
    /// filtered to the requested AppID. A host that was NOT present before activation
    /// ("fresh") wins over any pre-existing stale host; within the same freshness
    /// tier, a host with the component already loaded wins, then the most
    /// recently-started host. When <paramref name="requireComponentLoaded"/> is false,
    /// a fresh 32-bit surrogate for the AppID can be selected BEFORE the component DLL
    /// maps so the debugger attaches ahead of the first COM call.
    /// </summary>
    public static ComPlusProcess? PreferFreshHost(
        IReadOnlyList<ComPlusProcess> hosts,
        IReadOnlySet<uint> preExistingPids,
        string componentDllName,
        bool requireComponentLoaded = true)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        ArgumentNullException.ThrowIfNull(preExistingPids);
        string component = Path.GetFileName(componentDllName);

        bool HasComponent(ComPlusProcess p) =>
            p.LoadedModules.Any(m =>
                string.Equals(Path.GetFileName(m), component, StringComparison.OrdinalIgnoreCase));

        var candidates = requireComponentLoaded
            ? hosts.Where(HasComponent).ToList()
            : hosts.Where(p => p.IsWow64 || HasComponent(p)).ToList();
        if (candidates.Count == 0) return null;

        var fresh = candidates.Where(p => !preExistingPids.Contains(p.ProcessId)).ToList();
        var pool = fresh.Count > 0 ? fresh : candidates;
        return pool
            .OrderByDescending(HasComponent)
            .ThenByDescending(p => p.StartTimeUtcTicks)
            .First();
    }
}

/// <summary>
/// Polling helper for the "random PID" workflow: host processes come and go
/// whenever the COM+ app is recycled, so callers poll until the component DLL
/// shows up (i.e. after a client request activates it).
/// </summary>
public static class ComPlusTargetResolverExtensions
{
    /// <summary>
    /// Poll <see cref="ComPlusTargetResolver.Resolve"/> until a host is found,
    /// the timeout elapses, or <paramref name="cancellationToken"/> cancels.
    /// Poll interval defaults to 500 ms.
    /// </summary>
    public static async Task<ComPlusTarget?> ResolveWithRetryAsync(
        this ComPlusTargetResolver resolver,
        string componentDllName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var hit = resolver.Resolve(componentDllName);
            if (hit != null) return hit;
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken); }
            catch (OperationCanceledException) { return null; }
        }
        return null;
    }

    public static async Task<ComPlusTarget?> ResolveWithRetryAsync(
        this ComPlusTargetResolver resolver,
        Guid applicationId,
        string componentDllName,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var hit = resolver.Resolve(applicationId, componentDllName);
            if (hit != null) return hit;
            try { await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken); }
            catch (OperationCanceledException) { return null; }
        }
        return null;
    }
}