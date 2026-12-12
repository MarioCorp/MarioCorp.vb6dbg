namespace Vb6Debugger.Core.Symbols;

/// <summary>
/// Resolves a local source file (and optional line) to the COM+ component whose
/// PDB carries the matching CodeView line records. This is the entry point of
/// the "source-agnostic" flow: the user places a breakpoint on a .cls/.frm/.bas
/// path and this resolver finds which component/Pdb owns it, so the debug
/// configuration no longer needs a hard-coded <c>component</c>.
///
/// Matching is deterministic and tiered (see <see cref="SourceMatchTier"/>):
/// exact normalized path, source-file-map exact, mapped basename, loose basename.
/// A candidate passes only if it is the single best match; across-PDB and
/// within-PDB ties are reported as ambiguity rather than guessed.
///
/// The resolver is dependency-injected (provider factory + optional identity
/// validator) so Core stays free of the Symbols/DIA implementation.
/// </summary>
public sealed class Vb6SourceTargetResolver
{
    /// <summary>
    /// Creates a symbol provider for the PDB at the given path and loads it.
    /// Implemented by the host (DAP layer) with the DIA-backed provider.
    /// </summary>
    public delegate ISymbolProvider ProviderFactory(string pdbPath);

    /// <summary>
    /// (pdbPath, componentDllPath) — validates that the DLL's CodeView identity
    /// agrees with the PDB. Returns Valid=false with a reason for stale pairs;
    /// returns Valid=true when the pair is consistent. A null validator disables
    /// the identity gate.
    /// </summary>
    public delegate (bool Valid, string? Reason) IdentityValidator(string pdbPath, string dllPath);

    private readonly ProviderFactory _providerFactory;
    private readonly IdentityValidator? _identityValidator;

    public Vb6SourceTargetResolver(ProviderFactory providerFactory, IdentityValidator? identityValidator = null)
    {
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        _identityValidator = identityValidator;
    }

    /// <summary>
    /// Resolve <paramref name="localSourceFile"/> against the PDBs found under
    /// <paramref name="symbolSearchPaths"/> (semicolon-separated, each entry
    /// searched top-level for *.pdb).
    /// </summary>
    public SourceTargetResult Resolve(
        string localSourceFile,
        IReadOnlyList<string> symbolSearchPaths,
        IReadOnlyDictionary<string, string>? sourceFileMap = null,
        int? requestedLine = null)
    {
        var map = sourceFileMap ?? new Dictionary<string, string>();
        string localNormalized = Vb6PathNormalizer.NormalizeLocalPath(localSourceFile);
        if (string.IsNullOrEmpty(localNormalized))
        {
            return new SourceTargetResult
            {
                Candidates = Array.Empty<SourceTargetCandidate>(),
                Reason = $"no source file given",
            };
        }

        var candidates = new List<SourceTargetCandidate>();
        var roots = ExpandRoots(symbolSearchPaths);

        if (roots.Count == 0)
        {
            return new SourceTargetResult
            {
                Candidates = Array.Empty<SourceTargetCandidate>(),
                Reason = $"no symbol search paths configured for source file '{localNormalized}'",
            };
        }

        foreach (string root in roots)
        {
            foreach (string pdbPath in EnumeratePdbs(root))
            {
                candidates.Add(ExaminePdb(pdbPath, root, localNormalized, map, requestedLine));
            }
        }

        return Select(candidates, localNormalized);
    }

