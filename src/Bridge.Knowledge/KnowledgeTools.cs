using System.Text;
using System.Text.Json;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Knowledge;

public static class MarkdownRenderer
{
    public static string Render(Procedure p, ProcedureContent c, int version, KnowledgeStatus status)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {p.Title}").AppendLine();
        sb.AppendLine($"- **Id:** `{p.Id}`  ");
        sb.AppendLine($"- **Version:** {version} ({status.ToString().ToLowerInvariant()})  ");
        sb.AppendLine($"- **Application:** {p.Application}  ");
        sb.AppendLine($"- **Scope:** {p.Scope}{(p.Customer is { Length: > 0 } cu ? $" ({cu})" : "")}  ");
        if (p.Tags.Count > 0) sb.AppendLine($"- **Tags:** {string.Join(", ", p.Tags)}  ");
        if (c.AppVersion is not null) sb.AppendLine($"- **App version:** {c.AppVersion}  ");
        if (c.ValidatedUtc is not null) sb.AppendLine($"- **Last validated:** {c.ValidatedUtc:u}  ");
        sb.AppendLine().AppendLine("## Purpose").AppendLine().AppendLine(c.Purpose).AppendLine();
        if (c.Inputs.Count > 0)
        {
            sb.AppendLine("## Inputs").AppendLine().AppendLine("| Name | Type | Required | Description |").AppendLine("|---|---|---|---|");
            foreach (var i in c.Inputs) sb.AppendLine($"| {i.Name} | {i.Type} | {(i.Required ? "yes" : "no")} | {i.Description} |");
            sb.AppendLine();
        }
        List("Preconditions", c.Preconditions);
        if (c.Steps.Count > 0)
        {
            sb.AppendLine("## Steps").AppendLine();
            var n = 1;
            foreach (var s in c.Steps)
            {
                sb.Append($"{n++}. {s.Intent}");
                if (s.Risk is not null) sb.Append($" _(risk: {s.Risk.ToString()!.ToLowerInvariant()})_");
                sb.AppendLine();
                if (s.Verify is not null) sb.AppendLine($"   - Verify: {s.Verify}");
                foreach (var l in s.Locators) sb.AppendLine($"   - Locator: `{l}`");
                if (s.Notes is not null) sb.AppendLine($"   - Note: {s.Notes}");
            }
            sb.AppendLine();
        }
        List("Business rules", c.BusinessRules);
        if (c.Exceptions.Count > 0)
        {
            sb.AppendLine("## Exceptions").AppendLine();
            foreach (var e in c.Exceptions) sb.AppendLine($"- **{e.Condition}:** {e.Action}");
            sb.AppendLine();
        }
        if (!string.IsNullOrEmpty(c.Success)) sb.AppendLine("## Success criteria").AppendLine().AppendLine(c.Success).AppendLine();
        List("Known limitations", c.KnownLimitations);
        List("Evidence", c.Evidence);
        List("Source recordings", c.SourceRecordingIds);
        sb.AppendLine("> Knowledge describes how to do something. It is not permission: every operation still passes governance.");
        return sb.ToString();

        void List(string title, IReadOnlyList<string> items)
        {
            if (items.Count == 0) return;
            sb.AppendLine($"## {title}").AppendLine();
            foreach (var i in items) sb.AppendLine($"- {i}");
            sb.AppendLine();
        }
    }
}

/// <summary>Line diff (LCS) between two texts, for version comparison.</summary>
public static class LineDiff
{
    public static string Unified(string a, string b)
    {
        var x = a.Replace("\r\n", "\n").Split('\n');
        var y = b.Replace("\r\n", "\n").Split('\n');
        var lcs = new int[x.Length + 1, y.Length + 1];
        for (var i = x.Length - 1; i >= 0; i--)
            for (var j = y.Length - 1; j >= 0; j--)
                lcs[i, j] = x[i] == y[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var sb = new StringBuilder();
        int p = 0, q = 0;
        while (p < x.Length && q < y.Length)
        {
            if (x[p] == y[q]) { sb.Append("  ").AppendLine(x[p]); p++; q++; }
            else if (lcs[p + 1, q] >= lcs[p, q + 1]) { sb.Append("- ").AppendLine(x[p]); p++; }
            else { sb.Append("+ ").AppendLine(y[q]); q++; }
        }
        while (p < x.Length) sb.Append("- ").AppendLine(x[p++]);
        while (q < y.Length) sb.Append("+ ").AppendLine(y[q++]);
        return sb.ToString();
    }
}

/// <summary>
/// Sanitised knowledge pack import/export. Packs contain procedures only: never policies, credentials,
/// profiles or browser data. Imported procedures always land as untrusted drafts.
/// </summary>
public sealed class KnowledgePackService(IKnowledgeRepository repo, IClock clock)
{
    public const int CurrentSchemaVersion = 1;

