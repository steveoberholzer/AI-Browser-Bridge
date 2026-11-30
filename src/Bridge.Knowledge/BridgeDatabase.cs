using Microsoft.Data.Sqlite;

namespace Bridge.Knowledge;

/// <summary>
/// Main application database: profiles, agents, tasks, actions, policies, messages, recordings and knowledge.
/// Uses forward-only numbered migrations, foreign keys and transactions. SQLite is not encryption:
/// the file lives in the per-user profile directory protected by Windows ACLs.
/// </summary>
public sealed class BridgeDatabase
{
    private readonly string _connectionString;

    public BridgeDatabase(string path)
    {
        Path = path;
        if (path != ":memory:") Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true, Pooling = false }.ToString();
        Migrate();
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    public static readonly string[] Migrations =
    [
        // 1: core tables
        """
        CREATE TABLE Profiles (Id TEXT PRIMARY KEY, Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE TABLE Agents (Id TEXT PRIMARY KEY, Name TEXT NOT NULL, TokenHash TEXT NOT NULL UNIQUE, Json TEXT NOT NULL, RevokedUtc TEXT);
        CREATE TABLE Tasks (Id TEXT PRIMARY KEY, AgentId TEXT NOT NULL REFERENCES Agents(Id), State TEXT NOT NULL, Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE INDEX IX_Tasks_Agent ON Tasks(AgentId);
        CREATE TABLE Actions (Id TEXT PRIMARY KEY, AgentId TEXT NOT NULL, TaskId TEXT, IdempotencyKey TEXT, State TEXT NOT NULL,
            Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
        CREATE INDEX IX_Actions_Agent ON Actions(AgentId);
        CREATE UNIQUE INDEX UX_Actions_Idem ON Actions(AgentId, IdempotencyKey) WHERE IdempotencyKey IS NOT NULL;
        CREATE TABLE Approvals (Id TEXT PRIMARY KEY, ActionId TEXT NOT NULL REFERENCES Actions(Id), State TEXT NOT NULL, Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE INDEX IX_Approvals_Action ON Approvals(ActionId);
        CREATE TABLE OverrideLeases (Id TEXT PRIMARY KEY, AgentId TEXT NOT NULL, Json TEXT NOT NULL, GrantedUtc TEXT NOT NULL, RevokedUtc TEXT);
        CREATE TABLE Policies (Id TEXT PRIMARY KEY, Name TEXT NOT NULL, Enabled INTEGER NOT NULL, Json TEXT NOT NULL, UpdatedUtc TEXT NOT NULL);
        CREATE TABLE PolicyVersions (PolicyId TEXT NOT NULL, Version INTEGER NOT NULL, Json TEXT NOT NULL, ChangedBy TEXT NOT NULL, ChangedUtc TEXT NOT NULL,
            PRIMARY KEY (PolicyId, Version));
        CREATE TABLE OperatorMessages (Id TEXT PRIMARY KEY, ThreadId TEXT, AgentId TEXT, ActionId TEXT, Sender TEXT NOT NULL, Kind TEXT NOT NULL,
            Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE INDEX IX_Messages_Time ON OperatorMessages(CreatedUtc);
        CREATE TABLE OperatorQuestions (Id TEXT PRIMARY KEY, AgentId TEXT NOT NULL, State TEXT NOT NULL, Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE TABLE Recordings (Id TEXT PRIMARY KEY, ProfileId TEXT, State TEXT NOT NULL, AvailableToAgents INTEGER NOT NULL, Json TEXT NOT NULL, StartedUtc TEXT NOT NULL);
        CREATE TABLE RecordingEvents (Id TEXT PRIMARY KEY, RecordingId TEXT NOT NULL REFERENCES Recordings(Id) ON DELETE CASCADE,
            Sequence INTEGER NOT NULL, Json TEXT NOT NULL, TimestampUtc TEXT NOT NULL);
        CREATE INDEX IX_RecEvents_Rec ON RecordingEvents(RecordingId, Sequence);
        CREATE TABLE Procedures (Id TEXT PRIMARY KEY, Title TEXT NOT NULL, Application TEXT NOT NULL, Scope TEXT NOT NULL, Customer TEXT,
            Environment TEXT, Tags TEXT NOT NULL, Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE TABLE ProcedureVersions (ProcedureId TEXT NOT NULL REFERENCES Procedures(Id), Version INTEGER NOT NULL, Status TEXT NOT NULL,
            ContentJson TEXT NOT NULL, Markdown TEXT NOT NULL, Provenance TEXT NOT NULL, CreatedBy TEXT NOT NULL, CreatedUtc TEXT NOT NULL,
            ReviewedBy TEXT, ReviewedUtc TEXT, ParentVersion INTEGER, ContentHash TEXT NOT NULL, Untrusted INTEGER NOT NULL,
            PRIMARY KEY (ProcedureId, Version));
        CREATE INDEX IX_ProcVersions_Status ON ProcedureVersions(Status);
        CREATE TABLE KnowledgeProposals (Id TEXT PRIMARY KEY, AgentId TEXT NOT NULL, ProcedureId TEXT NOT NULL, State TEXT NOT NULL,
            Json TEXT NOT NULL, CreatedUtc TEXT NOT NULL);
        CREATE VIRTUAL TABLE ProcedureSearch USING fts5(ProcedureId UNINDEXED, Version UNINDEXED, Title, Application, Tags, Body,
            tokenize = 'porter unicode61');
        """,
        // 2: settings key/value
        """
        CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
        """,
    ];

    private void Migrate()
    {
        using var c = Open();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS SchemaMigrations (Version INTEGER PRIMARY KEY, AppliedUtc TEXT NOT NULL);";
            cmd.ExecuteNonQuery();
        }
        long current;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT IFNULL(MAX(Version),0) FROM SchemaMigrations";
            current = (long)cmd.ExecuteScalar()!;
        }
        for (var i = (int)current; i < Migrations.Length; i++)
        {
            using var tx = c.BeginTransaction();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = Migrations[i];
                cmd.ExecuteNonQuery();
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO SchemaMigrations(Version, AppliedUtc) VALUES ($v, $t)";
                cmd.Parameters.AddWithValue("$v", i + 1);
                cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    public int SchemaVersion
    {
        get
        {
            using var c = Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT IFNULL(MAX(Version),0) FROM SchemaMigrations";
            return (int)(long)cmd.ExecuteScalar()!;
        }
    }

    // ---- small helpers -------------------------------------------------------------------------

    public int Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public List<string> QueryJson(string sql, params (string Name, object? Value)[] args)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public string? GetSetting(string key) =>
        QueryJson("SELECT Value FROM Settings WHERE Key=$k", ("$k", key)).FirstOrDefault();

    public void SetSetting(string key, string value) =>
        Execute("INSERT INTO Settings(Key, Value) VALUES ($k,$v) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value", ("$k", key), ("$v", value));
}
