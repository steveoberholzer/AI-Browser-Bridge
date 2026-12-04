namespace Bridge.Core.Models;

/// <summary>
/// A starting point for a new profile: allowed origins and a home page for a common admin site. Templates never set
/// the environment (DEV/UAT/PROD): the operator always classifies it. Sign-in pages (login.microsoftonline.com etc.)
/// are deliberately NOT allowed origins: agents never act on sign-in, the operator signs in.
/// </summary>
public sealed record ProfileTemplate(string Name, string Description, string HomeUrl, IReadOnlyList<string> AllowedOrigins);

/// <summary>The allowed-origin patterns of an open profile: every http(s) origin.</summary>
public static class AnyOrigin
{
    public const string Https = "https://*";
    public const string Http = "http://*";
}

public static class ProfileTemplates
{
    /// <summary>Hosts the Azure / Entra / Intune portals load their blades from (cross-origin frames).</summary>
    private const string PortalExtensions = "https://*.portal.azure.net";

    public static IReadOnlyList<ProfileTemplate> All { get; } =
    [
        new("Blank", "No allowed origins: agents can only observe until you add some.", "about:blank", []),
        new("Open (any website)",
            "Agents may act on any http(s) website. Organisational restrictions still apply, and risky actions still ask " +
            "unless you grant an unrestricted lease. Use it for general browsing and research, not for a customer's tenant.",
            "about:blank", [AnyOrigin.Https, AnyOrigin.Http]),
        new("Microsoft Entra admin center",
            "Entra ID: users, groups, apps, conditional access. Sign in yourself; agents never act on the Microsoft sign-in page.",
            "https://entra.microsoft.com/", ["https://entra.microsoft.com", PortalExtensions]),
        new("Azure portal",
            "Azure resources and Entra blades in the Azure portal, including tenant-specific portal addresses.",
            "https://portal.azure.com/", ["https://portal.azure.com", "https://*.portal.azure.com", PortalExtensions]),
        new("Microsoft Intune admin center",
            "Devices, compliance and app policies.",
            "https://intune.microsoft.com/", ["https://intune.microsoft.com", PortalExtensions]),
        new("Microsoft 365 admin center",
            "M365 admin, Exchange admin and Teams admin. Add your tenant's SharePoint admin address (https://<tenant>-admin.sharepoint.com) if needed.",
            "https://admin.microsoft.com/",
            ["https://admin.microsoft.com", "https://admin.exchange.microsoft.com", "https://admin.teams.microsoft.com"]),
        new("Local test site",
            "The bundled deterministic test site (tests/Bridge.TestSite) for trying the bridge safely.",
            "http://127.0.0.1:5199/", ["http://127.0.0.1:5199", "http://localhost:5199"]),
    ];
}
