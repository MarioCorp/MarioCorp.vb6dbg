using Vb6Debugger.Core.Model;

namespace Vb6Debugger.Core.Engine;

/// <summary>A client's request for one source breakpoint (one entry of a DAP setBreakpoints).</summary>
public sealed record SourceBreakpointRequest(int Line, string? Condition, string? FunctionName, string? HitCondition, string? LogMessage);

/// <summary>A client's request for one function breakpoint.</summary>
public sealed record FunctionBreakpointRequest(string Name, string? Condition, string? HitCondition, string? LogMessage);

/// <summary>
/// Manages breakpoints and tracks their resolved target addresses.
/// </summary>
public sealed class BreakpointManager
{
    private readonly object _lock = new();
    private readonly Dictionary<string, Breakpoint> _byId = new();
    // An address can carry several breakpoints (a condition and a logpoint on one line, a function breakpoint
    // and a line breakpoint on a procedure's first line, two requested lines that snap to one record).
    // One INT3 serves all of them, and each owner keeps its own condition, hit count and logpoint.
    private readonly Dictionary<IntPtr, List<string>> _addressToIds = new();
    private int _nextId;

    public IReadOnlyCollection<Breakpoint> All
    {
        get { lock (_lock) return _byId.Values.ToList(); }
    }

    public Breakpoint AddSourceBreakpoint(string file, int line, string? condition = null, string? functionName = null,
        string? hitCondition = null, string? logMessage = null)
    {
        lock (_lock)
        {
            var bp = new Breakpoint
            {
                Id = NextId(),
                Kind = BreakpointKind.Source,
                State = BreakpointState.Pending,
                SourceFile = file,
                SourceLine = line,
                Condition = condition,
                HitCondition = hitCondition,
                LogMessage = logMessage,
                FunctionName = functionName
            };
            _byId[bp.Id] = bp;
            return bp;
        }
    }

    public Breakpoint AddFunctionBreakpoint(string functionName, string? condition = null,
        string? hitCondition = null, string? logMessage = null, bool internalHook = false)
    {
        lock (_lock)
        {
            var bp = new Breakpoint
            {
                Id = NextId(),
                Kind = BreakpointKind.Function,
                State = BreakpointState.Pending,
                FunctionName = functionName,
                Condition = condition,
                HitCondition = hitCondition,
                LogMessage = logMessage,
                Internal = internalHook,
            };
            _byId[bp.Id] = bp;
            return bp;
        }
    }

    /// <summary>
    /// Replaces a file's source breakpoints with <paramref name="requests"/>, KEEPING every breakpoint whose
    /// line, function context, condition, hit condition and log message are unchanged: it keeps its id, its
    /// resolved address, its state and its hit count. Only new requests create breakpoints. The returned list
    /// has one breakpoint per request, in order. <c>Dropped</c> are the ids no request matches; the caller
    /// removes them (and lifts their patches) with <see cref="RemoveBreakpoints"/>.
    /// </summary>
    public (IReadOnlyList<Breakpoint> Breakpoints, IReadOnlyList<string> Dropped) ReplaceSourceBreakpoints(
        string file, IReadOnlyList<SourceBreakpointRequest> requests)
    {
        lock (_lock)
        {
            var unused = SourceBreakpointIds(file).Select(id => _byId[id]).ToList();
            var result = new List<Breakpoint>(requests.Count);
            foreach (var r in requests)
            {
                var match = unused.FirstOrDefault(b =>
                    b.SourceLine == r.Line &&
                    string.Equals(b.FunctionName, r.FunctionName, StringComparison.OrdinalIgnoreCase) &&
                    b.Condition == r.Condition && b.HitCondition == r.HitCondition && b.LogMessage == r.LogMessage);
                if (match != null) unused.Remove(match);
                result.Add(match ?? AddSourceBreakpoint(file, r.Line, r.Condition, r.FunctionName, r.HitCondition, r.LogMessage));
            }
            return (result, unused.Select(b => b.Id).ToList());
        }
    }

