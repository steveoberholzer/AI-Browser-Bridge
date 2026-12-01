using System.IO;
using System.Text;
using System.Text.Json;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Extensions.Logging;

namespace Bridge.Desktop;

/// <summary>Non-secret UI settings (theme, last profile, window placement). Never holds tokens or modes that weaken safety.</summary>
public sealed class AppSettings
{
    public string Theme { get; set; } = "Light";
    public string? LastProfileId { get; set; }
    public int ApiPort { get; set; } = 9876;
    public bool CaptureResponseHeaders { get; set; }
    public int AuditRetentionDays { get; set; } = 0; // 0 = keep forever (audit is append-only)
    public int LogRetentionDays { get; set; } = 14;
    public double PanelWidth { get; set; } = 440;
    /// <summary>Windows notifications when an approval, question or pairing request arrives while the window is in the background.</summary>
    public bool DesktopNotifications { get; set; } = true;

    private static string FilePath => Path.Combine(BridgePaths.Settings, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), BridgeJson.Options) ?? new();
        }
        catch (Exception) { /* corrupt settings fall back to defaults */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(BridgePaths.Settings);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, BridgeJson.Indented));
        }
        catch (Exception) { }
    }
}

/// <summary>Organisational hard restrictions loaded from org-restrictions.json (read-only to the app; agents cannot change it).</summary>
public static class OrgRestrictions
{
    public static string FilePath => Path.Combine(BridgePaths.Settings, "org-restrictions.json");

    public static HardRestrictions Load(ILogger log)
    {
        try
        {
            if (!File.Exists(FilePath)) return new HardRestrictions();
            return JsonSerializer.Deserialize<HardRestrictions>(File.ReadAllText(FilePath), BridgeJson.Options) ?? new HardRestrictions();
        }
        catch (Exception ex)
        {
            // Fail closed: a corrupt restrictions file must not silently lift restrictions.
            log.LogError(ex, "org-restrictions.json is invalid; applying strict fallback restrictions");
            return new HardRestrictions
            {
                ProhibitedActionTypes = [ActionType.ExecuteScript, ActionType.Cdp],
                NoPrivilegedActionsIn = [EnvironmentKind.Prod, EnvironmentKind.Unknown],
                AllowUnrestrictedInProd = false,
            };
        }
    }
}

/// <summary>Minimal rolling file logger. Messages pass through the redactor before being written.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly string _dir;
    private readonly LogLevel _min;

    public FileLoggerProvider(string dir, LogLevel min, int retentionDays)
    {
        _dir = dir;
        _min = min;
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var f in Directory.GetFiles(dir, "bridge-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-retentionDays)) File.Delete(f);
        }
        catch (Exception) { }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(LogLevel level, string category, string message, Exception? ex)
    {
        if (level < _min) return;
        var line = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz")).Append(' ')
            .Append(level.ToString().ToUpperInvariant()[..4]).Append(' ')
            .Append(category).Append(": ")
            .Append(Redactor.RedactText(message));
        if (ex is not null) line.Append(" | ").Append(Redactor.RedactText(ex.ToString()));
        lock (_gate)
        {
            try { File.AppendAllText(Path.Combine(_dir, $"bridge-{DateTime.Now:yyyyMMdd}.log"), line.AppendLine().ToString()); }
            catch (IOException) { }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= owner._min;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Write(logLevel, category, formatter(state, exception), exception);
    }
}
