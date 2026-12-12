using System.Reflection;

namespace Vb6Debugger.Core;

/// <summary>
/// The vb6dbg version, from <c>Directory.Build.props</c> (the single version source), without the
/// source-revision suffix. Used by <c>vb6dbg --version</c>, the MCP <c>serverInfo</c> and the doctor report.
/// </summary>
public static class ProductVersion
{
    public static string Current { get; } = Compute();

    private static string Compute()
    {
        var assembly = typeof(ProductVersion).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            int plus = informational.IndexOf('+');
            return plus > 0 ? informational[..plus] : informational;
        }
        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
