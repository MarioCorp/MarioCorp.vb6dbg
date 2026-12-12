using Vb6Debugger.Core.Tests;
using Vb6Debugger.Core.Engine;
using Vb6Debugger.Core.Model;
using Vb6Debugger.Symbols.Dia;
using Xunit;

namespace Vb6Debugger.Symbols.Tests;

/// <summary>
/// Binds EVERY line of every source file of a real VB6 PDB (set VB6DBG_FIXTURES) and checks the binder's
/// invariants: nothing binds to a procedure entry unless a record sits there, a snap moves forward to the next
/// record inside the same procedure, and a refusal always says why. This is the every-line sweep that was first
/// run by hand against deployed components.
/// </summary>
public class LineBindingConformanceTests
{
    [Vb6FixtureFact]
    public void EveryLineOfEveryFile_BindsExactlySnapsInsideTheProcedureOrIsRefusedWithAReason()
    {
        var (dll, pdb) = Vb6Fixtures.FirstPair!.Value;
        using var provider = new DiaSymbolProvider();
        provider.Load(dll, pdb);

        int files = 0, exact = 0, snapped = 0, refused = 0;
        foreach (string file in provider.EnumerateSourceFiles())
        {
            var records = provider.FindLinesBySourceFile(file);
            if (records.Count == 0) continue;
            files++;

            Assert.All(records, r => Assert.True(r.FunctionRva != 0, $"{r}: FunctionRva must be filled by the provider"));

            var byLine = records.GroupBy(r => r.LineNumber).ToDictionary(g => g.Key, g => g.ToList());
            int last = records.Max(r => r.LineNumber);
            for (int line = 0; line <= last + 5; line++)
            {
                if (byLine.ContainsKey(line))
                {
                    exact++; // Select() binds it (or reports it ambiguous when two procedures share the line)
                    continue;
                }

                var snap = SourceLineMatcher.SnapForward(line, null, records);
                if (snap.Bound is not { } bound)
                {
                    refused++;
                    Assert.False(string.IsNullOrWhiteSpace(snap.Refusal), $"{file}:{line} refused without a reason");
                    continue;
                }

                snapped++;
                Assert.True(bound.LineNumber > line, $"{file}:{line} snapped backwards to {bound.LineNumber}");
                int previous = records.Where(r => r.LineNumber < line).Select(r => r.LineNumber).DefaultIfEmpty(-1).Max();
                Assert.True(previous >= 0, $"{file}:{line} snapped with no record above it");
                Assert.Contains(byLine[previous], r => r.FunctionRva == bound.FunctionRva);
                int next = records.Where(r => r.LineNumber > line).Min(r => r.LineNumber);
                Assert.Equal(next, bound.LineNumber);
            }
        }

        Assert.True(files > 0, "the fixture PDB has no source files with line records");
        Assert.True(exact + snapped + refused > 0);
    }
}
