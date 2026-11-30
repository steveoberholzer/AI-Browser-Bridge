using System.Text;
using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;
using Microsoft.Data.Sqlite;

namespace Bridge.Audit;

/// <summary>
/// Append-only audit log in its own SQLite file (separate retention from transient data).
/// Events are redacted before persistence and hash-chained. The chain is tamper-evident,
/// not tamper-proof against a local administrator.
/// </summary>
public sealed class SqliteAuditWriter : IAuditWriter, IDisposable
{
    private readonly string _connectionString;
    private readonly IClock _clock;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private string? _lastHash;
    private long _lastSequence;

    public SqliteAuditWriter(string dbPath, IClock clock)
    {
        _clock = clock;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS AuditEvents (
              Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
              Id TEXT NOT NULL UNIQUE,
              TimestampUtc TEXT NOT NULL,
              CorrelationId TEXT NOT NULL,
              Category TEXT NOT NULL,
              EventType TEXT NOT NULL,
              AgentId TEXT, AgentName TEXT, OperatorIdentity TEXT, ProfileId TEXT,
              ActionId TEXT, ActionType TEXT, Target TEXT, PolicyResult TEXT, ApprovalRef TEXT,
              Before TEXT, After TEXT, Result TEXT, Error TEXT, Details TEXT,
              PreviousHash TEXT, Hash TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_Audit_Action ON AuditEvents(ActionId);
            CREATE INDEX IF NOT EXISTS IX_Audit_Time ON AuditEvents(TimestampUtc);
            CREATE TRIGGER IF NOT EXISTS TR_Audit_NoUpdate BEFORE UPDATE ON AuditEvents
              BEGIN SELECT RAISE(ABORT, 'audit log is append-only'); END;
            CREATE TRIGGER IF NOT EXISTS TR_Audit_NoDelete BEFORE DELETE ON AuditEvents
              BEGIN SELECT RAISE(ABORT, 'audit log is append-only'); END;
            """);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Sequence, Hash FROM AuditEvents ORDER BY Sequence DESC LIMIT 1";
        using var r = cmd.ExecuteReader();
        if (r.Read()) { _lastSequence = r.GetInt64(0); _lastHash = r.GetString(1); }
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static AuditEvent Redact(AuditEvent e) => e with
    {
        Target = Redactor.RedactText(e.Target),
        Before = Redactor.RedactText(Redactor.Truncate(e.Before, 2000)),
        After = Redactor.RedactText(Redactor.Truncate(e.After, 2000)),
        Result = Redactor.RedactText(Redactor.Truncate(e.Result, 2000)),
        Error = Redactor.RedactText(Redactor.Truncate(e.Error, 2000)),
        Details = Redactor.RedactText(Redactor.Truncate(e.Details, 4000)),
    };

    private static string ComputeHash(AuditEvent e, string? previous)
    {
        var sb = new StringBuilder();
        foreach (var v in new object?[] { previous, e.Id, e.TimestampUtc.ToString("O"), e.CorrelationId, e.Category, e.EventType,
                     e.AgentId, e.AgentName, e.OperatorIdentity, e.ProfileId, e.ActionId, e.ActionType, e.Target, e.PolicyResult,
                     e.ApprovalRef, e.Before, e.After, e.Result, e.Error, e.Details })
            sb.Append(v).Append('\u001f');
        return Ids.Sha256Hex(sb.ToString());
    }

    public async Task<AuditEvent> WriteAsync(AuditEvent evt, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var e = Redact(evt) with { TimestampUtc = evt.TimestampUtc == default ? _clock.UtcNow : evt.TimestampUtc, PreviousHash = _lastHash };
            var hash = ComputeHash(e, _lastHash);
            e = e with { Hash = hash };
            try
            {
                await using var c = Open();
                await using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    INSERT INTO AuditEvents (Id, TimestampUtc, CorrelationId, Category, EventType, AgentId, AgentName, OperatorIdentity,
                      ProfileId, ActionId, ActionType, Target, PolicyResult, ApprovalRef, Before, After, Result, Error, Details, PreviousHash, Hash)
                    VALUES ($id,$ts,$corr,$cat,$type,$agent,$agentName,$op,$profile,$action,$atype,$target,$policy,$approval,$before,$after,$result,$error,$details,$prev,$hash);
                    SELECT last_insert_rowid();
                    """;
                void P(string n, object? v) => cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
                P("$id", e.Id); P("$ts", e.TimestampUtc.ToString("O")); P("$corr", e.CorrelationId); P("$cat", e.Category);
                P("$type", e.EventType); P("$agent", e.AgentId); P("$agentName", e.AgentName); P("$op", e.OperatorIdentity);
                P("$profile", e.ProfileId); P("$action", e.ActionId); P("$atype", e.ActionType); P("$target", e.Target);
                P("$policy", e.PolicyResult); P("$approval", e.ApprovalRef); P("$before", e.Before); P("$after", e.After);
                P("$result", e.Result); P("$error", e.Error); P("$details", e.Details); P("$prev", e.PreviousHash); P("$hash", hash);
                var seq = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
                _lastHash = hash;
                _lastSequence = seq;
                return e with { Sequence = seq };
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new AuditUnavailableException("Audit persistence failed: " + ex.Message, ex);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<AuditEvent>> ReadAsync(long afterSequence, int max, CancellationToken ct = default)
    {
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM AuditEvents WHERE Sequence > $after ORDER BY Sequence LIMIT $max";
        cmd.Parameters.AddWithValue("$after", afterSequence);
        cmd.Parameters.AddWithValue("$max", max);
        var list = new List<AuditEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(Map(r));
        return list;
    }

    public async Task<IReadOnlyList<AuditEvent>> ReadLatestAsync(int max, CancellationToken ct = default)
    {
        await using var c = Open();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM (SELECT * FROM AuditEvents ORDER BY Sequence DESC LIMIT $max) ORDER BY Sequence";
        cmd.Parameters.AddWithValue("$max", max);
        var list = new List<AuditEvent>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(Map(r));
        return list;
    }

    private static AuditEvent Map(SqliteDataReader r)
    {
        string? S(string n) => r[n] is DBNull ? null : (string)r[n];
        return new AuditEvent
        {
            Sequence = (long)r["Sequence"], Id = S("Id")!, TimestampUtc = DateTimeOffset.Parse(S("TimestampUtc")!),
            CorrelationId = S("CorrelationId")!, Category = S("Category")!, EventType = S("EventType")!, AgentId = S("AgentId"),
            AgentName = S("AgentName"), OperatorIdentity = S("OperatorIdentity"), ProfileId = S("ProfileId"), ActionId = S("ActionId"),
            ActionType = S("ActionType"), Target = S("Target"), PolicyResult = S("PolicyResult"), ApprovalRef = S("ApprovalRef"),
            Before = S("Before"), After = S("After"), Result = S("Result"), Error = S("Error"), Details = S("Details"),
            PreviousHash = S("PreviousHash"), Hash = S("Hash"),
        };
    }

    public async Task<(bool Valid, long CheckedCount, string? Problem)> VerifyChainAsync(CancellationToken ct = default)
    {
        string? prev = null;
        long count = 0, after = 0;
        while (true)
        {
            var batch = await ReadAsync(after, 1000, ct).ConfigureAwait(false);
            if (batch.Count == 0) break;
            foreach (var e in batch)
            {
                if (e.PreviousHash != prev) return (false, count, $"Sequence {e.Sequence}: previous hash mismatch");
                var expected = ComputeHash(e, prev);
                if (expected != e.Hash) return (false, count, $"Sequence {e.Sequence}: content hash mismatch");
                prev = e.Hash;
                count++;
                after = e.Sequence;
            }
        }
        return (true, count, null);
    }

    /// <summary>Redacted JSON Lines export.</summary>
    public async Task ExportJsonlAsync(string path, CancellationToken ct = default)
    {
        await using var w = new StreamWriter(path, false, new UTF8Encoding(false));
        long after = 0;
        while (true)
        {
            var batch = await ReadAsync(after, 1000, ct).ConfigureAwait(false);
            if (batch.Count == 0) break;
            foreach (var e in batch) { await w.WriteLineAsync(BridgeJson.Serialize(e)).ConfigureAwait(false); after = e.Sequence; }
        }
    }

    /// <summary>Human-readable change report: everything that could have changed something.</summary>
    public async Task ExportChangeReportAsync(string path, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AI Browser Bridge - change report").AppendLine();
        sb.AppendLine($"Generated {_clock.UtcNow:u}. Values are redacted. The hash chain is tamper-evident, not tamper-proof.").AppendLine();
        sb.AppendLine("| Time (UTC) | Category | Event | Agent | Action | Target | Policy | Result |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        long after = 0;
        while (true)
        {
            var batch = await ReadAsync(after, 1000, ct).ConfigureAwait(false);
            if (batch.Count == 0) break;
            foreach (var e in batch)
            {
                after = e.Sequence;
                static string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ");
                sb.AppendLine($"| {e.TimestampUtc:u} | {Cell(e.Category)} | {Cell(e.EventType)} | {Cell(e.AgentName)} | {Cell(e.ActionType)} | {Cell(Redactor.Truncate(e.Target, 80))} | {Cell(e.PolicyResult)} | {Cell(Redactor.Truncate(e.Result ?? e.Error, 80))} |");
            }
        }
        await File.WriteAllTextAsync(path, sb.ToString(), ct).ConfigureAwait(false);
    }

    public void Dispose() => _writeLock.Dispose();
}

