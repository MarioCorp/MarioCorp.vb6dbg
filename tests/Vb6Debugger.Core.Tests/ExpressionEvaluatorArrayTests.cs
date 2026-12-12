using Vb6Debugger.Core.Evaluation;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>Array subscripts and LBound/UBound over a decoded array window.</summary>
public sealed class ExpressionEvaluatorArrayTests
{
    // Long(1 To 3, 0 To 1): memory order (1,0) (2,0) (3,0) (1,1) (2,1) (3,1) = 10 20 30 11 21 31
    private static Vb6ArrayInfo Grid() => new()
    {
        Descriptor = new IntPtr(0x5000),
        ElementVt = 3,
        ElementType = Vb6DataType.Long,
        Dimensions = new[] { new Vb6ArrayDimension(1, 3), new Vb6ArrayDimension(0, 2) },
        TotalElements = 6,
        Elements = new[] { 10, 20, 30, 11, 21, 31 }.Select(v => (Vb6Value?)Vb6Value.Create(Vb6DataType.Long, v)).ToList(),
    };

    private static Vb6ArrayInfo List3() => new()
    {
        Descriptor = new IntPtr(0x6000),
        ElementVt = 12,
        ElementType = Vb6DataType.Variant,
        Dimensions = new[] { new Vb6ArrayDimension(0, 3) },
        TotalElements = 3,
        Elements = new List<Vb6Value?>
        {
            Vb6Value.Create(Vb6DataType.Long, 5),
            Vb6Value.Create(Vb6DataType.String, "abc"),
            Vb6Value.Create(Vb6DataType.Array, Grid()),
        },
    };

    private static StackFrame Frame(string name, Vb6ArrayInfo array) => new()
    {
        ReturnAddress = IntPtr.Zero,
        FramePointer = IntPtr.Zero,
        StackPointer = IntPtr.Zero,
        FunctionName = "Proc",
        Locals = new[] { new LocalInfo { Name = name, DataType = Vb6DataType.Array, Value = Vb6Value.Create(Vb6DataType.Array, array) } },
        MeObject = new Vb6ObjectRef
        {
            Address = new IntPtr(0x1F0000),
            TypeName = "Holder",
            Members = new[] { new LocalInfo { Name = "m_items", DataType = Vb6DataType.Array, Value = Vb6Value.Create(Vb6DataType.Array, List3()) } },
        },
    };

    private static EvaluationResult Eval(string expression, string name = "grid", Vb6ArrayInfo? array = null)
        => new ExpressionEvaluator().Evaluate(expression, Frame(name, array ?? Grid()));

