using Vb6Debugger.Core.Evaluation;
using Vb6Debugger.Core.Model;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class ExpressionValidationTests
{
    [Theory]
    [InlineData("n > 3")]
    [InlineData("Me.m_lId = 168 And Not done")]
    [InlineData("sName = \"abc\" Or sName & \"x\" <> \"\"")]
    [InlineData("-x + (y - 1) / 2")]
    [InlineData("UBound(Me.m_va, 2) >= 1")]
    [InlineData("grid(1, 2) = 5")]
    [InlineData("Me.m_items(3) = 7")]
    [InlineData("x = Nothing")]
    [InlineData("&H1F = 31")]
    [InlineData("anyUnknownName = 1")]            // names are resolved when the expression runs
    [InlineData("a Xor b Eqv c Imp d")]
    public void ValidExpressions_PassWithoutAFrame(string expression)
    {
        Assert.Null(ExpressionEvaluator.Validate(expression));
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    [InlineData("n >", "expected an expression")]
    [InlineData("(n > 3", "missing closing parenthesis")]
    [InlineData("n > 3)", "unexpected token")]
    [InlineData("n # 3", "unexpected character")]
    [InlineData("\"abc", "unterminated string")]
    [InlineData("Me.", "expected a member name")]
    [InlineData("Me.a.b = 1", "nested member")]
    [InlineData(".x", "must follow a name")]
    [InlineData("n = = 3", "expected an expression")]
    [InlineData("n, 3", "unexpected token")]
    [InlineData("f(1,", "expected an expression")]
    [InlineData("f()", "expected an argument")]
    [InlineData("&Hzz", "invalid hex")]
    public void BrokenExpressions_AreReported(string expression, string fragment)
    {
        string? error = ExpressionEvaluator.Validate(expression);
        Assert.NotNull(error);
        Assert.Contains(fragment, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IntegerDivisionAndMod_Pass()
    {
        Assert.Null(ExpressionEvaluator.Validate("a + b * 2 " + (char)92 + " 3 Mod 4 ^ 2"));
    }

    [Fact]
    public void ConstantsThatWouldFailWhenComputed_StillPassSyntaxValidation()
    {
        // 1 \ 0 is a run-time condition of the values, not a syntax error; with names it is never computed.
        Assert.Null(ExpressionEvaluator.Validate("n " + (char)92 + " k"));
    }

    [Fact]
    public void OuterFrameMe_IsReadFromTheFramesOwnMeLocal()
    {
        var frame = new StackFrame
        {
            ReturnAddress = IntPtr.Zero, FramePointer = IntPtr.Zero, StackPointer = IntPtr.Zero, FunctionName = "C::Outer",
            // no MeObject (not the top frame) but the Me local decoded to an object with members
            Locals = new[]
            {
                new LocalInfo
                {
                    Name = "Me", DataType = Vb6DataType.Object, TypeName = "C",
                    Value = Vb6Value.Create(Vb6DataType.Object, new IntPtr(0x1F0000)),
                    ObjectMembers = new Vb6ObjectRef
                    {
                        Address = new IntPtr(0x1F0000), TypeName = "C",
                        Members = new[] { new LocalInfo { Name = "m_lId", DataType = Vb6DataType.Long, Value = Vb6Value.Create(Vb6DataType.Long, 168) } },
                    },
                },
            },
        };

        var viaMe = new ExpressionEvaluator().Evaluate("Me.m_lId", frame);
        Assert.True(viaMe.Success, viaMe.Error);
        Assert.Equal(168, Convert.ToInt32(viaMe.Value!.Raw));
        Assert.Equal(168, Convert.ToInt32(new ExpressionEvaluator().Evaluate("m_lId", frame).Value!.Raw));
        Assert.True(new ExpressionEvaluator().Evaluate("Me", frame).Success);
    }
}
