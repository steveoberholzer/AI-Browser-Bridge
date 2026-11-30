// Linked into both Bridge.Core (desktop app) and Bridge.AgentCli (bridge.exe, which has no project references) so the
// two always agree on where the data folder is. A CLI that looked elsewhere would talk to a different app instance.
namespace Bridge.Shared;

internal static class DataRootResolver
{
    /// <summary>Marker file next to the executables that switches on portable mode.</summary>
    public const string PortableMarkerFile = "AiBrowserBridge.portable";

    /// <summary>Priority: AIBB_DATA_DIR, then &lt;app folder&gt;\data in portable mode, then %LOCALAPPDATA%\AiBrowserBridge.</summary>
    public static string Resolve(string? dataDirVariable, string appFolder) =>
        dataDirVariable is { Length: > 0 } d ? d
        : IsPortableFolder(appFolder) ? Path.Combine(appFolder, "data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AiBrowserBridge");

    public static bool IsPortableFolder(string appFolder) => File.Exists(Path.Combine(appFolder, PortableMarkerFile));

    public static string Current => Resolve(Environment.GetEnvironmentVariable("AIBB_DATA_DIR"), AppContext.BaseDirectory);
}
