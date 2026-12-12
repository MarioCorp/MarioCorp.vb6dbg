using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// The Enum names of the type libraries a VB6 project references (<c>Reference=</c> lines of the .vbp). A variable declared with a
/// library Enum (<c>Dim s As ADODB.ObjectStateEnum</c>) holds a Long; without the library its type name could be a class, and a
/// value of 0 would be shown as <c>Nothing</c>. Reading the library's own type information removes the guess.
/// </summary>
public static class Vb6TypeLibraryEnums
{
    private static readonly Regex ReferenceLine = new(
        @"^\s*Reference=\*\\G\{(?<guid>[0-9A-Fa-f\-]{36})\}#(?<major>\d+)\.(?<minor>\d+)#(?<lcid>\d+)#(?<path>[^#]*)#",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)]
    private static extern int LoadTypeLibEx(string file, int regKind, out ITypeLib typeLib);

    /// <summary>The Enum names of every type library referenced by the .vbp text; libraries that cannot be located are skipped.</summary>
    public static IReadOnlyList<string> EnumNamesReferencedBy(string vbpText, string vbpDirectory)
    {
        var names = new List<string>();
        foreach (string line in vbpText.Split('\n'))
        {
            var match = ReferenceLine.Match(line.TrimEnd('\r'));
            if (!match.Success) continue;
            foreach (string path in Candidates(match, vbpDirectory))
            {
                if (!File.Exists(path)) continue;
                try { names.AddRange(EnumNamesOf(path)); break; }
                catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException or IOException) { }
            }
        }
        return names;
    }

    private static IEnumerable<string> Candidates(Match reference, string vbpDirectory)
    {
        // where the machine registered this library (32-bit view: VB6 components are 32-bit), then the path the project recorded
        string? registered = null;
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry32);
            using var key = root.OpenSubKey($@"TypeLib\{{{reference.Groups["guid"].Value}}}\{int.Parse(reference.Groups["major"].Value):X}.{int.Parse(reference.Groups["minor"].Value):X}\{int.Parse(reference.Groups["lcid"].Value):X}\win32");
            registered = key?.GetValue(null) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or FormatException or IOException) { }
        if (!string.IsNullOrWhiteSpace(registered)) yield return registered.Trim('"');
        string recorded = reference.Groups["path"].Value;
        if (!string.IsNullOrWhiteSpace(recorded))
            yield return Path.IsPathRooted(recorded) ? recorded : Path.GetFullPath(Path.Combine(vbpDirectory, recorded));
    }

    /// <summary>Enum names defined by the type library file (not registered: LoadTypeLibEx with REGKIND_NONE).</summary>
    public static IReadOnlyList<string> EnumNamesOf(string typeLibraryPath)
    {
        const int RegKindNone = 2;
        int hr = LoadTypeLibEx(typeLibraryPath, RegKindNone, out ITypeLib library);
        if (hr != 0) throw new COMException($"LoadTypeLibEx failed for '{typeLibraryPath}'", hr);
        var names = new List<string>();
        try
        {
            int count = library.GetTypeInfoCount();
            for (int i = 0; i < count; i++)
            {
                library.GetTypeInfoType(i, out TYPEKIND kind);
                if (kind != TYPEKIND.TKIND_ENUM) continue;
                library.GetDocumentation(i, out string name, out _, out _, out _);
                if (!string.IsNullOrEmpty(name)) names.Add(name);
            }
        }
        finally { Marshal.ReleaseComObject(library); }
        return names;
    }
}
