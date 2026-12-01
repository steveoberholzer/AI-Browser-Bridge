using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Bridge.Core.Contracts;
using Bridge.Core.Models;

namespace Bridge.Core.Util;

public sealed class SystemClock : IClock
{
    private static readonly long Start = Stopwatch.GetTimestamp();
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public TimeSpan MonotonicNow => Stopwatch.GetElapsedTime(Start);
}

/// <summary>Deterministic clock for tests and simulations.</summary>
public sealed class ManualClock(DateTimeOffset? start = null) : IClock
{
    private readonly object _gate = new();
    private DateTimeOffset _utc = start ?? new DateTimeOffset(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);
    private TimeSpan _mono = TimeSpan.FromHours(1);

    public DateTimeOffset UtcNow { get { lock (_gate) return _utc; } }
    public TimeSpan MonotonicNow { get { lock (_gate) return _mono; } }

    public void Advance(TimeSpan by) { lock (_gate) { _utc += by; _mono += by; } }
    /// <summary>Simulates a wall-clock change that must not affect monotonic expiry.</summary>
    public void SetWallClock(DateTimeOffset utc) { lock (_gate) _utc = utc; }
}

public static class Ids
{
    public static string New(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
    public static string Guid32() => Guid.NewGuid().ToString("N");

    public static string RandomToken(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string RandomDigits(int count)
    {
        var sb = new StringBuilder(count);
        for (var i = 0; i < count; i++) sb.Append((char)('0' + RandomNumberGenerator.GetInt32(10)));
        return sb.ToString();
    }

    public static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public static bool FixedTimeEqualsHex(string a, string b) =>
        a.Length == b.Length && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}

public static class BridgeJson
{
    public static readonly JsonSerializerOptions Options = Create(false);
    public static readonly JsonSerializerOptions Indented = Create(true);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        return o;
    }

    public static string Serialize<T>(T value, bool indented = false) =>
        JsonSerializer.Serialize(value, indented ? Indented : Options);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

public static class OriginUtil
{
    public static string GetOrigin(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "";
        if (u.Scheme is not ("http" or "https")) return u.Scheme + ":";
        return u.IsDefaultPort ? $"{u.Scheme}://{u.Host}".ToLowerInvariant() : $"{u.Scheme}://{u.Host}:{u.Port}".ToLowerInvariant();
    }

    /// <summary>Glob match for origins: "*" matches within a host label sequence, e.g. https://*.example.com.</summary>
    public static bool Matches(string origin, string pattern)
    {
        if (string.IsNullOrEmpty(pattern)) return false;
        if (pattern == "*") return true;
        var regex = "^" + Regex.Escape(pattern.TrimEnd('/').ToLowerInvariant()).Replace("\\*", "[^/]*") + "$";
        return Regex.IsMatch(origin.ToLowerInvariant(), regex, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    public static bool InList(string origin, IEnumerable<string> patterns) => patterns.Any(p => Matches(origin, p));

    public static bool IsNonWebScheme(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is not ("http" or "https" or "about");
}

/// <summary>
/// Redacts secrets from text. Applied before persistence (audit, recordings, knowledge, logs), not only on export.
/// Redaction is pattern-based and best-effort; it is documented as such.
/// </summary>
public static partial class Redactor
{
    public const string Mask = "[REDACTED]";

    private static readonly string[] SensitiveNameFragments =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "api-key", "auth", "otp", "mfa", "totp",
        "passcode", "pin", "cvv", "cvc", "ccnum", "cardnumber", "card-number", "cc-number", "iban", "session", "cookie",
        "signature", "sig", "code_verifier", "client_secret", "access_token", "refresh_token", "id_token", "sas"
    ];

    private static readonly HashSet<string> SensitiveHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "proxy-authorization", "cookie", "set-cookie", "x-api-key", "x-auth-token", "x-csrf-token",
        "x-xsrf-token", "ocp-apim-subscription-key", "x-ms-token-aad-access-token", "x-functions-key"
    };

    [GeneratedRegex(@"(?i)\bbearer\s+[a-z0-9\-\._~\+/]+=*")]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\beyJ[a-zA-Z0-9_\-]{8,}\.[a-zA-Z0-9_\-]{8,}\.[a-zA-Z0-9_\-]{8,}")]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)\b(password|passwd|pwd|secret|token|api[_\-]?key|client_secret|access_token|refresh_token|id_token|sig|signature|code)\s*([=:])\s*(""[^""]*""|'[^']*'|[^\s&;,""']+)")]
    private static partial Regex KeyValueRegex();

    [GeneratedRegex(@"\b(?:\d[ \-]?){13,19}\b")]
    private static partial Regex CardRegex();

    [GeneratedRegex(@"(?i)\b(AccountKey|SharedAccessKey|Password)=[^;""'\s]+")]
    private static partial Regex ConnStringRegex();

    [GeneratedRegex(@"\b(sk|pk|rk|ghp|gho|xox[abp])[-_][A-Za-z0-9_\-]{16,}\b")]
    private static partial Regex ApiKeyRegex();

    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var spaced = name.ToLowerInvariant();
        var n = spaced.Replace(" ", "");
        return SensitiveNameFragments.Any(f => f.Length <= 3 ? Regex.IsMatch(spaced, $@"(^|[^a-z]){Regex.Escape(f)}([^a-z]|$)") : n.Contains(f));
    }

