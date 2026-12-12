using System.Reflection;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Dap;
using Xunit;
using ModelParameterInfo = Vb6Debugger.Core.Model.ParameterInfo;

namespace Vb6Debugger.Dap.Tests;

/// <summary>
/// Presentation of local and parameter entries in the DAP Variables response.
/// <c>isByRef</c> is meaningful for parameters (ByRef passing) but not for locals,
/// so local entries must not carry it. Parameter entries must keep it.
/// </summary>
public sealed class LocalsPresentationTests
{
    private static object InvokeToDap(Vb6DebugAdapter adapter, Type argumentType, object argument)
    {
        MethodInfo? method = typeof(Vb6DebugAdapter).GetMethod(
            "ToDapVariable",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: new[] { argumentType },
            modifiers: null);
        Assert.NotNull(method);
        object? result = method!.Invoke(adapter, new[] { argument });
        Assert.NotNull(result);
        return result!;
    }

    private static Vb6DebugAdapter NewAdapter()
        => new(new MemoryStream(), new MemoryStream(), CancellationToken.None);

    [Fact]
    public void LocalEntry_DoesNotCarryIsByRef()
    {
        var local = new LocalInfo
        {
            Name = "total",
            DataType = Vb6DataType.Long,
            Address = new IntPtr(0x1000),
        };

        object entry = InvokeToDap(NewAdapter(), typeof(LocalInfo), local);

        Assert.Null(entry.GetType().GetProperty("isByRef"));
        Assert.Equal("total", entry.GetType().GetProperty("name")!.GetValue(entry));
    }

    [Fact]
    public void ParameterEntry_KeepsIsByRef()
    {
        var parameter = new ModelParameterInfo
        {
            Name = "amount",
            DataType = Vb6DataType.Long,
            Address = new IntPtr(0x2000),
            IsByRef = true,
        };

        object entry = InvokeToDap(NewAdapter(), typeof(ModelParameterInfo), parameter);

        PropertyInfo? isByRef = entry.GetType().GetProperty("isByRef");
        Assert.NotNull(isByRef);
        Assert.Equal(true, isByRef!.GetValue(entry));
    }

    [Fact]
    public void LocalEntry_WithoutObjectMembers_HasNoVariablesReference()
    {
        // A plain local with no decoded object members must report variablesReference 0.
        var local = new LocalInfo
        {
            Name = "count",
            DataType = Vb6DataType.Integer,
        };

        object entry = InvokeToDap(NewAdapter(), typeof(LocalInfo), local);

        Assert.Equal(0, entry.GetType().GetProperty("variablesReference")!.GetValue(entry));
    }

    private static Vb6ArrayInfo SmallLongArray() => new()
    {
        Descriptor = new IntPtr(0x5000),
        ElementVt = 3,
        ElementType = Vb6DataType.Long,
        Dimensions = new[] { new Vb6ArrayDimension(1, 2), new Vb6ArrayDimension(0, 2) },
        TotalElements = 4,
        Elements = new[]
        {
            Vb6Value.Create(Vb6DataType.Long, 10), Vb6Value.Create(Vb6DataType.Long, 20),
            Vb6Value.Create(Vb6DataType.Long, 11), Vb6Value.Create(Vb6DataType.Long, 21),
        },
    };

    [Fact]
    public void LocalEntry_WithArrayChildren_HasReferenceAndIndexedChildren()
    {
        var array = SmallLongArray();
        var local = new LocalInfo
        {
            Name = "grid",
            DataType = Vb6DataType.Array,
            Value = Vb6Value.Create(Vb6DataType.Array, array),
            ObjectMembers = array.AsObjectRef(),
        };

        var adapter = NewAdapter();
        object entry = InvokeToDap(adapter, typeof(LocalInfo), local);

        Assert.Equal("Long()", entry.GetType().GetProperty("type")!.GetValue(entry));
        Assert.Equal("Long(1 To 2, 0 To 1) {10, 20, 11, 21}", entry.GetType().GetProperty("value")!.GetValue(entry));
        int reference = (int)entry.GetType().GetProperty("variablesReference")!.GetValue(entry)!;
        Assert.NotEqual(0, reference);

        var byReference = (System.Collections.IDictionary)typeof(Vb6DebugAdapter)
            .GetField("_variablesByReference", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(adapter)!;
        var children = ((IEnumerable<object>)byReference[reference]!).ToList();
        string[] names = children.Select(c => (string)c.GetType().GetProperty("name")!.GetValue(c)!).ToArray();
        Assert.Equal(new[] { "(1, 0)", "(2, 0)", "(1, 1)", "(2, 1)" }, names);
        Assert.Equal("21", children[3].GetType().GetProperty("value")!.GetValue(children[3]));
    }

    [Fact]
    public void ObjectReferenceCache_IsClearedWhenAStopIsInvalidated()
    {
        var adapter = NewAdapter();
        var array = SmallLongArray();
        var local = new LocalInfo { Name = "grid", DataType = Vb6DataType.Array, Value = Vb6Value.Create(Vb6DataType.Array, array), ObjectMembers = array.AsObjectRef() };

        object first = InvokeToDap(adapter, typeof(LocalInfo), local);
        int firstReference = (int)first.GetType().GetProperty("variablesReference")!.GetValue(first)!;

        typeof(Vb6DebugAdapter).GetMethod("InvalidateStopCaches", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(adapter, null);

        // A later stop with the same descriptor address must get a reference that resolves to its children.
        object second = InvokeToDap(adapter, typeof(LocalInfo), local);
        int secondReference = (int)second.GetType().GetProperty("variablesReference")!.GetValue(second)!;
        var byReference = (System.Collections.IDictionary)typeof(Vb6DebugAdapter)
            .GetField("_variablesByReference", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(adapter)!;

        Assert.NotEqual(0, secondReference);
        Assert.NotEqual(firstReference, secondReference);
        Assert.True(byReference.Contains(secondReference), "reference must resolve to children after the stop was invalidated");
    }
}