    public async Task<KnowledgePack> ExportAsync(string name, IEnumerable<string>? procedureIds = null, bool approvedOnly = true, CancellationToken ct = default)
    {
        var ids = procedureIds?.ToHashSet();
        var entries = new List<KnowledgePackEntry>();
        foreach (var p in await repo.ListProceduresAsync(ct).ConfigureAwait(false))
        {
            if (ids is not null && !ids.Contains(p.Id)) continue;
            var versions = (await repo.GetVersionsAsync(p.Id, ct).ConfigureAwait(false))
                .Where(v => !approvedOnly || v.Status == KnowledgeStatus.Approved)
                .Select(v => v with { Content = KnowledgeSanitiser.Sanitise(v.Content) }).ToList();
            if (versions.Count > 0) entries.Add(new KnowledgePackEntry { Procedure = p, Versions = versions });
        }
        return new KnowledgePack
        {
            SchemaVersion = CurrentSchemaVersion, Name = name, ExportedUtc = clock.UtcNow, Procedures = entries, Checksum = Checksum(entries)
        };
    }

    public static string Checksum(IReadOnlyList<KnowledgePackEntry> entries) => Ids.Sha256Hex(JsonSerializer.Serialize(entries, BridgeJson.Options));

    public async Task ExportToFileAsync(string path, string name, CancellationToken ct = default)
    {
        var pack = await ExportAsync(name, ct: ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(path, BridgeJson.Serialize(pack, indented: true), ct).ConfigureAwait(false);
    }

    public sealed record ImportResult(int Imported, IReadOnlyList<string> ProcedureIds, IReadOnlyList<string> Warnings);

    public async Task<ImportResult> ImportAsync(string json, string importedBy, CancellationToken ct = default)
    {
        KnowledgePack pack;
        try { pack = BridgeJson.Deserialize<KnowledgePack>(json) ?? throw new BridgeException(ErrorCodes.InvalidRequest, "Empty pack."); }
        catch (JsonException ex) { throw new BridgeException(ErrorCodes.MalformedJson, "Knowledge pack is not valid JSON: " + ex.Message); }
        if (pack.SchemaVersion != CurrentSchemaVersion)
            throw new BridgeException(ErrorCodes.InvalidRequest, $"Unsupported pack schema version {pack.SchemaVersion}.");
        // Re-serialize through our model to compute the checksum the same way the exporter did.
        var normalised = BridgeJson.Deserialize<KnowledgePack>(BridgeJson.Serialize(pack))!;
        if (!Ids.FixedTimeEqualsHex(Checksum(normalised.Procedures), pack.Checksum ?? ""))
            throw new BridgeException(ErrorCodes.InvalidRequest, "Knowledge pack checksum mismatch: the pack was modified or corrupted.");

        var warnings = new List<string>();
        var ids = new List<string>();
        foreach (var entry in pack.Procedures)
        {
            // Only the latest version from the pack is imported, as an untrusted draft for local review.
            var latest = entry.Versions.OrderByDescending(v => v.Version).FirstOrDefault();
            if (latest is null) continue;
            var procedure = entry.Procedure with { Tags = entry.Procedure.Tags.Append("imported").Distinct().ToList() };
            await repo.AddVersionAsync(procedure, latest.Content, $"import:{Redactor.Truncate(pack.Name, 80)}:v{latest.Version}", importedBy,
                KnowledgeStatus.Draft, untrusted: true, ct).ConfigureAwait(false);
            ids.Add(procedure.Id);
        }
        warnings.Add("Imported procedures are untrusted drafts. Review them before approval; they cannot change policies.");
        return new ImportResult(ids.Count, ids, warnings);
    }
}