    /// <summary>The function-breakpoint counterpart of <see cref="ReplaceSourceBreakpoints"/>; engine hooks are never touched.</summary>
    public (IReadOnlyList<Breakpoint> Breakpoints, IReadOnlyList<string> Dropped) ReplaceFunctionBreakpoints(
        IReadOnlyList<FunctionBreakpointRequest> requests)
    {
        lock (_lock)
        {
            var unused = UserFunctionBreakpointIds().Select(id => _byId[id]).ToList();
            var result = new List<Breakpoint>(requests.Count);
            foreach (var r in requests)
            {
                var match = unused.FirstOrDefault(b =>
                    string.Equals(b.FunctionName, r.Name, StringComparison.OrdinalIgnoreCase) &&
                    b.Condition == r.Condition && b.HitCondition == r.HitCondition && b.LogMessage == r.LogMessage);
                if (match != null) unused.Remove(match);
                result.Add(match ?? AddFunctionBreakpoint(r.Name, r.Condition, r.HitCondition, r.LogMessage));
            }
            return (result, unused.Select(b => b.Id).ToList());
        }
    }

    /// <summary>Ids of the source breakpoints of one file (the set a client replacement removes).</summary>
    public IReadOnlyList<string> SourceBreakpointIds(string file)
    {
        lock (_lock)
            return _byId.Values
                .Where(bp => bp.Kind == BreakpointKind.Source &&
                             string.Equals(bp.SourceFile, file, StringComparison.OrdinalIgnoreCase))
                .Select(bp => bp.Id)
                .ToList();
    }

    /// <summary>Ids of the client's function breakpoints; engine hooks are never part of them.</summary>
    public IReadOnlyList<string> UserFunctionBreakpointIds()
    {
        lock (_lock)
            return _byId.Values
                .Where(bp => bp.Kind == BreakpointKind.Function && !bp.Internal)
                .Select(bp => bp.Id)
                .ToList();
    }

    public void RemoveSourceBreakpoints(string file)
    {
        lock (_lock) RemoveById(SourceBreakpointIds(file));
    }

    /// <summary>Remove breakpoints by id.</summary>
    public void RemoveBreakpoints(IEnumerable<string> ids)
    {
        lock (_lock) RemoveById(ids.ToList());
    }

    public void RemoveFunctionBreakpoints()
    {
        lock (_lock) RemoveById(UserFunctionBreakpointIds());
    }

    /// <summary>
    /// The addresses that would be left with no owner if <paramref name="ids"/> were removed: only those may
    /// lose their INT3. An address another breakpoint still owns must keep its patch.
    /// </summary>
    public IReadOnlyList<IntPtr> AddressesOrphanedByRemoving(IEnumerable<string> ids)
    {
        var removing = new HashSet<string>(ids);
        lock (_lock)
            return _addressToIds
                .Where(pair => pair.Value.All(removing.Contains))
                .Select(pair => pair.Key)
                .ToList();
    }

    /// <summary>True when some breakpoint owns exactly this address.</summary>
    public bool HasOwners(IntPtr address)
    {
        lock (_lock) return _addressToIds.TryGetValue(address, out var owners) && owners.Count > 0;
    }

    /// <summary>
    /// Associate a resolved target address with a breakpoint (after symbol
    /// resolution). Returns false if the address is already claimed by another bp.
    /// </summary>
    public bool ResolveAddress(string id, IntPtr address)
    {
        lock (_lock)
        {
            if (!TryClaimLocked(id, address)) return false;
            ConfirmAddress(id, address);
            return true;
        }
    }

    /// <summary>
    /// Claim a resolved address WITHOUT enabling the breakpoint. The caller must
    /// then call <see cref="ConfirmAddress"/> only after the patch write is verified,
    /// or <see cref="UndoAddress"/> if patching failed — this makes binding
    /// transactional so a breakpoint is never reported verified before its INT3
    /// write is confirmed.
    /// </summary>
    public bool TryClaimAddress(string id, IntPtr address)
    {
        lock (_lock) return TryClaimLocked(id, address);
    }

