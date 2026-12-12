using Vb6Debugger.Core.Symbols;
using Vb6Debugger.Dap;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

public class DoctorPdbDeploymentTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    public void NoPdbBuilt_WhenCodeViewDebugInfoIsMissingOrZero(string? codeView)
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            DoctorTestFixtures.WriteProject(root, "2", codeView);
            string source = DoctorTestFixtures.WriteSource(root);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var expected = DoctorTestFixtures.FindCheck(report, "expectedArtifacts");
            Assert.NotNull(expected);
            Assert.Equal(Vb6Doctor.Fail, expected!.Status);
            Assert.Contains("no PDB built", expected.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NoPdbBuilt_WhenDebugInfoIsOnButNoPdbSitsBesideTheProject()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            DoctorTestFixtures.WriteProject(root, "2", "1");
            string source = DoctorTestFixtures.WriteSource(root);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var expected = DoctorTestFixtures.FindCheck(report, "expectedArtifacts");
            Assert.NotNull(expected);
            Assert.Equal(Vb6Doctor.Fail, expected!.Status);
            Assert.Contains("no PDB built", expected.Detail);
            Assert.DoesNotContain("PDB not deployed", expected.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PdbNotDeployed_WhenBuiltPdbExistsBesideProjectButNotInSearchPath()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            DoctorTestFixtures.WriteProject(root, "2", "1");
            string builtPdb = Path.Combine(root, "DoctorFixture.pdb");
            File.WriteAllText(builtPdb, "built by the VB6 linker");
            string source = DoctorTestFixtures.WriteSource(root);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var expected = DoctorTestFixtures.FindCheck(report, "expectedArtifacts");
            Assert.NotNull(expected);
            Assert.Equal(Vb6Doctor.Fail, expected!.Status);
            Assert.Contains("PDB not deployed", expected.Detail);
            Assert.Contains(builtPdb, expected.Detail);
            Assert.DoesNotContain("no PDB built", expected.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void DescribeMissingPdb_NullProjectKeepsTheExistingText()
    {
        Assert.Null(Vb6Doctor.DescribeMissingPdb(null, true, "Foo.pdb"));
        Assert.Null(Vb6Doctor.DescribeMissingPdb(null, null, "Foo.pdb"));
        Assert.Null(Vb6Doctor.DescribeMissingPdb(null, false, "Foo.pdb"));
    }

    [Fact]
    public void DescribeMissingPdb_ClassifiesByCodeViewFlag()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string vbp = Path.Combine(root, "Foo.vbp");
            var project = new Vb6ProjectInfo(vbp, "Foo", true, 2);

            string? zero = Vb6Doctor.DescribeMissingPdb(project, false, "Foo.pdb");
            Assert.NotNull(zero);
            Assert.Contains("no PDB built", zero);
            Assert.Contains("CodeViewDebugInfo=0", zero);

            string? unset = Vb6Doctor.DescribeMissingPdb(project, null, "Foo.pdb");
            Assert.NotNull(unset);
            Assert.Contains("no PDB built", unset);
            Assert.Contains("not set", unset);

            string? notBuilt = Vb6Doctor.DescribeMissingPdb(project, true, "Foo.pdb");
            Assert.NotNull(notBuilt);
            Assert.Contains("no PDB built", notBuilt);

            File.WriteAllText(Path.Combine(root, "Foo.pdb"), "built");
            string? notDeployed = Vb6Doctor.DescribeMissingPdb(project, true, "Foo.pdb");
            Assert.NotNull(notDeployed);
            Assert.Contains("PDB not deployed", notDeployed);
            Assert.DoesNotContain("no PDB built", notDeployed);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PdbNotDeployed_WhenBuiltPdbIsInThePath32OutputFolder()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string projectFolder = Path.Combine(root, "src");
            string outputFolder = Path.Combine(root, "bin");
            Directory.CreateDirectory(projectFolder);
            Directory.CreateDirectory(outputFolder);
            DoctorTestFixtures.WriteProject(projectFolder, "2", "1", path32: @"..\bin");
            string builtPdb = Path.Combine(outputFolder, "DoctorFixture.pdb");
            File.WriteAllText(builtPdb, "built by the VB6 linker into Path32");
            string source = DoctorTestFixtures.WriteSource(projectFolder);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var expected = DoctorTestFixtures.FindCheck(report, "expectedArtifacts");
            Assert.NotNull(expected);
            Assert.Contains("PDB not deployed", expected!.Detail);
            Assert.DoesNotContain("no PDB built", expected.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NoPdbBuilt_WhenPath32IsSetButItsFolderHasNoPdb_EvenIfOneSitsBesideTheProject()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string projectFolder = Path.Combine(root, "src");
            Directory.CreateDirectory(projectFolder);
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            DoctorTestFixtures.WriteProject(projectFolder, "2", "1", path32: @"..\bin");
            File.WriteAllText(Path.Combine(projectFolder, "DoctorFixture.pdb"), "stale copy beside the project");
            string source = DoctorTestFixtures.WriteSource(projectFolder);
            var report = DoctorTestFixtures.RunFor(source, DoctorTestFixtures.NewSearchFolder(root));

            var expected = DoctorTestFixtures.FindCheck(report, "expectedArtifacts");
            Assert.NotNull(expected);
            Assert.Contains("no PDB built", expected!.Detail);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Path32=\"..\\bin\"", "..\\bin")]
    [InlineData("path32 = ..\\out", "..\\out")]
    [InlineData("Path32=\"\"", null)]
    [InlineData("Name=\"Foo\"", null)]
    public void ParseOutputFolder_ReadsPath32(string vbpText, string? expected)
    {
        Assert.Equal(expected, Vb6Doctor.ParseOutputFolder(vbpText + "\r\n"));
    }

    [Fact]
    public void ResolveOutputFolder_FallsBackToTheProjectFolder_WhenPath32IsMissingOrUnreadable()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string noKey = DoctorTestFixtures.WriteProject(root, "2", "1");
            Assert.Equal(Path.GetFullPath(root), Vb6Doctor.ResolveOutputFolder(noKey));
            Assert.Equal(Path.GetFullPath(root), Vb6Doctor.ResolveOutputFolder(Path.Combine(root, "NoSuch.vbp")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ReadProjectCodeViewDebugInfo_ReadsTheVbpFile()
    {
        string root = DoctorTestFixtures.NewTempRoot();
        try
        {
            string on = DoctorTestFixtures.WriteProject(root, "2", "1");
            Assert.True(Vb6Doctor.ReadProjectCodeViewDebugInfo(on));

            string off = Path.Combine(root, "Off.vbp");
            File.WriteAllText(off, "Name=\"Off\"\r\nCodeViewDebugInfo=0\r\n");
            Assert.False(Vb6Doctor.ReadProjectCodeViewDebugInfo(off));

            string missing = Path.Combine(root, "Missing.vbp");
            File.WriteAllText(missing, "Name=\"Missing\"\r\n");
            Assert.Null(Vb6Doctor.ReadProjectCodeViewDebugInfo(missing));

            Assert.Null(Vb6Doctor.ReadProjectCodeViewDebugInfo(Path.Combine(root, "NoSuch.vbp")));
        }
        finally { Directory.Delete(root, true); }
    }
}
