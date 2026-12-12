using System.Runtime.InteropServices;

namespace Vb6Debugger.Runtime.ComPlus;

/// <summary>Reads COM+ application names and AppIDs from the local COM+ catalog.</summary>
public sealed class ComPlusApplicationCatalog
{
    private const int ComAdminObjectErrors = unchecked((int)0x80110401);

    /// <summary>A component registration observed under a COM+ application.</summary>
    public sealed record ComponentRegistration(
        Guid ApplicationId,
        string ComponentName,
        string DllPath,
        string ApplicationName = "");

    public Guid? FindApplicationId(string applicationName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        if (!OperatingSystem.IsWindows()) return null;

        Type? catalogType = Type.GetTypeFromProgID("COMAdmin.COMAdminCatalog");
        if (catalogType == null) return null;

        object? catalog = null;
        object? applications = null;
        try
        {
            catalog = Activator.CreateInstance(catalogType);
            if (catalog == null) return null;

            dynamic catalogObject = catalog;
            applications = catalogObject.GetCollection("Applications");
            if (applications == null) return null;

            dynamic collection = applications;
            collection.Populate();
            int count = Convert.ToInt32(collection.Count, System.Globalization.CultureInfo.InvariantCulture);
            for (int index = 0; index < count; index++)
            {
                dynamic application = collection.Item(index);
                string? name = Convert.ToString(application.Name, System.Globalization.CultureInfo.InvariantCulture);
                if (!string.Equals(name, applicationName, StringComparison.OrdinalIgnoreCase)) continue;

                string? key = Convert.ToString(application.Key, System.Globalization.CultureInfo.InvariantCulture);
                if (Guid.TryParse(key?.Trim('{', '}'), out var appId)) return appId;
                return null;
            }

            return null;
        }
        finally
        {
            ReleaseComObject(applications);
            ReleaseComObject(catalog);
        }
    }

