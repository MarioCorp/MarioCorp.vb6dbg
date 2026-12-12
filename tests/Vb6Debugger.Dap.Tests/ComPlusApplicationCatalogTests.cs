using Vb6Debugger.Runtime.ComPlus;
using Xunit;

namespace Vb6Debugger.Dap.Tests;

/// <summary>
/// COMAdmin catalog integration tests against a real COM+ registration. Set
/// VB6DBG_TEST_APP to a COM+ application name and VB6DBG_TEST_COMPONENT to the file name of a
/// component DLL registered in it; the tests are Skipped, with that reason, otherwise.
/// </summary>
public sealed class ComPlusApplicationCatalogTests
{
    private const string AppVar = "VB6DBG_TEST_APP";
    private const string ComponentVar = "VB6DBG_TEST_COMPONENT";

    private static string? Application => Environment.GetEnvironmentVariable(AppVar);
    private static string? Component => Environment.GetEnvironmentVariable(ComponentVar);

    public sealed class CatalogFactAttribute : FactAttribute
    {
        public CatalogFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(Application) || string.IsNullOrWhiteSpace(Component))
                Skip = $"Set {AppVar} and {ComponentVar} to a registered COM+ application and one of its component DLLs.";
        }
    }

    [CatalogFact]
    public void FindApplicationId_ResolvesTheNamedApplication()
    {
        Guid? appId = new ComPlusApplicationCatalog().FindApplicationId(Application!);

        Assert.NotNull(appId);
        Assert.NotEqual(Guid.Empty, appId!.Value);
    }

    [CatalogFact]
    public void FindComponentRegistration_MatchesRegisteredDll_AndRejectsUnknown()
    {
        var catalog = new ComPlusApplicationCatalog();
        Guid? appId = catalog.FindApplicationId(Application!);
        Assert.NotNull(appId);

        var registration = catalog.FindComponentRegistration(Application!, Component!);
        Assert.NotNull(registration);
        Assert.Equal(appId!.Value, registration!.ApplicationId);
        Assert.Equal(Component, Path.GetFileName(registration.DllPath), ignoreCase: true);
        Assert.False(string.IsNullOrWhiteSpace(registration.ComponentName));

        // Unknown or unregistered names are rejected, never guessed.
        Assert.Null(catalog.FindComponentRegistration(Application!, "definitely-not-registered-12345.dll"));
        Assert.Null(catalog.FindComponentRegistration("NonExistentApplication-12345", Component!));
    }

    [CatalogFact]
    public void FindAllComponentRegistrations_DiscoversTheOwningApplication_WithoutNamingIt()
    {
        var catalog = new ComPlusApplicationCatalog();
        Guid? appId = catalog.FindApplicationId(Application!);
        Assert.NotNull(appId);

        var matches = catalog.FindAllComponentRegistrations(Component!);
        Assert.Contains(matches, m => m.ApplicationId == appId!.Value);
        Assert.Empty(catalog.FindAllComponentRegistrations("definitely-not-registered-12345.dll"));
    }
}
