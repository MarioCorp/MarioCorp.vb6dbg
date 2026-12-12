using Vb6Debugger.Dap;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

public class DoctorBuildSettingsTests
{
    [Theory]
    [InlineData("CodeViewDebugInfo=1", true)]
    [InlineData("CodeViewDebugInfo=0", false)]
    [InlineData("CodeViewDebugInfo=\"1\"", true)]
    [InlineData("codeviewdebuginfo=0", false)]
    [InlineData("Name=\"DoctorFixture\"", null)]
    public void ParseCodeViewDebugInfo_ReadsTheKeyOrReportsItMissing(string text, bool? expected)
    {
        Assert.Equal(expected, Vb6Doctor.ParseCodeViewDebugInfo(text));
    }

    [Fact]
    public void FindContinuedLines_ReturnsTheLinesAfterEachTrailingUnderscore()
    {
        var lines = new[] { "Public Sub Run()", "    x = a + _", "        b + _", "        c", "End Sub" };
        Assert.Equal(new[] { 3, 4 }, Vb6Doctor.FindContinuedLines(lines));
    }

    [Fact]
    public void FindContinuedLines_IgnoresCommentsRemAndUnderscoresWithoutASpace()
    {
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "x = 1 ' note _", "y = 2" }));
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "' note _", "y = 2" }));
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "Rem note _", "y = 2" }));
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "x = abc_", "y = 2" }));
    }

    [Fact]
    public void FindContinuedLines_IgnoresUnderscoresInsideStrings()
    {
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "s = \" _\"", "t = 1" }));
    }

    [Fact]
    public void FindContinuedLines_ApostropheInsideStringIsNotAComment()
    {
        Assert.Equal(new[] { 2 }, Vb6Doctor.FindContinuedLines(new[] { "s = \"it's\" & _", "\"x\"" }));
    }

    [Fact]
    public void FindContinuedLines_LastLineAndTrailingSpacesAreHandled()
    {
        Assert.Empty(Vb6Doctor.FindContinuedLines(new[] { "x = a _" }));
        Assert.Equal(new[] { 2 }, Vb6Doctor.FindContinuedLines(new[] { "x = a _   ", "b" }));
    }

    [Fact]
    public void FastCode_BuildWarningNamesTheContinuationLines()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string vbp = DoctorTestFixtures.WriteProject(root, "0", "1");
            string source = DoctorTestFixtures.WriteSource(root);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var build = DoctorTestFixtures.FindCheck(report, "buildSettings");
            Assert.NotNull(build);
            Assert.Equal(Vb6Doctor.Warn, build!.Status);
            Assert.Contains(Path.GetFileName(vbp), build.Detail);
            Assert.Contains("3, 4", build.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void FastCode_WithoutContinuationsWarnsWithoutALineList()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            DoctorTestFixtures.WriteProject(root, "0", "1");
            string source = DoctorTestFixtures.WriteSource(root, "Public Sub Run()\r\n    x = 1\r\nEnd Sub\r\n");
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var build = DoctorTestFixtures.FindCheck(report, "buildSettings");
            Assert.NotNull(build);
            Assert.Equal(Vb6Doctor.Warn, build!.Status);
            Assert.DoesNotContain("never fire", build.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NoOptimization_HasNoLineListAndStaysOk()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            DoctorTestFixtures.WriteProject(root, "2", "1");
            string source = DoctorTestFixtures.WriteSource(root);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var build = DoctorTestFixtures.FindCheck(report, "buildSettings");
            Assert.NotNull(build);
            Assert.Equal(Vb6Doctor.Ok, build!.Status);
            Assert.DoesNotContain("never fire", build.Detail);
        }
        finally { Directory.Delete(root, true); }
    }
}
