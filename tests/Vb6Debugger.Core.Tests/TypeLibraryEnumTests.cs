using Vb6Debugger.Core.Symbols;
using Xunit;

namespace Vb6Debugger.Core.Tests;

/// <summary>Enum names come from the project's referenced type libraries, so a library Enum is a Long and not a class.</summary>
public sealed class TypeLibraryEnumTests
{
    private static string? Library(string fileName)
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (string candidate in new[] { Path.Combine(root, "SysWOW64", fileName), Path.Combine(root, "System32", fileName) })
            if (File.Exists(candidate)) return candidate;
        return null;
    }

    [Fact]
    public void EnumNamesOf_ReadsTheLibrariesOwnEnums()
    {
        string? ole = Library("stdole2.tlb");
        if (ole == null) return;                                       // a Windows type library; absent on a stripped machine
        var names = Vb6TypeLibraryEnums.EnumNamesOf(ole);
        Assert.Contains("OLE_TRISTATE", names);                        // stdole's own Enum
    }

    [Fact]
    public void VbpReference_LeadsToTheLibraryEnums_ThroughTheRecordedPath()
    {
        string? ole = Library("stdole2.tlb");
        if (ole == null) return;
        string vbp = $"Type=OleDll\nReference=*\\G{{00020430-0000-0000-C000-000000000046}}#2.0#0#{ole}#OLE Automation\nName=\"X\"\n";
        var names = Vb6TypeLibraryEnums.EnumNamesReferencedBy(vbp, Path.GetTempPath());
        Assert.Contains("OLE_TRISTATE", names);
    }

    [Fact]
    public void ALibraryEnum_IsResolvedAsAnEnum_ByTheTypeIndex()
    {
        var index = new Vb6SourceTypeIndex();
        index.AddEnumName("ObjectStateEnum");
        Assert.Equal(Vb6TypeKind.Enum, index.Resolve("ADODB.ObjectStateEnum")!.Kind);   // qualified name resolves by its last segment
        Assert.Null(index.Resolve("Recordset"));
    }
}