    [Theory]
    [InlineData("grid(1, 0)", 10)]
    [InlineData("grid(2, 0)", 20)]
    [InlineData("grid(3, 0)", 30)]
    [InlineData("grid(1, 1)", 11)]
    [InlineData("grid(3, 1)", 31)]
    [InlineData("grid(1+1, 2-1)", 21)]
    [InlineData("GRID(3,1)", 31)]
    public void TwoDimensionalIndex_ReturnsTheElement(string expression, int expected)
    {
        var result = Eval(expression);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, Convert.ToInt32(result.Value!.Raw));
    }

    [Fact]
    public void IndexedElementCanBeUsedInArithmeticAndComparison()
    {
        Assert.Equal(true, Eval("grid(1, 1) + grid(2, 0) = 31").Value!.Raw);
    }

    [Theory]
    [InlineData("LBound(grid)", 1)]
    [InlineData("UBound(grid)", 3)]
    [InlineData("LBound(grid, 1)", 1)]
    [InlineData("UBound(grid, 1)", 3)]
    [InlineData("LBound(grid, 2)", 0)]
    [InlineData("UBound(grid, 2)", 1)]
    [InlineData("ubound(grid, 2) - lbound(grid, 2) + 1", 2)]
    public void BoundFunctions_FollowVbDimensionNumbering(string expression, int expected)
    {
        var result = Eval(expression);
        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, Convert.ToInt32(result.Value!.Raw));
    }

    [Theory]
    [InlineData("grid(0, 0)", "subscript out of range")]
    [InlineData("grid(4, 0)", "subscript out of range")]
    [InlineData("grid(1, 2)", "subscript out of range")]
    [InlineData("grid(1)", "2 dimension")]
    [InlineData("grid(1, 0, 0)", "2 dimension")]
    [InlineData("UBound(grid, 3)", "out of range")]
    [InlineData("UBound(grid, 0)", "out of range")]
    [InlineData("UBound(5)", "not an array")]
    [InlineData("grid(", "expected an expression")]
    [InlineData("grid(1", "missing closing parenthesis")]
    [InlineData("grid()", "expected an argument")]
    [InlineData("grid(1,", "expected an expression")]
    public void BadSubscriptsAndBounds_ReportClearly(string expression, string fragment)
    {
        var result = Eval(expression);
        Assert.False(result.Success);
        Assert.Contains(fragment, result.Error);
    }

    [Fact]
    public void IndexBeyondTheDecodedWindow_ExplainsWhy()
    {
        var big = new Vb6ArrayInfo
        {
            Descriptor = new IntPtr(0x7000),
            ElementType = Vb6DataType.Long,
            Dimensions = new[] { new Vb6ArrayDimension(0, 5000) },
            TotalElements = 5000,
            Truncated = true,
            Elements = Enumerable.Range(0, 100).Select(v => (Vb6Value?)Vb6Value.Create(Vb6DataType.Long, v)).ToList(),
        };

        Assert.Equal(7, Convert.ToInt32(Eval("big(7)", "big", big).Value!.Raw));
        var beyond = Eval("big(4000)", "big", big);
        Assert.False(beyond.Success);
        Assert.Contains("outside the 100 decoded", beyond.Error);
        Assert.Equal(4999, Convert.ToInt32(Eval("UBound(big)", "big", big).Value!.Raw));
    }

    [Fact]
    public void SubscriptingANonArray_StaysAnError()
    {
        var frame = new StackFrame
        {
            ReturnAddress = IntPtr.Zero, FramePointer = IntPtr.Zero, StackPointer = IntPtr.Zero, FunctionName = "P",
            Locals = new[] { new LocalInfo { Name = "n", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 3) } },
        };
        var result = new ExpressionEvaluator().Evaluate("n(1)", frame);
        Assert.False(result.Success);
        Assert.Contains("unexpected token", result.Error);
    }

    [Fact]
    public void MemberArray_ThroughMe_AndNestedArrayInsideAVariantElement()
    {
        var one = Eval("Me.m_items(0)");
        Assert.True(one.Success, one.Error);
        Assert.Equal(5, Convert.ToInt32(one.Value!.Raw));

        Assert.Equal("abc", Eval("m_items(1)").Value!.Raw);
        Assert.Equal(3, Convert.ToInt32(Eval("UBound(Me.m_items)").Value!.Raw) + 1);

        // m_items(2) holds another array (a Variant that contains a Variant array); chain the subscripts.
        var nested = Eval("m_items(2)(3, 1)");
        Assert.True(nested.Success, nested.Error);
        Assert.Equal(31, Convert.ToInt32(nested.Value!.Raw));
    }

    [Fact]
    public void CommaOutsideAnArgumentList_IsStillRejected()
    {
        var result = Eval("1, 2");
        Assert.False(result.Success);
        Assert.Contains("unexpected token", result.Error);
    }

    [Fact]
    public void UnallocatedArray_ReportsItselfForBoundsAndIndex()
    {
        var empty = new Vb6ArrayInfo { Unallocated = true };
        Assert.Contains("not allocated", Eval("UBound(a)", "a", empty).Error);
        // a Variant-less array value is not subscriptable when unallocated: the postfix loop is skipped
        // for Raw that is not allocated storage, so the parenthesis is an unexpected token or an index error.
        Assert.False(Eval("a(0)", "a", empty).Success);
    }
}
