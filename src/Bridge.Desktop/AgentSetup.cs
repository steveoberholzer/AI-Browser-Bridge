using System.IO;

namespace Bridge.Desktop;

/// <summary>
/// Facts and ready-to-paste snippets for connecting an agent, shown in Help. Pure logic (unit tested).
/// Never includes a token: pairing is always approved by the operator in the app.
/// </summary>
public static class AgentSetup
{
    /// <summary>
    /// bridge.exe next to the app (installed and portable builds), else the CLI's build output in a source checkout.
    /// Null when it can't be found.
    /// </summary>
    public static string? FindBridgeExe(string appDir)
    {
        var beside = Path.Combine(appDir, "bridge.exe");
        if (File.Exists(beside)) return beside;
        // Source checkout: src\Bridge.Desktop\bin\<Config>\<tfm>\ -> src\Bridge.AgentCli\bin\<Config>\<tfm>\bridge.exe
        var dir = new DirectoryInfo(appDir.TrimEnd('\\', '/'));
        var tfm = dir.Name;
        var config = dir.Parent?.Name;
        var src = dir.Parent?.Parent?.Parent?.Parent;
        if (config is null || src is null) return null;
        var dev = Path.Combine(src.FullName, "Bridge.AgentCli", "bin", config, tfm, "bridge.exe");
        return File.Exists(dev) ? dev : null;
    }

    /// <summary>The docs folder shipped next to the app, else the repository's docs folder (walking up from a build).</summary>
    public static string? FindDocs(string appDir)
    {
        var dir = new DirectoryInfo(appDir);
        for (var i = 0; i < 7 && dir is not null; i++, dir = dir.Parent)
        {
            var docs = Path.Combine(dir.FullName, "docs");
            if (File.Exists(Path.Combine(docs, "mcp.md"))) return docs;
        }
        return null;
    }

    /// <summary>Token slot names are letters, digits, '-' and '_' (the CLI ignores anything else).</summary>
    public static bool IsValidSlot(string slot) => slot.Length > 0 && slot.All(c => char.IsLetterOrDigit(c) || c is '-' or '_');

    public static string ClaudeMcpCommand(string bridgeExe, string slot = "claude") =>
        $"claude mcp add --scope user browser-bridge --env AIBB_AGENT={slot} -- \"{bridgeExe}\" mcp";

    public static string CodexMcpToml(string bridgeExe, string slot = "codex") =>
        $"""
        [mcp_servers.browser_bridge]
        command = {TomlString(bridgeExe)}
        args = ["mcp"]
        env = {"{"} AIBB_AGENT = "{slot}" {"}"}
        tool_timeout_sec = 120
        # Codex doesn't ask before each bridge tool; this app still asks you before risky browser actions.
        default_tools_approval_mode = "approve"
        """;

    public static string CliPairCommand(string bridgeExe, string slot, string name) =>
        $"$env:AIBB_AGENT = \"{slot}\"; & \"{bridgeExe}\" pair --name \"{name}\"";

    /// <summary>TOML literal string (no escapes) when possible, else a basic string with escapes.</summary>
    public static string TomlString(string s) =>
        s.Contains('\'') || s.Contains('\n') ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : "'" + s + "'";
}
