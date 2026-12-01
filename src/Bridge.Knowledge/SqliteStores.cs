using Bridge.Core.Contracts;
using Bridge.Core.Models;
using Bridge.Core.Util;

namespace Bridge.Knowledge;

public sealed class SqliteProfileStore(BridgeDatabase db) : IProfileStore
{
    public IReadOnlyList<BrowserProfile> List() =>
        db.QueryJson("SELECT Json FROM Profiles ORDER BY CreatedUtc").Select(j => BridgeJson.Deserialize<BrowserProfile>(j)!).ToList();

    public BrowserProfile? Get(string id) =>
        db.QueryJson("SELECT Json FROM Profiles WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<BrowserProfile>(j)).FirstOrDefault();

    public void Save(BrowserProfile p) =>
        db.Execute("INSERT INTO Profiles(Id, Json, CreatedUtc) VALUES ($id,$j,$c) ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json",
            ("$id", p.Id), ("$j", BridgeJson.Serialize(p)), ("$c", p.CreatedUtc.ToString("O")));

    public void Delete(string id) => db.Execute("DELETE FROM Profiles WHERE Id=$id", ("$id", id));
}

public sealed class SqliteAgentStore(BridgeDatabase db) : IAgentStore
{
    public IReadOnlyList<AgentIdentity> List() =>
        db.QueryJson("SELECT Json FROM Agents ORDER BY Name").Select(j => BridgeJson.Deserialize<AgentIdentity>(j)!).ToList();

    public AgentIdentity? Get(string id) =>
        db.QueryJson("SELECT Json FROM Agents WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<AgentIdentity>(j)).FirstOrDefault();

    public AgentIdentity? FindByTokenHash(string tokenHash) =>
        db.QueryJson("SELECT Json FROM Agents WHERE TokenHash=$h", ("$h", tokenHash)).Select(j => BridgeJson.Deserialize<AgentIdentity>(j)).FirstOrDefault();

    public void Save(AgentIdentity a) =>
        db.Execute("""
            INSERT INTO Agents(Id, Name, TokenHash, Json, RevokedUtc) VALUES ($id,$n,$h,$j,$r)
            ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, TokenHash=excluded.TokenHash, Json=excluded.Json, RevokedUtc=excluded.RevokedUtc
            """, ("$id", a.Id), ("$n", a.Name), ("$h", a.TokenHash), ("$j", BridgeJson.Serialize(a)), ("$r", a.RevokedUtc?.ToString("O")));
}

public sealed class SqliteTaskStore(BridgeDatabase db) : ITaskStore
{
    public void Save(AgentTask t) =>
        db.Execute("INSERT INTO Tasks(Id, AgentId, State, Json, CreatedUtc) VALUES ($id,$a,$s,$j,$c) ON CONFLICT(Id) DO UPDATE SET State=excluded.State, Json=excluded.Json",
            ("$id", t.Id), ("$a", t.AgentId), ("$s", t.State.ToString()), ("$j", BridgeJson.Serialize(t)), ("$c", t.CreatedUtc.ToString("O")));

    public AgentTask? Get(string id) =>
        db.QueryJson("SELECT Json FROM Tasks WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<AgentTask>(j)).FirstOrDefault();

    public IReadOnlyList<AgentTask> ListActive() =>
        db.QueryJson("SELECT Json FROM Tasks WHERE State='Active' ORDER BY CreatedUtc").Select(j => BridgeJson.Deserialize<AgentTask>(j)!).ToList();
}

public sealed class SqliteActionStore(BridgeDatabase db) : IActionStore
{
    public void Save(ActionRecord a) =>
        db.Execute("""
            INSERT INTO Actions(Id, AgentId, TaskId, IdempotencyKey, State, Json, CreatedUtc, UpdatedUtc) VALUES ($id,$a,$t,$k,$s,$j,$c,$u)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State, Json=excluded.Json, UpdatedUtc=excluded.UpdatedUtc
            """, ("$id", a.Id), ("$a", a.AgentId), ("$t", a.Request.TaskId), ("$k", a.Request.IdempotencyKey), ("$s", a.State.ToString()),
            ("$j", BridgeJson.Serialize(Sanitise(a))), ("$c", a.CreatedUtc.ToString("O")), ("$u", a.UpdatedUtc.ToString("O")));

