using System.IO;
using Bridge.Desktop;

namespace Bridge.UiTests;

public class AgentSetupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aibb-help-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public void Finds_bridge_exe_beside_the_app_first()
    {
        var app = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        File.WriteAllText(Path.Combine(app, "bridge.exe"), "");
        Assert.Equal(Path.Combine(app, "bridge.exe"), AgentSetup.FindBridgeExe(app));
    }

    [Fact]
    public void Finds_bridge_exe_in_a_source_checkout_and_null_when_missing()
    {
        var app = Directory.CreateDirectory(Path.Combine(_root, "src", "Bridge.Desktop", "bin", "Debug", "net10.0-windows")).FullName;
        Assert.Null(AgentSetup.FindBridgeExe(app));
        var cli = Directory.CreateDirectory(Path.Combine(_root, "src", "Bridge.AgentCli", "bin", "Debug", "net10.0-windows")).FullName;
        File.WriteAllText(Path.Combine(cli, "bridge.exe"), "");
        Assert.Equal(Path.Combine(cli, "bridge.exe"), AgentSetup.FindBridgeExe(app + "\\"));
    }

    [Fact]
    public void Finds_docs_beside_the_app_or_up_the_tree()
    {
        var app = Directory.CreateDirectory(Path.Combine(_root, "src", "X", "bin", "Debug", "tfm")).FullName;
        Assert.Null(AgentSetup.FindDocs(app));
        var docs = Directory.CreateDirectory(Path.Combine(_root, "docs")).FullName;
        File.WriteAllText(Path.Combine(docs, "mcp.md"), "");
        Assert.Equal(docs, AgentSetup.FindDocs(app));
    }

    [Fact]
    public void Codex_toml_uses_a_literal_string_and_escapes_when_it_must()
    {
        var toml = AgentSetup.CodexMcpToml(@"C:\Program Files\AI Browser Bridge\bridge.exe");
        Assert.Contains(@"command = 'C:\Program Files\AI Browser Bridge\bridge.exe'", toml);
        Assert.Contains("args = [\"mcp\"]", toml);
        Assert.Contains("env = { AIBB_AGENT = \"codex\" }", toml);
        Assert.Contains("default_tools_approval_mode = \"approve\"", toml);
        Assert.StartsWith("[mcp_servers.browser_bridge]", toml);
        Assert.Equal("\"C:\\\\it's\\\\bridge.exe\"", AgentSetup.TomlString(@"C:\it's\bridge.exe"));
    }

    [Fact]
    public void Claude_command_quotes_the_path_and_sets_the_slot()
    {
        var cmd = AgentSetup.ClaudeMcpCommand(@"C:\A B\bridge.exe");
        Assert.Equal("claude mcp add --scope user browser-bridge --env AIBB_AGENT=claude -- \"C:\\A B\\bridge.exe\" mcp", cmd);
        Assert.Contains("AIBB_AGENT = \"codex\"", AgentSetup.CliPairCommand(@"C:\b.exe", "codex", "Codex"));
        Assert.True(AgentSetup.IsValidSlot("codex-2_x"));
        Assert.False(AgentSetup.IsValidSlot("bad slot"));
    }
}
