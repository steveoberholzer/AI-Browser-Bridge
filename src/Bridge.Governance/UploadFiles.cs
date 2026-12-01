using System.Security.Cryptography;
using Bridge.Core.Api;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Governance;

/// <summary>
/// Checks the local files an agent asks to upload. Files must sit under an allowed folder (by default Documents,
/// Desktop, Downloads and the bridge's own uploads folder), never in a hidden or dot folder, never a link, and within
/// size limits. Each file is fingerprinted (size and SHA-256) when the action is proposed; <see cref="Verify"/> refuses
/// the upload if a file changed after the operator approved it.
/// </summary>
public static class UploadFiles
{
    public const int MaxFiles = 10;
    public const long MaxBytesPerFile = 50L * 1024 * 1024;

    public static IReadOnlyList<string> DefaultRoots() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        BridgePaths.Uploads,
    ];

    public static IReadOnlyList<UploadFile> Inspect(IReadOnlyList<string>? files, IReadOnlyList<string> roots)
    {
        if (files is null || files.Count == 0) throw Invalid("'files' needs at least one file path.");
        if (files.Count > MaxFiles) throw Invalid($"At most {MaxFiles} files per upload.");
        var allowed = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => Path.TrimEndingDirectorySeparator(Path.GetFullPath(r)) + Path.DirectorySeparatorChar).ToList();
        var result = new List<UploadFile>();
        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f) || !Path.IsPathFullyQualified(f) || f.StartsWith(@"\\", StringComparison.Ordinal))
                throw Invalid($"'{f}' must be a full local path such as C:\\Users\\you\\Documents\\report.pdf (network paths aren't allowed).");
            var full = Path.GetFullPath(f);
            var root = allowed.FirstOrDefault(r => full.StartsWith(r, StringComparison.OrdinalIgnoreCase));
            if (root is null)
                throw new BridgeException(ErrorCodes.OutOfScope,
                    $"'{full}' is outside the folders files can be uploaded from: {string.Join(", ", allowed.Select(a => a.TrimEnd(Path.DirectorySeparatorChar)))}. " +
                    "Ask the operator to put the file in one of them.", 403);
            var parts = full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => p.StartsWith('.')))
                throw new BridgeException(ErrorCodes.OutOfScope, $"'{full}' is in a hidden (dot) folder or is a dot file; it can't be uploaded.", 403);
            var dir = root.TrimEnd(Path.DirectorySeparatorChar);
            foreach (var p in parts[..^1])
            {
                dir = Path.Combine(dir, p);
                var di = new DirectoryInfo(dir);
                if (di.Exists && (di.LinkTarget is not null || di.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                    throw new BridgeException(ErrorCodes.OutOfScope, $"'{full}' goes through a link or junction ({dir}); it can't be uploaded.", 403);
            }
            var info = new FileInfo(full);
            if (!info.Exists) throw new BridgeException(ErrorCodes.NotFound, $"File not found: {full}", 404);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new BridgeException(ErrorCodes.OutOfScope, $"'{full}' is a link; upload the real file instead.", 403);
            if (info.Attributes.HasFlag(FileAttributes.Hidden) || info.Attributes.HasFlag(FileAttributes.System))
                throw new BridgeException(ErrorCodes.OutOfScope, $"'{full}' is a hidden or system file; it can't be uploaded.", 403);
            if (info.Length > MaxBytesPerFile)
                throw Invalid($"'{info.Name}' is {Size(info.Length)}; the limit is {Size(MaxBytesPerFile)} per file.");
            result.Add(new UploadFile { Path = full, Name = info.Name, Size = info.Length, Sha256 = Hash(full) });
        }
        if (result.Select(r => r.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count) throw Invalid("The same file is listed twice.");
        return result;
    }

    /// <summary>Null when every file is unchanged since it was inspected; otherwise why the upload must not run.</summary>
    public static string? Verify(IReadOnlyList<UploadFile> manifest)
    {
        foreach (var f in manifest)
        {
            var info = new FileInfo(f.Path);
            if (!info.Exists) return $"{f.Name} no longer exists.";
            if (info.Length != f.Size || Hash(f.Path) != f.Sha256) return $"{f.Name} changed after it was proposed; nothing was uploaded. Propose the upload again.";
        }
        return null;
    }

    public static string Describe(IReadOnlyList<UploadFile> manifest) =>
        string.Join("; ", manifest.GroupBy(f => Path.GetDirectoryName(f.Path)).Select(g =>
            $"{string.Join(", ", g.Select(f => $"{f.Name} ({Size(f.Size)})"))} from {g.Key}"));

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} bytes",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };

    private static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }

    private static BridgeException Invalid(string message) => new(ErrorCodes.InvalidRequest, message, 400);
}