    /// <summary>Scripts and fill values are stored as hashes / redacted text, never raw.</summary>
    private static object Sanitise(ActionRecord a)
    {
        var r = a.Request;
        var safe = r with
        {
            Script = r.Script is null ? null : "sha256:" + Ids.Sha256Hex(r.Script),
            Value = a.ResolvedTarget?.Sensitive == true ? Redactor.Mask : Redactor.RedactText(r.Value),
            Url = Redactor.RedactUrl(r.Url),
        };
        return new
        {
            a.Id, a.AgentId, a.AgentName, Request = safe, a.ActionHash, a.CorrelationId, a.ProfileId, a.Origin, a.DocumentGeneration,
            a.ResolvedTarget, a.ResolvedDestination, a.UploadManifest,
            Dialog = a.Dialog is null ? null : a.Dialog with { Message = Redactor.RedactText(a.Dialog.Message) ?? "", DefaultText = Redactor.RedactText(a.Dialog.DefaultText) }, a.Risk, a.PolicyReason, a.PolicyTrail, a.State, a.ApprovalId, a.ErrorCode, a.ErrorMessage, a.DenialReason,
            a.CreatedUtc, a.UpdatedUtc, a.ApprovalExpiresUtc,
            Result = a.Result is null ? null : new { a.Result.Success, a.Result.ErrorCode, a.Result.UrlAfter, a.Result.DocumentGenerationAfter }
        };
    }

    public (string Id, string Hash, string State)? FindIdempotent(string agentId, string key)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, json_extract(Json,'$.actionHash'), State FROM Actions WHERE AgentId=$a AND IdempotencyKey=$k";
        cmd.Parameters.AddWithValue("$a", agentId);
        cmd.Parameters.AddWithValue("$k", key);
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1), r.GetString(2)) : null;
    }

    public IReadOnlyList<string> RecentJson(int max) =>
        db.QueryJson("SELECT Json FROM Actions ORDER BY CreatedUtc DESC LIMIT $m", ("$m", max));

    public void SaveApproval(ApprovalRequest ap) =>
        db.Execute("""
            INSERT INTO Approvals(Id, ActionId, State, Json, CreatedUtc) VALUES ($id,$a,$s,$j,$c)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State, Json=excluded.Json
            """, ("$id", ap.Id), ("$a", ap.ActionId), ("$s", ap.State.ToString()), ("$j", BridgeJson.Serialize(ap)), ("$c", ap.CreatedUtc.ToString("O")));

    public void SaveLease(OverrideLease l) =>
        db.Execute("""
            INSERT INTO OverrideLeases(Id, AgentId, Json, GrantedUtc, RevokedUtc) VALUES ($id,$a,$j,$g,$r)
            ON CONFLICT(Id) DO UPDATE SET Json=excluded.Json, RevokedUtc=excluded.RevokedUtc
            """, ("$id", l.Id), ("$a", l.AgentId), ("$j", BridgeJson.Serialize(l)), ("$g", l.GrantedUtc.ToString("O")), ("$r", l.RevokedUtc?.ToString("O")));
}

public sealed class SqlitePolicyStore(BridgeDatabase db, IClock clock) : IPolicyStore
{
    public IReadOnlyList<PolicyRule> List() =>
        db.QueryJson("SELECT Json FROM Policies ORDER BY Name").Select(j => BridgeJson.Deserialize<PolicyRule>(j)!).ToList();

