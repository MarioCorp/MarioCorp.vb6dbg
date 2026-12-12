using Vb6Debugger.Core.Stack;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class ModuleLookupTests
{
    private static KeyValuePair<IntPtr, string> M(long baseAddress, string name) => new(new IntPtr(baseAddress), name);

    private static readonly KeyValuePair<IntPtr, string>[] Modules =
    {
        M(0x77620000, "0x77620000"),   // unnamed module (path unknown)
        M(0x11000000, "Component.dll"),
        M(0x768A0000, "ole32.dll"),
        M(0x00400000, "dllhost.exe"),
    };

    [Fact]
    public void AddressInsideTheComponent_ResolvesToTheComponent()
        => Assert.Equal("Component.dll", ModuleLookup.NearestAtOrBelow(Modules, 0x1100B105)!.Value.Value);

    [Fact]
    public void AddressAboveEveryModule_ResolvesToTheHighestOne_NotToALowerOne()
        => Assert.Equal("ole32.dll", ModuleLookup.NearestAtOrBelow(Modules, 0x76900000)!.Value.Value);

    [Fact]
    public void ExactBase_BelongsToThatModule()
        => Assert.Equal("0x77620000", ModuleLookup.NearestAtOrBelow(Modules, 0x77620000)!.Value.Value);

    [Fact]
    public void AddressBelowEveryModule_HasNoOwner()
        => Assert.Null(ModuleLookup.NearestAtOrBelow(Modules, 0x1000));

    [Fact]
    public void EmptyModuleList_HasNoOwner()
        => Assert.Null(ModuleLookup.NearestAtOrBelow(Array.Empty<KeyValuePair<IntPtr, string>>(), 0x1100B105));
}