    public static bool IsSensitiveHeader(string name) => SensitiveHeaders.Contains(name);

    public static string? RedactText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = BearerRegex().Replace(text, "Bearer " + Mask);
        s = JwtRegex().Replace(s, Mask);
        s = KeyValueRegex().Replace(s, m => $"{m.Groups[1].Value}{m.Groups[2].Value}{Mask}");
        s = ConnStringRegex().Replace(s, m => $"{m.Groups[1].Value}={Mask}");
        s = ApiKeyRegex().Replace(s, Mask);
        s = CardRegex().Replace(s, m => m.Value.Count(char.IsDigit) >= 13 ? Mask : m.Value);
        return s;
    }

    /// <summary>Redacts sensitive query parameters and fragments from a URL.</summary>
    public static string? RedactUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return RedactText(url);
        var builder = new UriBuilder(u) { UserName = "", Password = "" };
        if (!string.IsNullOrEmpty(u.Query))
        {
            var parts = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p =>
            {
                var idx = p.IndexOf('=');
                var key = idx >= 0 ? p[..idx] : p;
                return IsSensitiveName(Uri.UnescapeDataString(key)) ? $"{key}={Mask}" : p;
            });
            builder.Query = string.Join("&", parts);
        }
        if (!string.IsNullOrEmpty(u.Fragment) && (u.Fragment.Contains("token", StringComparison.OrdinalIgnoreCase) || u.Fragment.Contains("code=", StringComparison.OrdinalIgnoreCase)))
            builder.Fragment = Mask;
        var result = builder.Uri.ToString();
        return RedactText(result);
    }

    public static IReadOnlyDictionary<string, string> RedactHeaders(IEnumerable<KeyValuePair<string, string>> headers) =>
        headers.ToDictionary(h => h.Key, h => IsSensitiveHeader(h.Key) ? Mask : RedactText(h.Value) ?? "", StringComparer.OrdinalIgnoreCase);

    public static string Truncate(string? s, int max) =>
        s is null ? "" : s.Length <= max ? s : s[..max] + "…";
}

/// <summary>Canonical hash of the executable content of an action; approvals are bound to it.</summary>
public static class ActionHasher
{
    public static string Hash(BrowserActionRequest r)
    {
        var canonical = new
        {
            r.TaskId, r.TabId, Type = r.Type?.ToString(), Target = r.Target?.ToString(), r.Url, r.Value,
            Values = r.Values is null ? null : string.Join("\u001f", r.Values), r.Key,
            Modifiers = r.Modifiers is null ? null : string.Join(",", r.Modifiers), r.DeltaX, r.DeltaY,
            Destination = r.Destination?.ToString(), Files = r.Files is null ? null : string.Join("\u001f", r.Files), r.Accept,
            Wait = r.Wait is null ? null : JsonSerializer.Serialize(r.Wait, BridgeJson.Options),
            r.Script, r.CdpMethod, CdpParams = r.CdpParams?.GetRawText(), r.ExpectedDocumentGeneration
        };
        return Ids.Sha256Hex(JsonSerializer.Serialize(canonical));
    }
}

public sealed class RingBuffer<T>(int capacity)
{
    private readonly T[] _items = new T[capacity];
    private readonly object _gate = new();
    private int _start, _count;

    public int Capacity => capacity;

    public void Add(T item)
    {
        lock (_gate)
        {
            var idx = (_start + _count) % capacity;
            _items[idx] = item;
            if (_count < capacity) _count++; else _start = (_start + 1) % capacity;
        }
    }

    public IReadOnlyList<T> Snapshot(int max = int.MaxValue)
    {
        lock (_gate)
        {
            var n = Math.Min(max, _count);
            var list = new List<T>(n);
            for (var i = _count - n; i < _count; i++) list.Add(_items[(_start + i) % capacity]);
            return list;
        }
    }