    public void Save(PolicyRule rule, string changedBy)
    {
        var json = BridgeJson.Serialize(rule);
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Policies(Id, Name, Enabled, Json, UpdatedUtc) VALUES ($id,$n,$e,$j,$u)
                ON CONFLICT(Id) DO UPDATE SET Name=excluded.Name, Enabled=excluded.Enabled, Json=excluded.Json, UpdatedUtc=excluded.UpdatedUtc;
                INSERT INTO PolicyVersions(PolicyId, Version, Json, ChangedBy, ChangedUtc)
                  VALUES ($id, (SELECT IFNULL(MAX(Version),0)+1 FROM PolicyVersions WHERE PolicyId=$id), $j, $by, $u);
                """;
            cmd.Parameters.AddWithValue("$id", rule.Id);
            cmd.Parameters.AddWithValue("$n", rule.Name);
            cmd.Parameters.AddWithValue("$e", rule.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$j", json);
            cmd.Parameters.AddWithValue("$u", clock.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$by", changedBy);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Delete(string id, string changedBy)
    {
        db.Execute("INSERT INTO PolicyVersions(PolicyId, Version, Json, ChangedBy, ChangedUtc) VALUES ($id, (SELECT IFNULL(MAX(Version),0)+1 FROM PolicyVersions WHERE PolicyId=$id), '{\"deleted\":true}', $by, $u)",
            ("$id", id), ("$by", changedBy), ("$u", clock.UtcNow.ToString("O")));
        db.Execute("DELETE FROM Policies WHERE Id=$id", ("$id", id));
    }
}

public sealed class SqliteMessageStore(BridgeDatabase db) : IMessageStore
{
    public void SaveMessage(OperatorMessage m) =>
        db.Execute("INSERT OR REPLACE INTO OperatorMessages(Id, ThreadId, AgentId, ActionId, Sender, Kind, Json, CreatedUtc) VALUES ($id,$t,$a,$ac,$s,$k,$j,$c)",
            ("$id", m.Id), ("$t", m.ThreadId), ("$a", m.AgentId), ("$ac", m.ActionId), ("$s", m.Sender.ToString()), ("$k", m.Kind.ToString()),
            ("$j", BridgeJson.Serialize(m)), ("$c", m.CreatedUtc.ToString("O")));

    public void SaveQuestion(OperatorQuestion q) =>
        db.Execute("INSERT INTO OperatorQuestions(Id, AgentId, State, Json, CreatedUtc) VALUES ($id,$a,$s,$j,$c) ON CONFLICT(Id) DO UPDATE SET State=excluded.State, Json=excluded.Json",
            ("$id", q.Id), ("$a", q.AgentId), ("$s", q.State.ToString()), ("$j", BridgeJson.Serialize(q)), ("$c", q.CreatedUtc.ToString("O")));

    public IReadOnlyList<OperatorMessage> RecentMessages(int max) =>
        db.QueryJson("SELECT Json FROM (SELECT Json, CreatedUtc FROM OperatorMessages ORDER BY CreatedUtc DESC LIMIT $m) ORDER BY CreatedUtc", ("$m", max))
            .Select(j => BridgeJson.Deserialize<OperatorMessage>(j)!).ToList();

    public IReadOnlyList<OperatorQuestion> OpenQuestions() =>
        db.QueryJson("SELECT Json FROM OperatorQuestions WHERE State='Open' ORDER BY CreatedUtc").Select(j => BridgeJson.Deserialize<OperatorQuestion>(j)!).ToList();
}

public sealed class SqliteRecordingStore(BridgeDatabase db) : IRecordingStore
{
    public Task SaveRecordingAsync(Recording r, CancellationToken ct = default)
    {
        db.Execute("""
            INSERT INTO Recordings(Id, ProfileId, State, AvailableToAgents, Json, StartedUtc) VALUES ($id,$p,$s,$a,$j,$t)
            ON CONFLICT(Id) DO UPDATE SET State=excluded.State, AvailableToAgents=excluded.AvailableToAgents, Json=excluded.Json
            """, ("$id", r.Id), ("$p", r.ProfileId), ("$s", r.State.ToString()), ("$a", r.AvailableToAgents ? 1 : 0),
            ("$j", BridgeJson.Serialize(r)), ("$t", r.StartedUtc.ToString("O")));
        return Task.CompletedTask;
    }

    public Task AppendEventAsync(RecordingEvent e, CancellationToken ct = default)
    {
        db.Execute("INSERT INTO RecordingEvents(Id, RecordingId, Sequence, Json, TimestampUtc) VALUES ($id,$r,$s,$j,$t)",
            ("$id", e.Id), ("$r", e.RecordingId), ("$s", e.Sequence), ("$j", BridgeJson.Serialize(e)), ("$t", e.TimestampUtc.ToString("O")));
        return Task.CompletedTask;
    }

    public Task DeleteEventAsync(string eventId, CancellationToken ct = default)
    {
        db.Execute("DELETE FROM RecordingEvents WHERE Id=$id", ("$id", eventId));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Recording>> ListRecordingsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Recording>>(db.QueryJson("SELECT Json FROM Recordings ORDER BY StartedUtc DESC")
            .Select(j => BridgeJson.Deserialize<Recording>(j)!).ToList());

    public Task<Recording?> GetRecordingAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(db.QueryJson("SELECT Json FROM Recordings WHERE Id=$id", ("$id", id)).Select(j => BridgeJson.Deserialize<Recording>(j)).FirstOrDefault());

    public Task<IReadOnlyList<RecordingEvent>> GetEventsAsync(string recordingId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<RecordingEvent>>(db.QueryJson("SELECT Json FROM RecordingEvents WHERE RecordingId=$r ORDER BY Sequence", ("$r", recordingId))
            .Select(j => BridgeJson.Deserialize<RecordingEvent>(j)!).ToList());

    public Task<int> DeleteRecordingsOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) =>
        Task.FromResult(db.Execute("DELETE FROM Recordings WHERE StartedUtc < $c AND State='Stopped'", ("$c", cutoff.ToString("O"))));
}
