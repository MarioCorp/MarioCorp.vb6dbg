using System.Text;

namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Shared path normalization for VB6 PDB source paths.
///
/// VB6 CodeView PDBs emit source paths using the build machine's drive letter
/// and forward slashes (e.g. <c>/d/project/src/Customer.cls</c>).
/// VS Code sends local workspace paths with backslashes and a potentially
/// different drive root. This class normalizes both directions so breakpoint
/// binding can compare paths reliably.
/// </summary>
public static class Vb6PathNormalizer
{
    /// <summary>
    /// Normalize a PDB-emitted source path to a Windows absolute path.
    /// Handles <c>/d/...</c> drive roots, mixed slashes, and case folding.
    /// </summary>
    public static string NormalizePdbPath(string pdbPath)
    {
        if (string.IsNullOrWhiteSpace(pdbPath))
            return string.Empty;

        string path = pdbPath.Replace('/', '\\').Trim();

        // VB6 CodeView path: leading drive letter with leading slash, e.g. "/d/project/..."
        if (path.Length >= 3 && path[0] == '\\' && char.IsLetter(path[1]) && path[2] == '\\')
            path = char.ToUpper(path[1]) + ":" + path[2..];

        // Strip trailing backslash.
        path = path.TrimEnd('\\');

        // Normalize to full path if it's a relative path.
        try { path = Path.GetFullPath(path); }
        catch { /* best-effort; return what we have */ }

        return path;
    }

    /// <summary>
    /// Canonical spelling of a LOCAL source path used as a breakpoint key: forward slashes become
    /// backslashes, the path must be fully qualified (a relative spelling would silently depend on the
    /// debugger's working directory) and dot segments are collapsed. Case is kept (comparison is
    /// case-insensitive where keys are compared). Returns false with a message instead of throwing.
    /// </summary>
    public static bool TryCanonicalizeLocalSourcePath(string? raw, out string canonical, out string error)
    {
        canonical = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "the source file path is empty";
            return false;
        }

        string path = raw.Trim().Replace('/', '\\');
        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                error = $"the source file must be an absolute path (for example C:\\src\\Customer.cls), got '{raw.Trim()}'";
                return false;
            }
            canonical = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"invalid source file path '{raw.Trim()}': {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Normalize a local (VS Code) source path for comparison.
    /// </summary>
    public static string NormalizeLocalPath(string localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            return string.Empty;

        string path = localPath.Replace('/', '\\').Trim();
        path = path.TrimEnd('\\');

        try { path = Path.GetFullPath(path); }
        catch { /* best-effort */ }

        return path;
    }

    /// <summary>
    /// Try to match a PDB source file to a local file path.
    /// First tries a full-path match (after normalization), then falls back
    /// to basename-only matching when the full paths don't agree.
    /// Returns <c>true</c> when a match is found, with the matched local path.
    /// </summary>
    public static bool TryMatchSourceFile(
        string pdbSourceFile,
        IReadOnlyDictionary<string, string> sourceFileMap,
        out string matchedLocalPath,
        out bool isBasenameOnly)
    {
        matchedLocalPath = string.Empty;
        isBasenameOnly = false;

        if (string.IsNullOrWhiteSpace(pdbSourceFile))
            return false;

        string normalizedPdb = NormalizePdbPath(pdbSourceFile);
        string pdbBasename = Path.GetFileName(normalizedPdb);

        // 1. Full-path match through the source file map (most specific first).
        foreach (var mapping in sourceFileMap.OrderByDescending(kv => kv.Key.Length))
        {
            string mappedPdbRoot = NormalizePdbPath(mapping.Key);
            string localRoot = NormalizeLocalPath(mapping.Value);

            if (normalizedPdb.Equals(mappedPdbRoot, StringComparison.OrdinalIgnoreCase))
            {
                matchedLocalPath = localRoot;
                return true;
            }

            if (normalizedPdb.StartsWith(mappedPdbRoot + "\\", StringComparison.OrdinalIgnoreCase))
            {
                string suffix = normalizedPdb[(mappedPdbRoot.Length + 1)..];
                matchedLocalPath = Path.Combine(localRoot, suffix);
                return true;
            }
        }

        // 2. Basename fallback — same name in a different directory.
        // Only use this when there's exactly one mapping with that basename.
        var basenameMatches = sourceFileMap
            .Select(kv => (PdbRoot: NormalizePdbPath(kv.Key), LocalRoot: NormalizeLocalPath(kv.Value)))
            .Where(kv => string.Equals(Path.GetFileName(kv.PdbRoot), pdbBasename, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (basenameMatches.Count == 1)
        {
            matchedLocalPath = Path.Combine(basenameMatches[0].LocalRoot, pdbBasename);
            isBasenameOnly = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Check if two source file paths refer to the same file, handling
    /// VB6 CodeView path quirks. Uses basename as fallback.
    /// </summary>
    public static bool AreSameSourceFile(string path1, string path2)
    {
        if (string.IsNullOrWhiteSpace(path1) || string.IsNullOrWhiteSpace(path2))
            return false;

        string n1 = NormalizePdbPath(path1);
        string n2 = NormalizePdbPath(path2);

        if (string.Equals(n1, n2, StringComparison.OrdinalIgnoreCase))
            return true;

        // Basename fallback.
        return string.Equals(Path.GetFileName(n1), Path.GetFileName(n2), StringComparison.OrdinalIgnoreCase);
    }
}
