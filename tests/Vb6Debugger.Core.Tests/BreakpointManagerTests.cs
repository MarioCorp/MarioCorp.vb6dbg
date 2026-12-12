using Xunit;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Tests;

public class BreakpointManagerTests
{
    [Fact]
    public void TransactionalClaimDoesNotEnableBeforeConfirm()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint(@"C:\src\App\Customer.cls", 2090);
        Assert.Equal(BreakpointState.Pending, bp.State);

        IntPtr address = (IntPtr)0x10000;
        Assert.True(manager.TryClaimAddress(bp.Id, address));

        // Claim alone must NOT flip the public state enabled — the patcher result is still unknown.
        Assert.Equal(BreakpointState.Pending, bp.State);

        manager.ConfirmAddress(bp.Id, address);
        Assert.Equal(BreakpointState.Enabled, bp.State);
        Assert.Null(bp.PendingReason);
    }

    [Fact]
    public void FailedClaimCanBeUndoneAndRetried()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint(@"C:\src\App\Customer.cls", 2090);
        IntPtr address = (IntPtr)0x10000;

        Assert.True(manager.TryClaimAddress(bp.Id, address));
        manager.UndoAddress(bp.Id, address);

        Assert.Empty(bp.Addresses);
        Assert.Equal(BreakpointState.Pending, bp.State);
        Assert.True(manager.TryClaimAddress(bp.Id, address), "address must be claimable again after undo");
    }

    [Fact]
    public void SeveralBreakpointsCanShareOneAddress_InClaimOrder()
    {
        var manager = new BreakpointManager();
        var first = manager.AddSourceBreakpoint("a.cls", 10);
        var second = manager.AddSourceBreakpoint("b.cls", 20);
        IntPtr address = (IntPtr)0x20000;

        Assert.True(manager.TryClaimAddress(first.Id, address));
        Assert.True(manager.TryClaimAddress(second.Id, address));
        Assert.True(manager.ResolveAddress(second.Id, address)); // idempotent per owner

        Assert.Equal(new[] { first.Id, second.Id }, manager.FindOwnersByAddress(address).Select(o => o.Id));
        Assert.Same(first, manager.FindByAddress(address));
        Assert.Equal(BreakpointState.Enabled, second.State);
    }

    [Fact]
    public void RemovingOneOwner_KeepsTheAddressForTheOthers()
    {
        var manager = new BreakpointManager();
        var first = manager.AddSourceBreakpoint("a.cls", 10);
        var second = manager.AddSourceBreakpoint("a.cls", 10);
        IntPtr address = (IntPtr)0x20000;
        manager.ResolveAddress(first.Id, address);
        manager.ResolveAddress(second.Id, address);

        Assert.Empty(manager.AddressesOrphanedByRemoving(new[] { first.Id }));
        manager.RemoveBreakpoints(new[] { first.Id });

        Assert.True(manager.HasOwners(address));
        Assert.Equal(new[] { second.Id }, manager.FindOwnersByAddress(address).Select(o => o.Id));

        Assert.Equal(new[] { address }, manager.AddressesOrphanedByRemoving(new[] { second.Id }));
        manager.RemoveBreakpoints(new[] { second.Id });
        Assert.False(manager.HasOwners(address));
        Assert.Null(manager.FindByAddress(address));
    }

    [Fact]
    public void UndoAndReinstate_ReleaseOnlyThatOwner()
    {
        var manager = new BreakpointManager();
        var first = manager.AddSourceBreakpoint("a.cls", 10);
        var second = manager.AddSourceBreakpoint("a.cls", 11);
        IntPtr address = (IntPtr)0x20000;
        manager.ResolveAddress(first.Id, address);
        manager.ResolveAddress(second.Id, address);

        manager.UndoAddress(first.Id, address);
        Assert.Equal(new[] { second.Id }, manager.FindOwnersByAddress(address).Select(o => o.Id));

        manager.TryClaimAddress(first.Id, address);
        manager.ReinstatePending(second.Id);
        Assert.Equal(new[] { first.Id }, manager.FindOwnersByAddress(address).Select(o => o.Id));
        Assert.Equal(BreakpointState.Pending, second.State);
    }

    [Fact]
    public void HookRemovalByAddress_NeverDeletesAUserBreakpointOnTheSameAddress()
    {
        var manager = new BreakpointManager();
        var hook = manager.AddFunctionBreakpoint("ldr-return", internalHook: true);
        var user = manager.AddSourceBreakpoint("a.cls", 10);
        IntPtr address = (IntPtr)0x20000;
        manager.ResolveAddress(hook.Id, address);
        manager.ResolveAddress(user.Id, address);

        manager.RemoveByAddress(address);

        Assert.Equal(new[] { user.Id }, manager.FindOwnersByAddress(address).Select(o => o.Id));
    }

    [Fact]
    public void SourceBreakpointCarriesFunctionContext()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint("a.cls", 2090, functionName: "UpdateDetails");

        Assert.Equal("UpdateDetails", bp.FunctionName);
        Assert.Equal(BreakpointState.Pending, bp.State);
    }

    [Fact]
    public void PendingReasonIsTrackedAndClearedOnConfirm()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint("a.cls", 10);
        manager.SetPendingReason(bp.Id, "ambiguous: 2 candidates");
        Assert.Equal("ambiguous: 2 candidates", bp.PendingReason);

        IntPtr address = (IntPtr)0x30000;
        manager.TryClaimAddress(bp.Id, address);
        manager.ConfirmAddress(bp.Id, address);
        Assert.Null(bp.PendingReason);
    }

    [Fact]
    public void FindByAddressNormalizesInt3EipOffsets()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint("a.cls", 10);
        IntPtr patched = new(0x400000);
        Assert.True(manager.ResolveAddress(bp.Id, patched));

        // INT3 delivers EIP just past the patch (Stub+1), but the hit may also be
        // reported exactly on or one before the patched byte depending on provider.
        Assert.Same(bp, manager.FindByAddress(patched));
        Assert.Same(bp, manager.FindByAddress(patched - 1));
        Assert.Same(bp, manager.FindByAddress(patched + 1));
        Assert.Null(manager.FindByAddress(patched + 2));
        Assert.Null(manager.FindByAddress(patched - 2));
    }

    [Fact]
    public void PendingBreakpointRemainsInstallableAfterFailedInstall()
    {
        var manager = new BreakpointManager();
        var bp = manager.AddSourceBreakpoint("a.cls", 10);
        IntPtr address = new(0x500000);

        Assert.True(manager.TryClaimAddress(bp.Id, address));
        manager.UndoAddress(bp.Id, address); // failed patch write -> rollback

        Assert.Equal(BreakpointState.Pending, bp.State);
        Assert.True(manager.GetBreakpointsToInstall().Any(p => ReferenceEquals(p, bp)),
            "a rolled-back breakpoint must remain eligible for the next module-load resolution pass");
        Assert.True(manager.TryClaimAddress(bp.Id, address), "rollback must allow the next module-load pass to retry the same address");
    }
}
public class BreakpointReplaceTests
{
    private const string File = @"C:\src\App\Customer.cls";