    /// <summary>
    /// Rank examined candidates. Across-PDB and within-PDB ties at the winning
    /// tier are reported as ambiguity; otherwise the single best is selected.
    /// </summary>
    private static SourceTargetResult Select(List<SourceTargetCandidate> candidates, string localNormalized)
    {
        var selectable = candidates
            .Where(c => c.Selectable)
            .OrderByDescending(c => c.MatchTier)
            .ThenByDescending(c => c.HasRequestedLine)
            .ThenBy(c => Path.GetFileName(c.PdbPath), StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.PdbPath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (selectable.Count == 0)
        {
            string reasons = string.Join("; ", candidates
                .OrderBy(c => Path.GetFileName(c.PdbPath), StringComparer.OrdinalIgnoreCase)
                .Select(c => $"'{Path.GetFileName(c.PdbPath)}': {c.RejectionReason}"));
            return new SourceTargetResult
            {
                Candidates = candidates,
                Reason = reasons.Length == 0
                    ? $"no PDB found under the symbol search roots for '{localNormalized}'"
                    : $"no usable candidate for '{localNormalized}' — {reasons}",
            };
        }

        SourceTargetCandidate best = selectable[0];
        SourceMatchTier bestTier = best.MatchTier;
        var topTier = selectable.Where(c => c.MatchTier == bestTier).ToList();
        bool ambiguous = topTier.Count > 1 || topTier[0].InternalAmbiguity;

        if (ambiguous)
        {
            string names = string.Join(", ", topTier.Select(c => $"{Path.GetFileName(c.PdbPath)} [{c.PdbSourceFile}]"));
            return new SourceTargetResult
            {
                Candidates = candidates,
                Reason = $"ambiguous source match for '{localNormalized}': {names}",
            };
        }

        return new SourceTargetResult
        {
            Selected = best,
            Candidates = candidates,
            Reason = $"selected {best.MatchTier} match in '{best.PdbPath}' ({best.PdbSourceFile})",
        };
    }

    private SourceTargetCandidate ExaminePdb(
        string pdbPath, string root, string localNormalized,
        IReadOnlyDictionary<string, string> sourceFileMap, int? requestedLine)
    {
        string componentName = Path.GetFileNameWithoutExtension(pdbPath) + ".dll";
        string componentDllPath = Path.Combine(root, componentName);

        var candidate = new SourceTargetCandidate
        {
            RootDir = root,
            PdbPath = pdbPath,
            ComponentName = componentName,
            ComponentDllPath = componentDllPath,
            PdbSourceFile = "",
            MatchTier = SourceMatchTier.None,
            IsBasenameOnly = false,
        };

        if (!File.Exists(componentDllPath))
        {
            return candidate with
            {
                RejectionReason = $"no component DLL '{componentName}' beside the PDB",
            };
        }

        if (_identityValidator != null)
        {
            var (valid, reason) = _identityValidator(pdbPath, componentDllPath);
            if (!valid)
            {
                return candidate with
                {
                    IdentityRejection = reason,
                    IdentityValidated = true,
                    RejectionReason = $"identity rejected: {reason}",
                };
            }
            candidate = candidate with { IdentityValidated = true };
        }

        ISymbolProvider? provider = null;
        try
        {
            provider = _providerFactory(pdbPath);
            var matched = BestSourceMatch(
                provider, localNormalized, sourceFileMap, requestedLine,
                out string pdbSourceFile, out bool internalTie);
            bool isBasenameMatch = matched is SourceMatchTier.Basename or SourceMatchTier.MappedBasename;

            if (matched == SourceMatchTier.None)
            {
                return candidate with
                {
                    PdbSourceFile = pdbSourceFile,
                    RejectionReason = $"no source file matched '{localNormalized}'",
                };
            }

            var fileLines = provider.FindLinesBySourceFile(pdbSourceFile);
            bool hasRequestedLine = requestedLine is { } wanted && fileLines.Any(l => l.LineNumber == wanted);

            // A line without its own record can still bind: the engine snaps it forward inside the procedure.
            // Ask the same binder, so the preflight never disagrees with what a breakpoint will do.
            string? lineBinding = null;
            bool requestedLineBinds = hasRequestedLine;
            if (requestedLine is { } asked && !hasRequestedLine)
            {
                var snap = Vb6Debugger.Core.Engine.SourceLineMatcher.SnapForward(asked, null, fileLines);
                requestedLineBinds = snap.Bound != null;
                lineBinding = snap.Bound is { } bound
                    ? $"snaps forward to line {bound.LineNumber} in {bound.FunctionName}"
                    : snap.Refusal;
            }

            return candidate with
            {
                PdbSourceFile = pdbSourceFile,
                MatchTier = matched,
                IsBasenameOnly = isBasenameMatch,
                InternalAmbiguity = internalTie,
                HasRequestedLine = hasRequestedLine,
                LineBinding = lineBinding,
                RequestedLineBinds = requestedLineBinds,
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return candidate with { RejectionReason = $"could not read PDB: {ex.Message}" };
        }
        finally
        {
            (provider as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// Find the strongest source-file match inside <paramref name="provider"/>.
    /// Returns the best tier (None when nothing matched) and the strongest
    /// matching PDB source path; sets <paramref name="internalTie"/> when two
    /// source files tied at the best tier with equal line presence.
    /// </summary>
    private static SourceMatchTier BestSourceMatch(
        ISymbolProvider provider, string localNormalized,
        IReadOnlyDictionary<string, string> sourceFileMap, int? requestedLine,
        out string bestPdbSourceFile, out bool internalTie)
    {
        bestPdbSourceFile = "";
        internalTie = false;
        SourceMatchTier best = SourceMatchTier.None;
        bool hasLine = false;

        foreach (string pdbSource in provider.EnumerateSourceFiles() ?? Array.Empty<string>())
        {
            SourceMatchTier tier = TierFor(pdbSource, localNormalized, sourceFileMap);
            if (tier == SourceMatchTier.None) continue;

            bool lineOk = requestedLine is { } line &&
                provider.FindLinesBySourceFile(pdbSource).Any(l => l.LineNumber == line);
            if (tier > best || (tier == best && lineOk && !hasLine))
            {
                best = tier;
                bestPdbSourceFile = pdbSource;
                hasLine = lineOk;
                internalTie = false;
            }
            else if (tier == best && lineOk == hasLine && pdbSource != bestPdbSourceFile)
            {
                internalTie = true;
            }
        }

        return best;
    }

    private static SourceMatchTier TierFor(
        string pdbSource, string localNormalized,
        IReadOnlyDictionary<string, string> sourceFileMap)
    {
        if (string.IsNullOrWhiteSpace(pdbSource)) return SourceMatchTier.None;

        string normalizedPdb = Vb6PathNormalizer.NormalizePdbPath(pdbSource);

        // Exact normalized path (covers the /d/... drive form).
        if (string.Equals(normalizedPdb, localNormalized, StringComparison.OrdinalIgnoreCase))
            return SourceMatchTier.Exact;

        // Map-assisted match; the map provider also reports basename fallbacks.
        if (sourceFileMap.Count > 0 &&
            Vb6PathNormalizer.TryMatchSourceFile(pdbSource, sourceFileMap, out string matchedLocal, out bool isBasenameOnly) &&
            string.Equals(Vb6PathNormalizer.NormalizeLocalPath(matchedLocal), localNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return isBasenameOnly ? SourceMatchTier.MappedBasename : SourceMatchTier.MappedExact;
        }

        // Loose basename fallback (no map).
        if (string.Equals(Path.GetFileName(normalizedPdb), Path.GetFileName(localNormalized), StringComparison.OrdinalIgnoreCase))
            return SourceMatchTier.Basename;

        return SourceMatchTier.None;
    }

    private static List<string> ExpandRoots(IReadOnlyList<string> symbolSearchPaths)
    {
        var roots = new List<string>();
        if (symbolSearchPaths == null) return roots;
        foreach (string entry in symbolSearchPaths)
        {
            foreach (string part in (entry ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = part.Trim();
                if (trimmed.Length == 0) continue;
                try { trimmed = Path.GetFullPath(trimmed); } catch { /* keep as-is */ }
                if (!roots.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    roots.Add(trimmed);
            }
        }
        return roots;
    }

    private static IEnumerable<string> EnumeratePdbs(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();
        try
        {
            return Directory.EnumerateFiles(root, "*.pdb", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}