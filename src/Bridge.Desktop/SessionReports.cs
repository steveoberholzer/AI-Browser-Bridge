using System.Diagnostics;
using System.IO;
using System.Text;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Bridge.Governance;
using Bridge.Knowledge;

namespace Bridge.Desktop;

/// <summary>Writes a task's session report to the data folder (user-only) and opens it in the default browser.</summary>
public sealed class SessionReports(SessionReportStore store, BridgeRuntime rt, IAuditWriter audit, string operatorIdentity, string? folder = null)
{
    public string Folder { get; } = folder ?? BridgePaths.Reports;

    public IReadOnlyList<AgentTask> Recent(int max) => store.RecentTasks(max);

    /// <summary>Builds the report file and returns its path, or null if the task doesn't exist.</summary>
    public async Task<string?> WriteAsync(string taskId)
    {
        var data = store.Load(taskId, rt.Agents.Agents, rt.Profiles.List(), rt.Clock.UtcNow, operatorIdentity);
        if (data is null) return null;
        var check = await audit.VerifyChainAsync();
        data = data with { AuditCheck = check };
        Directory.CreateDirectory(Folder);
        UserOnlyAcl.ApplyToDirectory(Folder);
        var stamp = rt.Clock.UtcNow.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        var safeId = new string(taskId.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        var path = Path.Combine(Folder, $"report-{safeId}-{stamp}.html");
        await File.WriteAllTextAsync(path, SessionReport.RenderHtml(data), new UTF8Encoding(false));
        await audit.WriteAsync("operator", "report.created", agentId: data.Task.AgentId, operatorIdentity: operatorIdentity,
            details: $"task={taskId}; actions={data.Actions.Count}; file={Path.GetFileName(path)}");
        return path;
    }

    public async Task<string?> OpenAsync(string taskId)
    {
        var path = await WriteAsync(taskId);
        // AIBB_NO_SHELL_OPEN=1 (automated tests) writes the report without opening a browser window.
        if (path is not null && Environment.GetEnvironmentVariable("AIBB_NO_SHELL_OPEN") != "1")
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return path;
    }
}