    private static SourceBreakpointRequest R(int line, string? condition = null, string? hit = null, string? log = null)
        => new(line, condition, null, hit, log);

    [Fact]
    public void UnchangedBreakpoints_KeepIdAddressStateAndHitCount()
    {
        var manager = new BreakpointManager();
        var (first, _) = manager.ReplaceSourceBreakpoints(File, new[] { R(10), R(20, "n > 1") });
        manager.ResolveAddress(first[0].Id, (IntPtr)0x1000);
        first[0].HitCount = 7;

        // an edit elsewhere in the file: the same two breakpoints plus a new one
        var (second, dropped) = manager.ReplaceSourceBreakpoints(File, new[] { R(10), R(20, "n > 1"), R(30) });

        Assert.Empty(dropped);
        Assert.Same(first[0], second[0]);
        Assert.Same(first[1], second[1]);
        Assert.Equal(7, second[0].HitCount);
        Assert.Equal(BreakpointState.Enabled, second[0].State);
        Assert.Equal(new[] { first[0].Id }, manager.FindOwnersByAddress((IntPtr)0x1000).Select(b => b.Id));
        Assert.NotSame(first[0], second[2]);
        Assert.Equal(3, manager.All.Count);
    }

    [Fact]
    public void ChangedConditionOrRemovedLine_IsDroppedAndTheNewOneStartsFresh()
    {
        var manager = new BreakpointManager();
        var (first, _) = manager.ReplaceSourceBreakpoints(File, new[] { R(10), R(20, "n > 1"), R(30) });
        first[1].HitCount = 4;

        var (second, dropped) = manager.ReplaceSourceBreakpoints(File, new[] { R(10), R(20, "n > 2") });

        Assert.Same(first[0], second[0]);
        Assert.NotSame(first[1], second[1]);
        Assert.Equal(0, second[1].HitCount);
        Assert.Equal(new[] { first[1].Id, first[2].Id }.OrderBy(x => x), dropped.OrderBy(x => x));
    }

    [Fact]
    public void DuplicateRequestsOnOneLine_AreMatchedOneToOne()
    {
        var manager = new BreakpointManager();
        var (first, _) = manager.ReplaceSourceBreakpoints(File, new[] { R(10), R(10, log: "x") });
        var (second, dropped) = manager.ReplaceSourceBreakpoints(File, new[] { R(10, log: "x"), R(10) });

        Assert.Empty(dropped);
        Assert.Same(first[1], second[0]);
        Assert.Same(first[0], second[1]);
    }

    [Fact]
    public void OtherFilesAndEngineHooks_AreNeverTouched()
    {
        var manager = new BreakpointManager();
        var other = manager.AddSourceBreakpoint(@"C:\src\App\Other.cls", 5);
        var hook = manager.AddFunctionBreakpoint("ldr-loaddll64", internalHook: true);

        var (_, dropped) = manager.ReplaceSourceBreakpoints(File, Array.Empty<SourceBreakpointRequest>());
        var (_, droppedFunctions) = manager.ReplaceFunctionBreakpoints(Array.Empty<FunctionBreakpointRequest>());

        Assert.Empty(dropped);
        Assert.Empty(droppedFunctions);
        Assert.Contains(other, manager.All);
        Assert.Contains(hook, manager.All);
    }

    [Fact]
    public void FunctionBreakpoints_AreReplacedByDifferenceToo()
    {
        var manager = new BreakpointManager();
        var (first, _) = manager.ReplaceFunctionBreakpoints(new[] { new FunctionBreakpointRequest("C.A", null, null, null), new FunctionBreakpointRequest("C.B", "n > 1", null, null) });
        var (second, dropped) = manager.ReplaceFunctionBreakpoints(new[] { new FunctionBreakpointRequest("c.a", null, null, null) });
        Assert.Same(first[0], second[0]);
        Assert.Equal(new[] { first[1].Id }, dropped);
    }
}
