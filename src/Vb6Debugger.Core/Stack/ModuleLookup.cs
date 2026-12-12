namespace Vb6Debugger.Core.Stack;

/// <summary>Maps a code address to the module that owns it.</summary>
public static class ModuleLookup
{
    /// <summary>
    /// The module with the highest base address at or below <paramref name="address"/>, or null when the
    /// address is below every module. An address belongs to exactly one module; callers must not fall
    /// through to lower modules when that one has no symbols, or a frame outside the component makes
    /// the debugger open a symbol provider for every loaded DLL.
    /// </summary>
    public static KeyValuePair<IntPtr, string>? NearestAtOrBelow(IEnumerable<KeyValuePair<IntPtr, string>> modules, long address)
    {
        KeyValuePair<IntPtr, string>? best = null;
        foreach (var pair in modules)
        {
            long moduleBase = pair.Key.ToInt64();
            if (moduleBase <= address && (best is null || moduleBase > best.Value.Key.ToInt64()))
                best = pair;
        }
        return best;
    }
}
