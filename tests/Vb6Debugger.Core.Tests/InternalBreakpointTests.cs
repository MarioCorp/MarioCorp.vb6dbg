using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class InternalBreakpointTests
{
    [Fact]
    public void ReplacingFunctionBreakpoints_KeepsEngineHooks()
    {
        var manager = new BreakpointManager();
        var hook = manager.AddFunctionBreakpoint("ldr-loaddll64", internalHook: true);
        var user = manager.AddFunctionBreakpoint("Customer.Retrieve");
        manager.ResolveAddress(hook.Id, new IntPtr(0x7000));
        manager.ResolveAddress(user.Id, new IntPtr(0x8000));

        manager.RemoveFunctionBreakpoints();

        Assert.Same(hook, manager.FindByAddress(new IntPtr(0x7000)));
        Assert.Null(manager.FindByAddress(new IntPtr(0x8000)));
        Assert.Single(manager.All);
        Assert.True(manager.All.Single().Internal);
    }

    [Fact]
    public void UserFunctionBreakpoint_IsNotInternal()
    {
        var manager = new BreakpointManager();
        Assert.False(manager.AddFunctionBreakpoint("A.B").Internal);
        Assert.False(manager.AddSourceBreakpoint(@"C:\a.cls", 3).Internal);
    }
}

public sealed class SharedAddressHitDecisionTests
{
    private static Breakpoint Bp(BreakpointManager m, string? condition = null, string? hit = null, string? log = null)
        => m.AddSourceBreakpoint("a.cls", 10, condition, null, hit, log);

    private static BreakpointHitPolicy.HitDecision Decide(IEnumerable<Breakpoint> owners, Func<Breakpoint, (bool, string?)>? cond = null)
        => BreakpointHitPolicy.Decide(owners, cond ?? (_ => (true, null)), (_, expr) => $"<{expr}>");

    [Fact]
    public void PlainBreakpointAndLogpoint_StopAndLogOnTheSameHit()
    {
        var m = new BreakpointManager();
        var plain = Bp(m);
        var logpoint = Bp(m, log: "x={x}");

        var d = Decide(new[] { plain, logpoint });

        Assert.True(d.Stop);
        Assert.Equal(plain.Id, d.StopBreakpointId);
        Assert.Equal(new[] { (logpoint.Id, "x=<x>") }, d.Logs);
    }

    [Fact]
    public void AStoppingOwner_DoesNotFreezeItsNeighboursHitCounters()
    {
        var m = new BreakpointManager();
        var stopper = Bp(m);
        var counted = Bp(m, hit: "%2", log: "tick");

        Assert.Empty(Decide(new[] { stopper, counted }).Logs);              // hit 1: %2 not met
        Assert.Single(Decide(new[] { stopper, counted }).Logs);             // hit 2: met although stopper stopped both times
        Assert.Equal(2, counted.HitCount);
        Assert.Equal(2, stopper.HitCount);
    }

    [Fact]
    public void FalseCondition_SkipsTheOwnerWithoutCountingTheHit()
    {
        var m = new BreakpointManager();
        var conditional = Bp(m, condition: "n > 5");
        var plain = Bp(m);

        var d = Decide(new[] { conditional, plain }, b => (b == conditional ? false : true, null));

        Assert.True(d.Stop);
        Assert.Equal(plain.Id, d.StopBreakpointId);
        Assert.Equal(0, conditional.HitCount);
    }

    [Fact]
    public void OnlyFalseConditionsAndHitConditions_DoNotStop()
    {
        var m = new BreakpointManager();
        var conditional = Bp(m, condition: "n > 5");
        var third = Bp(m, hit: "3");

        var d = Decide(new[] { conditional, third }, _ => (false, null));
        Assert.False(d.Stop);
        Assert.Equal(1, third.HitCount); // `third` has no condition, so it counted this hit (1 of 3)
        Assert.Equal(0, conditional.HitCount);
    }

    [Fact]
    public void UnevaluableCondition_StopsFailOpen_AndReportsTheErrorOnTheStop()
    {
        var m = new BreakpointManager();
        var broken = Bp(m, condition: "Len(x) > 3");

        var d = Decide(new[] { broken }, _ => (true, "member not found: Len"));

        Assert.True(d.Stop);
        Assert.Equal("Len(x) > 3", d.Condition);
        Assert.Equal("member not found: Len", d.ConditionError);
    }

    [Fact]
    public void ConditionErrorOfANonStoppingOwner_IsNotAttachedToTheStop()
    {
        var m = new BreakpointManager();
        var brokenLog = Bp(m, condition: "bad(", log: "x");
        var plain = Bp(m);

        var d = Decide(new[] { brokenLog, plain }, b => (true, b == brokenLog ? "boom" : null));

        Assert.True(d.Stop);
        Assert.Equal(plain.Id, d.StopBreakpointId);
        Assert.Null(d.ConditionError);
    }
}
