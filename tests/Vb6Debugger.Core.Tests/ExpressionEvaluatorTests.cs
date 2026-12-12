using Vb6Debugger.Core.Evaluation;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class ExpressionEvaluatorTests
{
    private static StackFrame FrameWithValue(string name, Vb6Value value) => new()
    {
        ReturnAddress = IntPtr.Zero,
        FramePointer = IntPtr.Zero,
        StackPointer = IntPtr.Zero,
        FunctionName = "TestProcedure",
        Locals = new[]
        {
            new LocalInfo
            {
                Name = name,
                DataType = value.DataType,
                Value = value,
            }
        },
    };

    private static StackFrame MeFrame(params LocalInfo[] members) => new()
    {
        ReturnAddress = IntPtr.Zero,
        FramePointer = IntPtr.Zero,
        StackPointer = IntPtr.Zero,
        FunctionName = "TestProcedure",
        MeObject = new Vb6ObjectRef
        {
            Address = new IntPtr(0x1F0000),
            TypeName = "Customer",
            Members = members,
        },
    };

    private static Vb6Value Eval(string expression, StackFrame frame)
        => new ExpressionEvaluator().Evaluate(expression, frame).Value!;

    private static EvaluationResult EvalResult(string expression, StackFrame frame)
        => new ExpressionEvaluator().Evaluate(expression, frame);

    // A null BSTR is the empty string in VB6 (vbNullString = ""). The decoder keeps the null so it can
    // tell "never assigned" from "assigned empty", but comparisons must still treat both as "".
    [Theory]
    [InlineData("name = \"\"", true)]
    [InlineData("name <> \"\"", false)]
    [InlineData("\"\" = name", true)]
    [InlineData("name = \"x\"", false)]
    [InlineData("name < \"a\"", true)]
    [InlineData("name & \"x\" = \"x\"", true)]
    public void NullStringMember_ComparesAsAnEmptyString(string expression, bool expected)
    {
        var frame = FrameWithValue("name", Vb6Value.Create(Vb6DataType.String, null));

        var result = EvalResult(expression, frame);

        Assert.True(result.Success, result.Error);
        Assert.Equal(expected, (bool)result.Value!.Raw!);
    }

    [Fact]
    public void NullStringCompared_WithAnotherNullString_IsEqual()
    {
        var frame = MeFrame(
            new LocalInfo { Name = "a", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, null) },
            new LocalInfo { Name = "b", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, "") });

        Assert.True((bool)Eval("Me.a = Me.b", frame).Raw!);
    }

    [Fact]
    public void EvaluatesDecodedLocal()
    {
        var frame = FrameWithValue("customerId", Vb6Value.Create(Vb6DataType.Long, 42));

        var result = new ExpressionEvaluator().Evaluate("CustomerID", frame);

        Assert.True(result.Success);
        Assert.Equal("42", result.Value!.DisplayValue);
        Assert.Equal("Long", result.Value.TypeName);
    }

    [Fact]
    public void EvaluatesVb6Literals()
    {
        var evaluator = new ExpressionEvaluator();
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));

        Assert.Equal("True", evaluator.Evaluate("True", frame).Value!.DisplayValue);
        Assert.Equal("hello", evaluator.Evaluate("\"hello\"", frame).Value!.Raw);
        Assert.Equal("42", evaluator.Evaluate("&H2A", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesMeMembers()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var meAddress = new IntPtr(0x1F0000);
        frame.MeObject = new Vb6ObjectRef
        {
            Address = meAddress,
            TypeName = "Customer",
            Members = new[]
            {
                new LocalInfo { Name = "m_lId", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 1003022L) },
                new LocalInfo { Name = "m_sFirstName", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, "Ava") },
            },
        };
        var evaluator = new ExpressionEvaluator();

        var me = evaluator.Evaluate("Me", frame);
        Assert.True(me.Success);
        Assert.Equal($"Object<0x{meAddress.ToInt64():X}>", me.Value!.DisplayValue);

        var memberResult = evaluator.Evaluate("Me.m_lId", frame);
        Assert.True(memberResult.Success);
        Assert.Equal("1003022", memberResult.Value!.DisplayValue);

        var firstName = evaluator.Evaluate("Me.M_SFIRSTNAME", frame);
        Assert.True(firstName.Success);
        Assert.Equal("\"Ava\"", firstName.Value!.DisplayValue);

        var bare = evaluator.Evaluate("m_lId", frame);
        Assert.True(bare.Success);
        Assert.Equal("1003022", bare.Value!.DisplayValue);

        var missing = evaluator.Evaluate("Me.m_nonexistent", frame);
        Assert.False(missing.Success);
        Assert.Contains("not found", missing.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsMeWhenNotAvailable()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));

        var result = new ExpressionEvaluator().Evaluate("Me.m_lId", frame);

        Assert.False(result.Success);
        Assert.Contains("Me is unavailable", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsUnsupportedExpression()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));

        var result = new ExpressionEvaluator().Evaluate("unknownSymbol", frame);

        Assert.False(result.Success);
        Assert.Contains("member not found", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EvaluatesArithmeticOperators()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("3", evaluator.Evaluate("1+2", frame).Value!.DisplayValue);
        Assert.Equal("Long", evaluator.Evaluate("1+2", frame).Value!.TypeName);
        Assert.Equal("2.5", evaluator.Evaluate("10/4", frame).Value!.DisplayValue);
        Assert.Equal("Double", evaluator.Evaluate("10/4", frame).Value!.TypeName);
        Assert.Equal("2", evaluator.Evaluate("5\\2", frame).Value!.DisplayValue);
        Assert.Equal("Long", evaluator.Evaluate("5\\2", frame).Value!.TypeName);
        Assert.Equal("2", evaluator.Evaluate("11 Mod 3", frame).Value!.DisplayValue);
        Assert.Equal("3.5", evaluator.Evaluate("1 + 2.5", frame).Value!.DisplayValue);
        Assert.Equal("2", evaluator.Evaluate("2^1", frame).Value!.DisplayValue);
        Assert.Equal("0.5", evaluator.Evaluate("2^-1", frame).Value!.DisplayValue);
        Assert.Equal("-4", evaluator.Evaluate("-2^2", frame).Value!.DisplayValue);
        Assert.Equal("512", evaluator.Evaluate("2^3^2", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesOperatorPrecedence()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("7", evaluator.Evaluate("1 + 2 * 3", frame).Value!.DisplayValue);
        Assert.Equal("9", evaluator.Evaluate("(1 + 2) * 3", frame).Value!.DisplayValue);
        Assert.Equal("5", evaluator.Evaluate("10 - 2 - 3", frame).Value!.DisplayValue);
        Assert.Equal("4", evaluator.Evaluate("10 \\ 3 + 1", frame).Value!.DisplayValue);
        Assert.Equal("-6", evaluator.Evaluate("-2*3", frame).Value!.DisplayValue);
        Assert.Equal("-6", evaluator.Evaluate("-3 * 2", frame).Value!.DisplayValue);
        Assert.Equal("2", evaluator.Evaluate("8 Mod 6 Mod 4", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesStringConcatenation()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var catFrame = FrameWithValue("cap", Vb6Value.Create(Vb6DataType.String, "a"));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("\"ab\"", evaluator.Evaluate("\"a\" & \"b\"", frame).Value!.DisplayValue);
        Assert.Equal("\"x5\"", evaluator.Evaluate("\"x\" & 5", frame).Value!.DisplayValue);
        Assert.Equal("\"510\"", evaluator.Evaluate("5 & 10", frame).Value!.DisplayValue);
        Assert.Equal("\"a\"b\"", evaluator.Evaluate("\"a\"\"b\"", frame).Value!.DisplayValue);
        Assert.Equal("\"ab\"", evaluator.Evaluate("cap & \"b\"", catFrame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesComparisons()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("True", evaluator.Evaluate("1 < 2", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("2 = 2", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("2 <> 2", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("1 >= 2", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("\"a\" = \"a\"", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("\"a\" = \"b\"", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesLogicalOperators()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("False", evaluator.Evaluate("True And False", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("True Or False", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("Not True", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("True Xor True", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("True Eqv True", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("False Imp True", frame).Value!.DisplayValue);
        Assert.Equal("False", evaluator.Evaluate("True Imp False", frame).Value!.DisplayValue);
        Assert.Equal("1", evaluator.Evaluate("5 And 3", frame).Value!.DisplayValue);
        Assert.Equal("-1", evaluator.Evaluate("Not 0", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("1 = 1 And 2 = 2", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("Not 1 = 2", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesExpressionsAgainstFrameValues()
    {
        var frame = FrameWithValue("customerId", Vb6Value.Create(Vb6DataType.Long, 42));
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("84", evaluator.Evaluate("CustomerID * 2", frame).Value!.DisplayValue);
        Assert.Equal("2", evaluator.Evaluate("CustomerID Mod 5", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("CustomerID + 8 = 50", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("CustomerID > 10 And CustomerID < 100", frame).Value!.DisplayValue);
    }

    [Fact]
    public void EvaluatesTemplateMeMemberExpressions()
    {
        var frame = MeFrame(
            new LocalInfo { Name = "m_lId", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 1003022L) },
            new LocalInfo { Name = "m_lStatus", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 0L) },
            new LocalInfo { Name = "m_sFirstName", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, "Ava") },
            new LocalInfo { Name = "m_dtCreated", DataType = Vb6DataType.Date, Value = Vb6Value.Create(Vb6DataType.Date, new DateTime(2024, 3, 15, 9, 30, 0)) });
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("1003023", evaluator.Evaluate("Me.m_lId + 1", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("Me.m_lId > 1000000", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("Me.m_lStatus = 0", frame).Value!.DisplayValue);
        Assert.Equal("\"Ava Ferguson\"", evaluator.Evaluate("Me.m_sFirstName & \" Ferguson\"", frame).Value!.DisplayValue);
        Assert.Equal("2024-03-15 09:30:00", evaluator.Evaluate("Me.m_dtCreated", frame).Value!.DisplayValue);
    }

    private static StackFrame FrameWithModuleVariables(params LocalInfo[] variables) => new()
    {
        ReturnAddress = IntPtr.Zero, FramePointer = IntPtr.Zero, StackPointer = IntPtr.Zero, FunctionName = "Cls::Proc",
        ModuleVariables = variables,
    };

    [Fact]
    public void ModuleVariables_AreResolvedByBareNameAndByModuleQualifiedName()
    {
        var frame = FrameWithModuleVariables(
            new LocalInfo { Name = "ProbeModule.g_long", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 31415) },
            new LocalInfo { Name = "ProbeModule.g_str", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, "global text") });
        var evaluator = new ExpressionEvaluator();

        Assert.Equal("31416", evaluator.Evaluate("g_long + 1", frame).Value!.DisplayValue);
        Assert.Equal("True", evaluator.Evaluate("ProbeModule.g_long = 31415", frame).Value!.DisplayValue);
        Assert.Equal("\"global text!\"", evaluator.Evaluate("ProbeModule.g_str & \"!\"", frame).Value!.DisplayValue);
    }

    [Fact]
    public void ModuleVariable_DeclaredInTwoModules_IsAmbiguousUntilQualified()
    {
        var frame = FrameWithModuleVariables(
            new LocalInfo { Name = "ModA.g_count", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 1) },
            new LocalInfo { Name = "ModB.g_count", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 2) });
        var evaluator = new ExpressionEvaluator();

        var bare = evaluator.Evaluate("g_count", frame);
        Assert.Contains("several modules", bare.Error);                                       // never picks one silently
        Assert.Equal("2", evaluator.Evaluate("ModB.g_count", frame).Value!.DisplayValue);
    }

    [Fact]
    public void FormatsExplicitVb6Values()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));

        Assert.Equal("Null", Eval("Null", frame).DisplayValue);
        Assert.Equal("Empty", Eval("Empty", frame).DisplayValue);
        Assert.Equal("Nothing", Eval("Nothing", frame).DisplayValue);
        Assert.Equal("True", Eval("True", frame).DisplayValue);
        Assert.Equal("False", Eval("False", frame).DisplayValue);
    }

    [Fact]
    public void RejectsTypeMismatchesAndDivideByZero()
    {
        var frame = FrameWithValue("unused", Vb6Value.Create(Vb6DataType.Empty, null));
        var evaluator = new ExpressionEvaluator();

        Assert.True(evaluator.Evaluate("1 + \"a\"", frame).Error!.Contains("type mismatch", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("1 / 0", frame).Error!.Contains("division by zero", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("5 \\ 0", frame).Error!.Contains("division by zero", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("\"a\" < 1", frame).Error!.Contains("type mismatch", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("Not \"x\"", frame).Error!.Contains("type mismatch", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("1 +", frame).Error!.Contains("expected an expression", StringComparison.OrdinalIgnoreCase));
        Assert.True(evaluator.Evaluate("(1 + 2", frame).Error!.Contains("missing closing parenthesis", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RejectsNestedMemberAccessWithExplicitReason()
    {
        var frame = MeFrame(
            new LocalInfo { Name = "m_lId", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 7L) });
        var evaluator = new ExpressionEvaluator();

        var result = evaluator.Evaluate("Me.m_lId.anything", frame);
        Assert.False(result.Success);
        Assert.Contains("not decoded", result.Error, StringComparison.OrdinalIgnoreCase);

        var invalidOwner = FrameWithValue("owner", Vb6Value.Create(Vb6DataType.Object, new IntPtr(0x4000)));
        var ownerResult = evaluator.Evaluate("owner.member", invalidOwner);
        Assert.False(ownerResult.Success);

        var decodedChild = new StackFrame
        {
            ReturnAddress = IntPtr.Zero,
            FramePointer = IntPtr.Zero,
            StackPointer = IntPtr.Zero,
            FunctionName = "Customer::Update",
            Locals = new[]
            {
                new LocalInfo
                {
                    Name = "oChild",
                    DataType = Vb6DataType.Object,
                    TypeName = "ChildItem",
                    Value = Vb6Value.Create(Vb6DataType.Object, new IntPtr(0x5000)),
                    ObjectMembers = new Vb6ObjectRef
                    {
                        Address = new IntPtr(0x5000),
                        TypeName = "ChildItem",
                        Members = new[]
                        {
                            new LocalInfo { Name = "m_sCode", DataType = Vb6DataType.String, Value = Vb6Value.Create(Vb6DataType.String, "10000") }
                        }
                    }
                }
            }
        };
        var childResult = evaluator.Evaluate("oChild.m_sCode", decodedChild);
        Assert.True(childResult.Success);
        Assert.Equal("\"10000\"", childResult.Value!.DisplayValue);
        Assert.Contains("cannot access a member", ownerResult.Error, StringComparison.OrdinalIgnoreCase);
    }
}