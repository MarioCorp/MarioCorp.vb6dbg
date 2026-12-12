namespace Vb6Debugger.Core.Model;

/// <summary>
/// Identifies a specific location in the target process.
/// </summary>
public readonly record struct TargetAddress(
    IntPtr Address,
    string? ModuleName = null,
    ulong ModuleOffset = 0);
