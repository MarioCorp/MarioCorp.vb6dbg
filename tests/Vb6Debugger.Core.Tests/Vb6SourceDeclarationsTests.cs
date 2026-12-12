using Vb6Debugger.Core.Model;
using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

public sealed class Vb6SourceDeclarationsTests
{
    private const string ClassSource = """
        VERSION 1.0 CLASS
        BEGIN
          MultiUse = -1  'True
        END
        Attribute VB_Name = "ZipCodes"
        Option Explicit

        Private Const sMOD_NAME     As String = "MyProject.ZipCodes"

        Private m_sAppUserCode   As String
        Private m_sCode          As String
        Private m_sDescr         As String
        Private m_sTownName      As String
        Private m_lRegionNumber  As Long
        Public Function RemoteService(sParams) As Long
            Dim oAgent As Object
        End Function
        Public Property Let Code(ByVal vNewValue As String)
            m_sCode = vNewValue
        End Property
        Public Function Retrieve() As String
            Dim oCfg        As Settings
            Dim cnConn      As Connection
            Dim sSqlStmt    As String, lCount As Long 'trailing comment
            Dim aItems()    As String
        End Function
        """;

    [Fact]
    public void Parse_FunctionLocals_AreTyped()
    {
        var declared = Vb6SourceDeclarations.Parse(ClassSource, "ZipCodes::Retrieve")!;

        Assert.Equal(Vb6DataType.Unknown, declared["oCfg"].DataType);
        Assert.Equal("Settings", declared["oCfg"].TypeName);
        Assert.Equal(Vb6DataType.String, declared["sSqlStmt"].DataType);
        Assert.Equal(Vb6DataType.Long, declared["lCount"].DataType);
        Assert.Equal(Vb6DataType.Array, declared["aItems"].DataType);
        Assert.Equal(Vb6DataType.String, declared["Retrieve"].DataType);
    }

    [Fact]
    public void Parse_PropertyAccessor_UsesPdbDoubleUnderscoreName()
    {
        var declared = Vb6SourceDeclarations.Parse(ClassSource, "ZipCodes::Code__Let")!;

        Assert.True(declared["vNewValue"].IsParameter);
        Assert.True(declared["vNewValue"].ByVal);
        Assert.Equal(Vb6DataType.String, declared["vNewValue"].DataType);
    }

    [Fact]
    public void Parse_UnknownProcedure_ReturnsNull()
    {
        Assert.Null(Vb6SourceDeclarations.Parse(ClassSource, "ZipCodes::Missing"));
    }

    [Fact]
    public void ParseModuleFields_StopsAtFirstProcedureAndSkipsConstants()
    {
        var fields = Vb6SourceDeclarations.ParseModuleFields(ClassSource);

        Assert.Equal(
            new[] { "m_sAppUserCode", "m_sCode", "m_sDescr", "m_sTownName", "m_lRegionNumber" },
            fields.Select(f => f.Name));
    }

    [Fact]
    public void Layout_StartsAt0x34InDeclarationOrder_MatchingLiveObject()
    {
        var members = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields(ClassSource));

        // m_sCode was observed at +0x38 in a live instance of a class with this declaration order.
        Assert.Equal(new[] { 0x34, 0x38, 0x3C, 0x40, 0x44 }, members.Select(m => m.Offset));
    }

    [Fact]
    public void Layout_AlignsMixedSizes_AndSupportsVariants()
    {
        var mixed = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields("""
            Private m_bFlag As Boolean
            Private m_dAmount As Double
            Private m_lId As Long
            Public Sub Foo()
            End Sub
            """));
        Assert.Equal(new[] { 0x34, 0x38, 0x40 }, mixed.Select(m => m.Offset));

        var withVariant = Vb6SourceObjectLayoutProvider.Layout(Vb6SourceDeclarations.ParseModuleFields("""
            Private m_bFlag As Boolean
            Private m_vAny As Variant
            Private m_lAfter As Long
            Public Sub Foo()
            End Sub
            """));
        // Boolean at 0x34 (2 bytes), Variant 4-byte aligned at 0x38 (16 bytes), Long at 0x48.
        Assert.Equal(new[] { 0x34, 0x38, 0x48 }, withVariant.Select(m => m.Offset));
        Assert.Equal(Vb6DataType.Variant, withVariant[1].DataType);
    }
}