    /// <summary>
    /// Verify that a deployed component DLL is registered under the given COM+
    /// application. Returns the registration (AppID, ProgID component name, and
    /// registration DLL path) or null when the application or component is not
    /// registered. Used by source-driven attach to confirm that a resolver-selected
    /// DLL really belongs to the one application named in the launch configuration.
    /// </summary>
public ComponentRegistration? FindComponentRegistration(string applicationName, string componentDllName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(componentDllName);
        if (!OperatingSystem.IsWindows()) return null;

        string wanted = Path.GetFileName(componentDllName);
        Type? catalogType = Type.GetTypeFromProgID("COMAdmin.COMAdminCatalog");
        if (catalogType == null) return null;

        object? catalog = null;
        object? applications = null;
        object? components = null;
        try
        {
            catalog = Activator.CreateInstance(catalogType);
            if (catalog == null) return null;

            dynamic catalogObject = catalog;
            applications = catalogObject.GetCollection("Applications");
            if (applications == null) return null;

            dynamic appCollection = applications;
            appCollection.Populate();
            int appCount = Convert.ToInt32(appCollection.Count, System.Globalization.CultureInfo.InvariantCulture);
            for (int index = 0; index < appCount; index++)
            {
                dynamic application = appCollection.Item(index);
                string? name = Convert.ToString(application.Name, System.Globalization.CultureInfo.InvariantCulture);
                string? key = Convert.ToString(application.Key, System.Globalization.CultureInfo.InvariantCulture);
                bool matchesName = string.Equals(name, applicationName, StringComparison.OrdinalIgnoreCase);
                bool matchesGuid = Guid.TryParse(applicationName.Trim('{', '}'), out var requestedGuid) &&
                                   Guid.TryParse(key?.Trim('{', '}'), out var keyGuid) &&
                                   requestedGuid == keyGuid;
                if (!matchesName && !matchesGuid) continue;

                if (!Guid.TryParse(key?.Trim('{', '}'), out var appId)) return null;

                // GetCollection is on the parent collection, scoped by the app key.
                // Access component properties via ICatalogObject.Value("propertyName").
                components = appCollection.GetCollection("Components", key);
                dynamic componentCollection = components;
                try
                {
                    componentCollection.Populate();
                }
                catch (COMException ex) when (ex.HResult == ComAdminObjectErrors)
                {
                    // COMAdmin can report object-level errors for unrelated catalog
                    // entries while still materializing accessible items. Continue
                    // with the collection and return only an exact DLL-name match;
                    // an unobserved/invalid entry is never guessed as a registration.
                }
                int componentCount = Convert.ToInt32(componentCollection.Count, System.Globalization.CultureInfo.InvariantCulture);
                for (int ci = 0; ci < componentCount; ci++)
                {
                    dynamic component = componentCollection.Item(ci);
                    string? registrationDll = "";
                    try { registrationDll = Convert.ToString(component.Value("DLL"), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
                    catch { /* property may not exist on all component types */ }
                    string? progId = "";
                    try { progId = Convert.ToString(component.Value("ProgID"), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
                    catch { /* property may not exist on all component types */ }

                    if (string.Equals(Path.GetFileName(registrationDll), wanted, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(progId))
                    {
                        return new ComponentRegistration(appId, progId, registrationDll, name ?? string.Empty);
                    }
                }
                return null;
            }

            return null;
        }
        finally
        {
            ReleaseComObject(components);
            ReleaseComObject(applications);
            ReleaseComObject(catalog);
        }
    }

    /// <summary>
    /// Enumerates all COM+ applications and returns one entry per application that
    /// registers <paramref name="componentDllName"/>. Used for automatic application
    /// discovery when <c>comPlusApplication</c> is omitted in <c>launch.json</c>.
    /// </summary>
    public IReadOnlyList<ComponentRegistration> FindAllComponentRegistrations(string componentDllName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentDllName);
        if (!OperatingSystem.IsWindows()) return Array.Empty<ComponentRegistration>();

        string wanted = Path.GetFileName(componentDllName);
        Type? catalogType = Type.GetTypeFromProgID("COMAdmin.COMAdminCatalog");
        if (catalogType == null) return Array.Empty<ComponentRegistration>();

        object? catalog = null;
        object? applications = null;
        var matches = new List<ComponentRegistration>();
        try
        {
            catalog = Activator.CreateInstance(catalogType);
            if (catalog == null) return matches;

            dynamic catalogObject = catalog;
            applications = catalogObject.GetCollection("Applications");
            if (applications == null) return matches;

            dynamic appCollection = applications;
            appCollection.Populate();
            int appCount = Convert.ToInt32(appCollection.Count, System.Globalization.CultureInfo.InvariantCulture);
            for (int index = 0; index < appCount; index++)
            {
                dynamic application = appCollection.Item(index);
                string? appName = Convert.ToString(application.Name, System.Globalization.CultureInfo.InvariantCulture);
                string? key = Convert.ToString(application.Key, System.Globalization.CultureInfo.InvariantCulture);
                if (!Guid.TryParse(key?.Trim('{', '}'), out var appId)) continue;

                object? components = null;
                try
                {
                    bool isSystem = false;
                    try { isSystem = Convert.ToBoolean(application.Value("IsSystem"), System.Globalization.CultureInfo.InvariantCulture); }
                    catch { }
                    if (isSystem) continue;

                    components = appCollection.GetCollection("Components", key);
                    dynamic componentCollection = components;
                    try { componentCollection.Populate(); }
                    catch (COMException ex) when (ex.HResult == ComAdminObjectErrors) { }

                    int componentCount = Convert.ToInt32(componentCollection.Count, System.Globalization.CultureInfo.InvariantCulture);
                    for (int ci = 0; ci < componentCount; ci++)
                    {
                        dynamic component = componentCollection.Item(ci);
                        try
                        {
                            string? registrationDll = "";
                            try { registrationDll = Convert.ToString(component.Value("DLL"), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
                            catch { }
                            string? progId = "";
                            try { progId = Convert.ToString(component.Value("ProgID"), System.Globalization.CultureInfo.InvariantCulture) ?? ""; }
                            catch { }

                            if (string.Equals(Path.GetFileName(registrationDll), wanted, StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(progId))
                            {
                                matches.Add(new ComponentRegistration(appId, progId, registrationDll, appName ?? string.Empty));
                                break; // one registration per COM+ application
                            }
                        }
                        finally
                        {
                            ReleaseComObject(component);
                        }
                    }
                }
                catch (COMException)
                {
                    // Skip inaccessible system applications.
                }
                finally
                {
                    ReleaseComObject(components);
                    ReleaseComObject(application);
                }
            }

            return matches;
        }
        finally
        {
            ReleaseComObject(applications);
            ReleaseComObject(catalog);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (OperatingSystem.IsWindows() && value != null && Marshal.IsComObject(value))
            Marshal.FinalReleaseComObject(value);
    }
}
