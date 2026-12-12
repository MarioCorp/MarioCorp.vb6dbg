using Xunit;
using Vb6Debugger.Core.Symbols;

namespace Vb6Debugger.Core.Tests;

public class Vb6PathNormalizerTests
{
    [Theory]
    [InlineData("C:\\build\\app\\src\\ModuleFields.cls", "C:\\build\\app\\src\\ModuleFields.cls")]
    [InlineData("/d/app/src/ModuleFields.cls", "D:\\app\\src\\ModuleFields.cls")]
    [InlineData("d:/app/MyClass.cls", "D:\\app\\MyClass.cls")]
    public void NormalizePdbPathFromPdbStyle(string input, string expected)
    {
        Assert.Equal(
            Vb6PathNormalizer.NormalizePdbPath(expected),
            Vb6PathNormalizer.NormalizePdbPath(input),
            ignoreCase: true);
    }

    [Fact]
    public void NormalizeLocalPathFoldsSlashes()
    {
        Assert.Equal(
            Vb6PathNormalizer.NormalizeLocalPath(@"C:\src\A\B.cls"),
            Vb6PathNormalizer.NormalizeLocalPath("c:/src/a/b.cls"),
            ignoreCase: true);
    }

    [Fact]
    public void AreSameSourceFileMatchesCaseInsensitivelyAndByBasename()
    {
        Assert.True(Vb6PathNormalizer.AreSameSourceFile(
            @"C:\build\app\src\ModuleFields.cls",
            "c:/build/app/src/ModuleFields.cls"));

        Assert.True(Vb6PathNormalizer.AreSameSourceFile(
            @"D:\prj\folder\MyClass.cls",
            @"E:\other\MyClass.cls"));
    }

    [Fact]
    public void TryMatchSourceFileFullPathSuffix()
    {
        var map = new Dictionary<string, string>
        {
            [@"C:\build\app"] = @"C:\local\app"
        };

        Assert.True(Vb6PathNormalizer.TryMatchSourceFile(
            @"C:\build\app\src\ModuleFields.cls",
            map,
            out string local,
            out bool basenameOnly));
        Assert.Equal(@"C:\local\app\src\ModuleFields.cls", Vb6PathNormalizer.NormalizeLocalPath(local), ignoreCase: true);
        Assert.False(basenameOnly);
    }

    [Fact]
    public void TryMatchSourceFileBasenameOnlyWhenUnique()
    {
        var map = new Dictionary<string, string>
        {
            [@"D:\somewhere\ModuleFields.cls"] = @"C:\local"
        };

        Assert.True(Vb6PathNormalizer.TryMatchSourceFile(
            @"C:\build\app\src\ModuleFields.cls",
            map,
            out string local,
            out bool basenameOnly));
        Assert.True(basenameOnly);
        Assert.EndsWith("ModuleFields.cls", Vb6PathNormalizer.NormalizeLocalPath(local));
    }

    [Fact]
    public void TryMatchSourceFileFailsWhenAmbiguousBasename()
    {
        var map = new Dictionary<string, string>
        {
            [@"D:\x\MyClass.cls"] = @"C:\local1",
            [@"E:\y\MyClass.cls"] = @"C:\local2",
        };

        Assert.False(Vb6PathNormalizer.TryMatchSourceFile(
            @"C:\build\MyClass.cls",
            map,
            out _,
            out _));
    }
}
