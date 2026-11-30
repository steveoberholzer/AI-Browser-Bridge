using System.Text;
using Bridge.Core.Api;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Data.Sqlite;

namespace Bridge.Knowledge;

/// <summary>
/// Procedural knowledge store. Versions are immutable once written; status changes are the only
/// mutation and follow <see cref="KnowledgeTransitions"/>. Rollback creates a new version.
/// </summary>
public sealed class SqliteKnowledgeRepository(BridgeDatabase db, IClock clock) : IKnowledgeRepository
{
    public Task<IReadOnlyList<ProcedureWithVersion>> SearchAsync(KnowledgeQuery q, CancellationToken ct = default)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        var sql = new StringBuilder();
        var hasText = !string.IsNullOrWhiteSpace(q.Text);
        if (hasText)
        {
            sql.Append("""
                SELECT p.Json, v.ProcedureId, v.Version, bm25(ProcedureSearch) AS Rank
                FROM ProcedureSearch s
                JOIN ProcedureVersions v ON v.ProcedureId = s.ProcedureId AND v.Version = s.Version
                JOIN Procedures p ON p.Id = v.ProcedureId
                WHERE ProcedureSearch MATCH $q
                """);
            cmd.Parameters.AddWithValue("$q", ToFtsQuery(q.Text!));
        }
        else
        {
            sql.Append("""
                SELECT p.Json, v.ProcedureId, v.Version, 0 AS Rank
                FROM ProcedureVersions v JOIN Procedures p ON p.Id = v.ProcedureId WHERE 1=1
                """);
        }
        if (!q.IncludeNonApproved) sql.Append(" AND v.Status = 'Approved'");
        if (!string.IsNullOrWhiteSpace(q.Application)) { sql.Append(" AND lower(p.Application) = lower($app)"); cmd.Parameters.AddWithValue("$app", q.Application); }
        // Customer scope: generic knowledge always applies; customer knowledge only for the matching customer.
        if (q.Customer is not null) { sql.Append(" AND (p.Scope = 'generic' OR lower(IFNULL(p.Customer,'')) = lower($cust))"); cmd.Parameters.AddWithValue("$cust", q.Customer); }
        else sql.Append(" AND p.Scope = 'generic'");
        if (q.Environment is not null) { sql.Append(" AND (p.Environment IS NULL OR p.Environment = $env)"); cmd.Parameters.AddWithValue("$env", q.Environment.ToString()); }
        for (var i = 0; i < q.Tags.Count; i++) { sql.Append($" AND p.Tags LIKE $tag{i}"); cmd.Parameters.AddWithValue($"$tag{i}", $"%|{q.Tags[i].ToLowerInvariant()}|%"); }
        sql.Append(hasText ? " ORDER BY Rank" : " ORDER BY p.Title");
        sql.Append(" LIMIT $limit");
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(q.Limit, 1, 100) * 4);
        cmd.CommandText = sql.ToString();

        var hits = new List<(Procedure P, string Id, int V)>();
        using (var r = cmd.ExecuteReader())
            while (r.Read()) hits.Add((BridgeJson.Deserialize<Procedure>(r.GetString(0))!, r.GetString(1), r.GetInt32(2)));

        // One result per procedure: highest matching version.
        var results = new List<ProcedureWithVersion>();
        foreach (var g in hits.GroupBy(h => h.Id))
        {
            var best = g.OrderByDescending(h => h.V).First();
            var v = ReadVersion(c, best.Id, best.V);
            if (v is not null) results.Add(new ProcedureWithVersion(best.P, v));
            if (results.Count >= q.Limit) break;
        }
        return Task.FromResult<IReadOnlyList<ProcedureWithVersion>>(results);
    }

    /// <summary>Turns free text into a safe FTS5 query (prefix terms OR-ed); user syntax is never passed through.</summary>
    public static string ToFtsQuery(string text)
    {
        var terms = text.Split([' ', '\t', '\n', ',', '.', ';', ':', '-', '_', '/', '"', '\'', '(', ')', '*', '?'], StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new string(t.Where(char.IsLetterOrDigit).ToArray())).Where(t => t.Length > 1).Distinct().Take(12).ToList();
        return terms.Count == 0 ? "\"\"" : string.Join(" OR ", terms.Select(t => $"\"{t}\"*"));
    }

    public Task<Procedure?> GetProcedureAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(db.QueryJson("SELECT Json FROM Procedures WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<Procedure>(j)).FirstOrDefault());

    public Task<ProcedureVersion?> GetVersionAsync(string id, int? version, bool approvedOnly, CancellationToken ct = default)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = version is not null
            ? "SELECT Version FROM ProcedureVersions WHERE ProcedureId=$id AND Version=$v" + (approvedOnly ? " AND Status='Approved'" : "")
            : "SELECT Version FROM ProcedureVersions WHERE ProcedureId=$id" + (approvedOnly ? " AND Status='Approved'" : "") + " ORDER BY Version DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        if (version is not null) cmd.Parameters.AddWithValue("$v", version);
        var v = cmd.ExecuteScalar();
        return Task.FromResult(v is null ? null : ReadVersion(c, id, (int)(long)v));
    }

    public Task<IReadOnlyList<ProcedureVersion>> GetVersionsAsync(string id, CancellationToken ct = default)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Version FROM ProcedureVersions WHERE ProcedureId=$id ORDER BY Version";
        cmd.Parameters.AddWithValue("$id", id);
        var versions = new List<int>();
        using (var r = cmd.ExecuteReader()) while (r.Read()) versions.Add(r.GetInt32(0));
        return Task.FromResult<IReadOnlyList<ProcedureVersion>>(versions.Select(v => ReadVersion(c, id, v)!).ToList());
    }

    public Task<IReadOnlyList<Procedure>> ListProceduresAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Procedure>>(db.QueryJson("SELECT Json FROM Procedures ORDER BY Title").Select(j => BridgeJson.Deserialize<Procedure>(j)!).ToList());

    /// <summary>The stored markdown includes the status line, so it is re-rendered whenever any version's status changes.</summary>
    private static void RerenderMarkdown(SqliteConnection c, SqliteTransaction tx, string id)
    {
        var procJson = Exec<string?>(c, tx, "SELECT Json FROM Procedures WHERE Id=$id", ("$id", id));
        if (procJson is null) return;
        var procedure = BridgeJson.Deserialize<Procedure>(procJson)!;
        var rows = new List<(long Version, string Status, string ContentJson, string Markdown)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Version, Status, ContentJson, Markdown FROM ProcedureVersions WHERE ProcedureId=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)));
        }
        foreach (var row in rows)
        {
            var md = MarkdownRenderer.Render(procedure, BridgeJson.Deserialize<ProcedureContent>(row.ContentJson)!, (int)row.Version, Enum.Parse<KnowledgeStatus>(row.Status));
            if (md != row.Markdown)
                Exec<object>(c, tx, "UPDATE ProcedureVersions SET Markdown=$md WHERE ProcedureId=$id AND Version=$v", ("$md", md), ("$id", id), ("$v", row.Version));
        }
    }

    private static ProcedureVersion? ReadVersion(SqliteConnection c, string id, int version)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM ProcedureVersions WHERE ProcedureId=$id AND Version=$v";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$v", version);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        string? S(string n) => r[n] is DBNull ? null : (string)r[n];
        return new ProcedureVersion
        {
            ProcedureId = id, Version = version, Status = Enum.Parse<KnowledgeStatus>(S("Status")!),
            Content = BridgeJson.Deserialize<ProcedureContent>(S("ContentJson")!)!, Markdown = S("Markdown")!, Provenance = S("Provenance")!,
            CreatedBy = S("CreatedBy")!, CreatedUtc = DateTimeOffset.Parse(S("CreatedUtc")!), ReviewedBy = S("ReviewedBy"),
            ReviewedUtc = S("ReviewedUtc") is { } ru ? DateTimeOffset.Parse(ru) : null,
            ParentVersion = r["ParentVersion"] is DBNull ? null : (int)(long)r["ParentVersion"], ContentHash = S("ContentHash")!,
            Untrusted = (long)r["Untrusted"] != 0,
        };
    }

    public Task<ProcedureVersion> AddVersionAsync(Procedure procedure, ProcedureContent content, string provenance, string createdBy,
        KnowledgeStatus status, bool untrusted, CancellationToken ct = default)
    {
        if (status is not (KnowledgeStatus.Draft or KnowledgeStatus.Review))
            throw new BridgeException(ErrorCodes.InvalidRequest, "New versions must start as draft or review; approval is a separate operator step.");
        ValidateId(procedure.Id);
        content = KnowledgeSanitiser.Sanitise(content);
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var existing = Exec<string?>(c, tx, "SELECT Json FROM Procedures WHERE Id=$id", ("$id", procedure.Id));
        var p = existing is null ? procedure with { CreatedUtc = clock.UtcNow } : BridgeJson.Deserialize<Procedure>(existing)!;
        if (existing is null)
        {
            Exec<object>(c, tx, "INSERT INTO Procedures(Id, Title, Application, Scope, Customer, Environment, Tags, Json, CreatedUtc) VALUES ($id,$t,$a,$s,$c,$e,$tags,$j,$cu)",
                ("$id", p.Id), ("$t", p.Title), ("$a", p.Application), ("$s", p.Scope), ("$c", p.Customer), ("$e", p.Environment?.ToString()),
                ("$tags", "|" + string.Join("|", p.Tags.Select(t => t.ToLowerInvariant())) + "|"), ("$j", BridgeJson.Serialize(p)), ("$cu", p.CreatedUtc.ToString("O")));
        }
        var max = Exec<long?>(c, tx, "SELECT MAX(Version) FROM ProcedureVersions WHERE ProcedureId=$id", ("$id", p.Id)) ?? 0;
        var version = new ProcedureVersion
        {
            ProcedureId = p.Id, Version = (int)max + 1, Status = status, Content = content, Markdown = MarkdownRenderer.Render(p, content, (int)max + 1, status),
            Provenance = provenance, CreatedBy = createdBy, CreatedUtc = clock.UtcNow, ParentVersion = max > 0 ? (int)max : null,
            ContentHash = Ids.Sha256Hex(BridgeJson.Serialize(content)), Untrusted = untrusted,
        };
        Exec<object>(c, tx, """
            INSERT INTO ProcedureVersions(ProcedureId, Version, Status, ContentJson, Markdown, Provenance, CreatedBy, CreatedUtc, ParentVersion, ContentHash, Untrusted)
            VALUES ($id,$v,$s,$cj,$md,$pr,$cb,$cu,$pv,$h,$u)
            """, ("$id", p.Id), ("$v", version.Version), ("$s", status.ToString()), ("$cj", BridgeJson.Serialize(content)), ("$md", version.Markdown),
            ("$pr", provenance), ("$cb", createdBy), ("$cu", version.CreatedUtc.ToString("O")), ("$pv", version.ParentVersion), ("$h", version.ContentHash),
            ("$u", untrusted ? 1 : 0));
        Exec<object>(c, tx, "INSERT INTO ProcedureSearch(ProcedureId, Version, Title, Application, Tags, Body) VALUES ($id,$v,$t,$a,$tags,$b)",
            ("$id", p.Id), ("$v", version.Version), ("$t", p.Title), ("$a", p.Application), ("$tags", string.Join(" ", p.Tags)), ("$b", SearchBody(content)));
        tx.Commit();
        return Task.FromResult(version);
    }

    private static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 120 || !id.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_'))
            throw new BridgeException(ErrorCodes.InvalidRequest, "Procedure id must be 1-120 chars of letters, digits, '.', '-' or '_'.");
    }

    private static string SearchBody(ProcedureContent c) =>
        string.Join(" ", new[] { c.Purpose, c.Success }.Concat(c.Preconditions).Concat(c.Steps.Select(s => s.Intent + " " + s.Verify))
            .Concat(c.Exceptions.Select(e => e.Condition + " " + e.Action)).Concat(c.BusinessRules).Concat(c.Inputs.Select(i => i.Name)));

    public Task<ProcedureVersion> TransitionAsync(string id, int version, KnowledgeStatus newStatus, string reviewer, CancellationToken ct = default)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var current = Exec<string?>(c, tx, "SELECT Status FROM ProcedureVersions WHERE ProcedureId=$id AND Version=$v", ("$id", id), ("$v", version))
                      ?? throw new BridgeException(ErrorCodes.NotFound, $"Procedure {id} v{version} not found.", 404);
        var from = Enum.Parse<KnowledgeStatus>(current);
        if (!KnowledgeTransitions.IsAllowed(from, newStatus))
            throw new BridgeException(ErrorCodes.Conflict, $"Cannot move knowledge from {from} to {newStatus}.", 409);
        if (newStatus == KnowledgeStatus.Approved)
        {
            // Only one approved version at a time: the previous approved version becomes deprecated.
            Exec<object>(c, tx, "UPDATE ProcedureVersions SET Status='Deprecated' WHERE ProcedureId=$id AND Status='Approved' AND Version<>$v", ("$id", id), ("$v", version));
            Exec<object>(c, tx, "UPDATE ProcedureVersions SET Untrusted=0 WHERE ProcedureId=$id AND Version=$v", ("$id", id), ("$v", version));
        }
        Exec<object>(c, tx, "UPDATE ProcedureVersions SET Status=$s, ReviewedBy=$r, ReviewedUtc=$t WHERE ProcedureId=$id AND Version=$v",
            ("$s", newStatus.ToString()), ("$r", reviewer), ("$t", clock.UtcNow.ToString("O")), ("$id", id), ("$v", version));
        RerenderMarkdown(c, tx, id);
        tx.Commit();
        return Task.FromResult(ReadVersion(c, id, version)!);
    }

    public async Task<ProcedureVersion> RollbackAsync(string id, int toVersion, string reviewer, CancellationToken ct = default)
    {
        var target = await GetVersionAsync(id, toVersion, false, ct).ConfigureAwait(false)
                     ?? throw new BridgeException(ErrorCodes.NotFound, $"Procedure {id} v{toVersion} not found.", 404);
        var p = (await GetProcedureAsync(id, ct).ConfigureAwait(false))!;
        var created = await AddVersionAsync(p, target.Content, $"rollback:v{toVersion}", reviewer, KnowledgeStatus.Review, false, ct).ConfigureAwait(false);
        return await TransitionAsync(id, created.Version, KnowledgeStatus.Approved, reviewer, ct).ConfigureAwait(false);
    }

    public Task<KnowledgeProposal> AddProposalAsync(KnowledgeProposal proposal, CancellationToken ct = default)
    {
        ValidateId(proposal.ProcedureId);
        var p = proposal with { Content = KnowledgeSanitiser.Sanitise(proposal.Content), Rationale = Redactor.RedactText(proposal.Rationale) };
        db.Execute("INSERT INTO KnowledgeProposals(Id, AgentId, ProcedureId, State, Json, CreatedUtc) VALUES ($id,$a,$p,$s,$j,$c)",
            ("$id", p.Id), ("$a", p.AgentId), ("$p", p.ProcedureId), ("$s", p.State.ToString()), ("$j", BridgeJson.Serialize(p)), ("$c", p.CreatedUtc.ToString("O")));
        return Task.FromResult(p);
    }

    public Task<KnowledgeProposal?> GetProposalAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(db.QueryJson("SELECT Json FROM KnowledgeProposals WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<KnowledgeProposal>(j)).FirstOrDefault());

    public Task<IReadOnlyList<KnowledgeProposal>> ListProposalsAsync(ProposalState? state, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<KnowledgeProposal>>((state is null
                ? db.QueryJson("SELECT Json FROM KnowledgeProposals ORDER BY CreatedUtc DESC")
                : db.QueryJson("SELECT Json FROM KnowledgeProposals WHERE State=$s ORDER BY CreatedUtc DESC", ("$s", state.ToString())))
            .Select(j => BridgeJson.Deserialize<KnowledgeProposal>(j)!).ToList());

    public Task UpdateProposalAsync(KnowledgeProposal p, CancellationToken ct = default)
    {
        db.Execute("UPDATE KnowledgeProposals SET State=$s, Json=$j WHERE Id=$id", ("$s", p.State.ToString()), ("$j", BridgeJson.Serialize(p)), ("$id", p.Id));
        return Task.CompletedTask;
    }

    private static T? Exec<T>(SqliteConnection c, SqliteTransaction tx, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        if (typeof(T) == typeof(object)) { cmd.ExecuteNonQuery(); return default; }
        var result = cmd.ExecuteScalar();
        if (result is null or DBNull) return default;
        var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(result, target);
    }
}

public static class KnowledgeTransitions
{
    private static readonly Dictionary<KnowledgeStatus, KnowledgeStatus[]> Allowed = new()
    {
        [KnowledgeStatus.Draft] = [KnowledgeStatus.Review, KnowledgeStatus.Rejected, KnowledgeStatus.Approved],
        [KnowledgeStatus.Review] = [KnowledgeStatus.Approved, KnowledgeStatus.Rejected, KnowledgeStatus.Draft],
        [KnowledgeStatus.Approved] = [KnowledgeStatus.Deprecated],
        [KnowledgeStatus.Deprecated] = [],
        [KnowledgeStatus.Rejected] = [],
    };

    public static bool IsAllowed(KnowledgeStatus from, KnowledgeStatus to) => Allowed[from].Contains(to);
}

/// <summary>Redacts secrets from knowledge content before it is persisted.</summary>
public static class KnowledgeSanitiser
{
    public static ProcedureContent Sanitise(ProcedureContent c)
    {
        static string R(string? s) => Redactor.RedactText(s) ?? "";
        return c with
        {
            Purpose = R(c.Purpose), Success = R(c.Success),
            Preconditions = c.Preconditions.Select(R).ToList(),
            BusinessRules = c.BusinessRules.Select(R).ToList(),
            KnownLimitations = c.KnownLimitations.Select(R).ToList(),
            Evidence = c.Evidence.Select(e => Redactor.RedactUrl(e) ?? "").ToList(),
            Steps = c.Steps.Select(s => s with { Intent = R(s.Intent), Verify = Redactor.RedactText(s.Verify), Notes = Redactor.RedactText(s.Notes) }).ToList(),
            Exceptions = c.Exceptions.Select(e => e with { Condition = R(e.Condition), Action = R(e.Action) }).ToList(),
        };
    }
}
