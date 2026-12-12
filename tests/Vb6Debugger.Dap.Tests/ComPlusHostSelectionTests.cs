using Vb6Debugger.Runtime.ComPlus;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

/// <summary>
/// Activation-owned PID selection: after COM+ activation the watcher must bind to
/// the surrogate created FOR the requested AppID+component and never to a stale
/// pre-existing host. Pure data-shape tests (no dllhost.exe required).
/// </summary>
public sealed class ComPlusHostSelectionTests
{
    private const string Component = "Customer.dll";

    private static ComPlusProcess Host(uint pid, bool componentLoaded, long startedMostRecent = 1) =>
        new()
        {
            ProcessId = pid,
            ProcessName = "dllhost",
            CommandLine = "/ProcessID:{11111111-2222-3333-4444-555555555555}",
            StartTimeUtcTicks = startedMostRecent,
            IsWow64 = true,
            LoadedModules = componentLoaded
                ? new[] { @"C:\deploy\" + Component }
                : Array.Empty<string>(),
        };

    [Fact]
    public void PreferFreshHost_SelectsFreshOverStale()
    {
        var stale = Host(1, componentLoaded: true);
        var fresh = Host(2, componentLoaded: true, startedMostRecent: 2);

        var selected = ComPlusTargetResolver.PreferFreshHost(
            new[] { stale, fresh }, new HashSet<uint> { 1 }, Component);

        Assert.NotNull(selected);
        Assert.Equal(2u, selected.ProcessId);
    }

    [Fact]
    public void PreferFreshHost_FallsBackToStaleWhenNothingFresh()
    {
        var stale = Host(1, componentLoaded: true, startedMostRecent: 5);
        var older = Host(3, componentLoaded: true, startedMostRecent: 2);

        // Newest of the pre-existing hosts is still a valid last-resort target.
        var selected = ComPlusTargetResolver.PreferFreshHost(
            new[] { older, stale }, new HashSet<uint> { 1, 3 }, Component);

        Assert.NotNull(selected);
        Assert.Equal(1u, selected.ProcessId);
    }

    [Fact]
    public void PreferFreshHost_IgnoresHostsWithoutTheComponent()
    {
        var freshOther = Host(2, componentLoaded: false, startedMostRecent: 99);

        var selected = ComPlusTargetResolver.PreferFreshHost(
            new[] { freshOther }, new HashSet<uint>(), Component);

        Assert.Null(selected);
    }

    [Fact]
    public void PreferFreshHost_EmptyHostsReturnsNull()
    {
        Assert.Null(ComPlusTargetResolver.PreferFreshHost(
            Array.Empty<ComPlusProcess>(), new HashSet<uint>(), Component));
    }

    [Fact]
    public void PreferFreshHost_EarlyAttach_SelectsFreshSurrogateBeforeComponentMaps()
    {
        var freshEarly = Host(7, componentLoaded: false, startedMostRecent: 10);

        var selected = ComPlusTargetResolver.PreferFreshHost(
            new[] { freshEarly }, new HashSet<uint>(), Component, requireComponentLoaded: false);

        Assert.NotNull(selected);
        Assert.Equal(7u, selected.ProcessId);
    }
}