    /// <summary>Mark a claimed address as verified (enables the breakpoint).</summary>
    public void ConfirmAddress(string id, IntPtr address)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var bp)) return;
            if (!bp.Addresses.Any(a => a.Address == address)) return;
            bp.PendingReason = null;
            if (bp.State == BreakpointState.Pending)
                bp.State = BreakpointState.Enabled;
        }
    }

    /// <summary>Release a failed claim so the address can be retried.</summary>
    public void UndoAddress(string id, IntPtr address)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var bp)) return;
            if (!bp.Addresses.Any(a => a.Address == address)) return;
            bp.Addresses = bp.Addresses.Where(a => a.Address != address).ToList();
            ReleaseOwner(address, id);
        }
    }

    /// <summary>Set or clear the reason a breakpoint remains pending.</summary>
    public void SetPendingReason(string id, string? reason)
    {
        lock (_lock)
        {
            if (_byId.TryGetValue(id, out var bp)) bp.PendingReason = reason;
        }
    }

    /// <summary>
    /// Reset a breakpoint to the unresolved (Pending) state: release every resolved
    /// address and its patch claim so a later resolve pass re-computes targets (used
    /// when the component image re-maps at a new base after a surrogate recycle).
    /// </summary>
    public void ReinstatePending(string id)
    {
        lock (_lock)
        {
            if (!_byId.TryGetValue(id, out var bp)) return;
            foreach (var address in bp.Addresses)
                ReleaseOwner(address.Address, id);
            bp.Addresses = Array.Empty<TargetAddress>();
            bp.State = BreakpointState.Pending;
            bp.PendingReason = null;
            bp.BoundLine = null;
            bp.BindKind = null;
        }
    }

    private bool TryClaimLocked(string id, IntPtr address)
    {
        if (!_byId.TryGetValue(id, out var bp)) return false;

        var list = bp.Addresses.ToList();
        if (list.Any(a => a.Address == address)) return true; // idempotent per owner

        list.Add(new TargetAddress(address));
        bp.Addresses = list;
        if (!_addressToIds.TryGetValue(address, out var owners))
            _addressToIds[address] = owners = new List<string>();
        owners.Add(id); // claim order
        return true;
    }

    private void ReleaseOwner(IntPtr address, string id)
    {
        if (!_addressToIds.TryGetValue(address, out var owners)) return;
        owners.Remove(id);
        if (owners.Count == 0) _addressToIds.Remove(address);
    }

    /// <summary>
    /// The first breakpoint (in claim order) that owns a hit address; see <see cref="FindOwnersByAddress"/>
    /// for all of them.
    /// </summary>
    public Breakpoint? FindByAddress(IntPtr address) => FindOwnersByAddress(address).FirstOrDefault();

    /// <summary>
    /// Every breakpoint that owns a hit address, in claim order. An exact match wins; otherwise the address
    /// one before or one after is tried (the INT3 EIP sits on the instruction after the patch).
    /// </summary>
    public IReadOnlyList<Breakpoint> FindOwnersByAddress(IntPtr address)
    {
        lock (_lock)
        {
            foreach (var candidate in new[] { address, address - 1, address + 1 })
            {
                if (!_addressToIds.TryGetValue(candidate, out var ids)) continue;
                var owners = ids.Where(id => _byId.ContainsKey(id)).Select(id => _byId[id]).ToList();
                if (owners.Count > 0) return owners;
            }
            return Array.Empty<Breakpoint>();
        }
    }

    /// <summary>
    /// Remove the engine hooks owning a specific address. User breakpoints that share the address stay:
    /// a hook ending must never delete a client's breakpoint.
    /// </summary>
    public void RemoveByAddress(IntPtr address)
    {
        lock (_lock)
        {
            if (!_addressToIds.TryGetValue(address, out var ids)) return;
            RemoveById(ids.Where(id => _byId.TryGetValue(id, out var bp) && bp.Internal).ToList());
        }
    }

    public bool EvaluateCondition(Breakpoint bp, Func<string, bool>? evaluator = null)
    {
        if (evaluator is null) return true;
        if (bp.Condition is null) return true;
        return evaluator(bp.Condition);
    }

    /// <summary>Clear all breakpoints and their resolved addresses.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _byId.Clear();
            _addressToIds.Clear();
        }
    }

    public IReadOnlyList<Breakpoint> GetBreakpointsToInstall() =>
        All.Where(b => b.State != BreakpointState.Disabled).ToList();

    private void RemoveById(IEnumerable<string> ids)
    {
        foreach (var id in ids)
        {
            if (!_byId.Remove(id, out var bp)) continue;
            foreach (var address in bp.Addresses)
                ReleaseOwner(address.Address, id);
        }
    }

    private bool TryGet(string id, out Breakpoint bp) => _byId.TryGetValue(id, out bp!);

    private string NextId() => $"bp{++_nextId}";
}