    public void Clear() { lock (_gate) { _start = 0; _count = 0; Array.Clear(_items); } }
}

public static class BridgePaths
{
    /// <summary>Marker file next to the executables that switches on portable mode (data kept in a "data" folder beside them).</summary>
    public const string PortableMarkerFile = Bridge.Shared.DataRootResolver.PortableMarkerFile;

    /// <summary>Folder a portable build may ship a Fixed Version WebView2 runtime in.</summary>
    public const string BundledWebView2Folder = "webview2";

    /// <summary>
    /// Root for all per-user data: AIBB_DATA_DIR, else &lt;app folder&gt;\data in portable mode, else %LOCALAPPDATA%\AiBrowserBridge.
    /// Shared with bridge.exe (src/Shared/DataRootResolver.cs) so a CLI in the same folder finds its app.
    /// </summary>
    public static string DataRoot => Bridge.Shared.DataRootResolver.Current;

    public static bool IsPortable => string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AIBB_DATA_DIR")) && IsPortableFolder(AppContext.BaseDirectory);

    public static bool IsPortableFolder(string appFolder) => Bridge.Shared.DataRootResolver.IsPortableFolder(appFolder);

    public static string ResolveDataRoot(string? dataDirVariable, string appFolder) => Bridge.Shared.DataRootResolver.Resolve(dataDirVariable, appFolder);

    /// <summary>A Fixed Version WebView2 runtime shipped beside the app (portable builds), or null to use the installed Evergreen runtime.</summary>
    public static string? BundledWebView2Runtime
    {
        get
        {
            var folder = Path.Combine(AppContext.BaseDirectory, BundledWebView2Folder);
            return File.Exists(Path.Combine(folder, "msedgewebview2.exe")) ? folder : null;
        }
    }

    public static string DiscoveryFile => Path.Combine(DataRoot, "bridge.discovery.json");
    public static string ProfilesRoot => Path.Combine(DataRoot, "profiles");
    public static string KnowledgeDb => Path.Combine(DataRoot, "bridge.db");
    public static string AuditDb => Path.Combine(DataRoot, "audit.db");
    public static string Logs => Path.Combine(DataRoot, "logs");
    /// <summary>Folder holding settings.json and the optional org-restrictions.json.</summary>
    public static string Settings => Path.Combine(DataRoot, "settings");
    public static string Secrets => Path.Combine(DataRoot, "secrets");
    /// <summary>Session reports written from the Activity tab.</summary>
    public static string Reports => Path.Combine(DataRoot, "reports");
    /// <summary>A folder files can always be uploaded from (besides Documents, Desktop and Downloads).</summary>
    public static string Uploads => Path.Combine(DataRoot, "uploads");
}

public sealed record DiscoveryInfo(int Port, int ProcessId, string Version, DateTimeOffset StartedUtc, string BaseUrl);

/// <summary>Version, build number and commit of an entry assembly (stamped by Directory.Build.targets and the SDK).</summary>
public sealed record BuildInfo(string Version, string BuildNumber, string? Commit, bool LocalChanges, DateTime? BuiltUtc)
{
    public static BuildInfo Current { get; } = For(System.Reflection.Assembly.GetEntryAssembly() ?? typeof(BuildInfo).Assembly);

    public static BuildInfo For(System.Reflection.Assembly assembly)
    {
        var info = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0";
        var plus = info.IndexOf('+');
        var version = plus >= 0 ? info[..plus] : info;
        var commit = plus >= 0 ? info[(plus + 1)..] : null;
        if (commit is { Length: > 7 }) commit = commit[..7];
        var meta = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>().ToDictionary(a => a.Key, a => a.Value);
        DateTime? built = null;
        try
        {
            // Single-file builds have no assembly path; the executable's own timestamp is the build time there.
#pragma warning disable IL3000
            var file = assembly.Location is { Length: > 0 } loc ? loc : Environment.ProcessPath;
#pragma warning restore IL3000
            if (file is not null) built = File.GetLastWriteTimeUtc(file);
        }
        catch (Exception) { }
        return new BuildInfo(version, meta.GetValueOrDefault("BuildNumber") ?? "0", commit, meta.GetValueOrDefault("LocalChanges") == "true", built);
    }

    /// <summary>e.g. "1.0.0 (build 3, 07ab2d7)" or "1.0.0 (build 3, 07ab2d7 + local changes)".</summary>
    public string Display => $"{Version} (build {BuildNumber}{(Commit is null ? "" : ", " + Commit)}{(LocalChanges ? " + local changes" : "")})";
}
