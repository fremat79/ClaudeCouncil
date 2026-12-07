using System.Globalization;
using System.Text.Json;
using CouncilMesh.Core.Protocol;
using Microsoft.Data.Sqlite;

namespace CouncilMesh.Hub;

public sealed record AgentRow(
    string Address, string Council, string Expert, string Node, bool IsCoordinator, string? Description,
    Guid? SessionId, string State, string? Detail, DateTimeOffset UpdatedAt);

public sealed record MessageRow(
    string Id, string Council, string From, string To, string Text, string? Task, bool FromHuman,
    string Status, string? Reason, DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt)
{
    public MsgRoutedBody ToRouted() => new(Id, Council, From, To, Text, Task, Status, Reason, DeliveredAt ?? CreatedAt);
}

public sealed record NodeRow(string Name, DateTimeOffset CreatedAt, DateTimeOffset? LastSeen, NodeHelloBody? Info);

/// <summary>
/// The hub's SQLite database: enrolled nodes, agents (council membership and last known state),
/// the message queue, shared files and the audit log. One connection, serialized by a lock: the
/// hub handles a handful of agents, not a message firehose.
/// </summary>
public sealed class HubStore : IDisposable
{
    private const int SchemaVersion = 2;
    private readonly SqliteConnection _db;
    private readonly Lock _gate = new();

    public HubStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        _db.Open();
        Migrate();
    }

    private void Migrate()
    {
        Exec("PRAGMA journal_mode=WAL;");
        var version = Convert.ToInt32(Scalar("PRAGMA user_version;"));
        if (version > SchemaVersion)
            throw new InvalidOperationException($"hub.db has schema {version}, newer than this hub ({SchemaVersion}).");
        if (version < 1)
        {
            Exec("""
                CREATE TABLE nodes(name TEXT PRIMARY KEY COLLATE NOCASE, token_hash TEXT NOT NULL UNIQUE,
                    created_at TEXT NOT NULL, last_seen TEXT, info_json TEXT);
                CREATE TABLE agents(address TEXT PRIMARY KEY COLLATE NOCASE, council TEXT NOT NULL COLLATE NOCASE,
                    expert TEXT NOT NULL, node TEXT NOT NULL COLLATE NOCASE, is_coordinator INTEGER NOT NULL,
                    description TEXT, session_id TEXT, state TEXT NOT NULL, detail TEXT, updated_at TEXT NOT NULL);
                CREATE TABLE messages(id TEXT PRIMARY KEY, council TEXT NOT NULL, sender TEXT NOT NULL,
                    recipient TEXT NOT NULL COLLATE NOCASE, text TEXT NOT NULL, task TEXT, from_human INTEGER NOT NULL,
                    status TEXT NOT NULL, reason TEXT, created_at TEXT NOT NULL, delivered_at TEXT);
                CREATE INDEX ix_messages_recipient_status ON messages(recipient, status);
                CREATE TABLE files(council TEXT NOT NULL COLLATE NOCASE, name TEXT NOT NULL, content BLOB NOT NULL,
                    author TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY(council, name));
                CREATE TABLE audit(id INTEGER PRIMARY KEY AUTOINCREMENT, ts TEXT NOT NULL, actor TEXT NOT NULL,
                    type TEXT NOT NULL, council TEXT, subject TEXT, detail TEXT);
                PRAGMA user_version = 1;
                """);
        }
        if (version < 2)
        {
            // Council names are unique per app database, not per hub: the first user to start one owns it.
            Exec("""
                CREATE TABLE councils(name TEXT PRIMARY KEY COLLATE NOCASE, owner TEXT NOT NULL COLLATE NOCASE,
                    owner_label TEXT NOT NULL, created_at TEXT NOT NULL);
                PRAGMA user_version = 2;
                """);
        }
    }

    // ---- councils ----

    /// <summary>Who started the council first (the console's user) and from where, or null if nobody yet.</summary>
    public (string Owner, string Label)? CouncilOwner(string council)
    {
        lock (_gate)
            return Query("SELECT owner, owner_label FROM councils WHERE name = $c", r => (r.GetString(0), r.GetString(1)), ("$c", council))
                is [var row] ? row : null;
    }

    public void ClaimCouncil(string council, string owner, string label)
    {
        lock (_gate)
            Exec("""
                INSERT INTO councils(name, owner, owner_label, created_at) VALUES($c, $o, $l, $t)
                ON CONFLICT(name) DO UPDATE SET owner_label = excluded.owner_label
                """, ("$c", council), ("$o", owner), ("$l", label), ("$t", Now()));
    }

    // ---- nodes ----

    public void SetNodeToken(string node, string tokenHash)
    {
        lock (_gate)
            Exec("""
                INSERT INTO nodes(name, token_hash, created_at) VALUES($n, $h, $t)
                ON CONFLICT(name) DO UPDATE SET token_hash = excluded.token_hash
                """, ("$n", node), ("$h", tokenHash), ("$t", Now()));
    }

    public string? NodeForTokenHash(string tokenHash)
    {
        lock (_gate) return Scalar("SELECT name FROM nodes WHERE token_hash = $h", ("$h", tokenHash)) as string;
    }

    public void NodeSeen(string node, NodeHelloBody? info)
    {
        lock (_gate)
            Exec("UPDATE nodes SET last_seen = $t, info_json = coalesce($i, info_json) WHERE name = $n",
                ("$n", node), ("$t", Now()), ("$i", info is null ? null : JsonSerializer.Serialize(info, MeshJson.Options)));
    }

    public IReadOnlyList<NodeRow> Nodes()
    {
        lock (_gate)
            return Query("SELECT name, created_at, last_seen, info_json FROM nodes ORDER BY name", r => new NodeRow(
                r.GetString(0), Date(r.GetString(1)), r.IsDBNull(2) ? null : Date(r.GetString(2)),
                r.IsDBNull(3) ? null : JsonSerializer.Deserialize<NodeHelloBody>(r.GetString(3), MeshJson.Options)));
    }

    public bool NodeExists(string node)
    {
        lock (_gate) return Scalar("SELECT 1 FROM nodes WHERE name = $n", ("$n", node)) is not null;
    }

    // ---- agents ----

    public void UpsertAgent(AgentRow a)
    {
        lock (_gate)
            Exec("""
                INSERT INTO agents(address, council, expert, node, is_coordinator, description, session_id, state, detail, updated_at)
                VALUES($a, $c, $e, $n, $k, $d, $s, $st, $dt, $u)
                ON CONFLICT(address) DO UPDATE SET council = excluded.council, expert = excluded.expert, node = excluded.node,
                    is_coordinator = excluded.is_coordinator, description = excluded.description, session_id = excluded.session_id,
                    state = excluded.state, detail = excluded.detail, updated_at = excluded.updated_at
                """,
                ("$a", a.Address), ("$c", a.Council), ("$e", a.Expert), ("$n", a.Node), ("$k", a.IsCoordinator ? 1 : 0),
                ("$d", a.Description), ("$s", a.SessionId?.ToString()), ("$st", a.State), ("$dt", a.Detail), ("$u", Iso(a.UpdatedAt)));
    }

    public void DeleteAgent(string address)
    {
        lock (_gate) Exec("DELETE FROM agents WHERE address = $a", ("$a", address));
    }

    public IReadOnlyList<AgentRow> Agents()
    {
        lock (_gate)
            return Query("SELECT address, council, expert, node, is_coordinator, description, session_id, state, detail, updated_at FROM agents ORDER BY address",
                r => new AgentRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4) != 0,
                    r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(6) ? null : Guid.Parse(r.GetString(6)),
                    r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), Date(r.GetString(9))));
    }

    // ---- messages ----

    public void InsertMessage(MessageRow m)
    {
        lock (_gate)
            Exec("""
                INSERT INTO messages(id, council, sender, recipient, text, task, from_human, status, reason, created_at, delivered_at)
                VALUES($i, $c, $f, $t, $x, $k, $h, $s, $r, $ca, $da)
                """,
                ("$i", m.Id), ("$c", m.Council), ("$f", m.From), ("$t", m.To), ("$x", m.Text), ("$k", m.Task),
                ("$h", m.FromHuman ? 1 : 0), ("$s", m.Status), ("$r", m.Reason), ("$ca", Iso(m.CreatedAt)),
                ("$da", m.DeliveredAt is { } d ? Iso(d) : null));
    }

    public bool MessageExists(string id)
    {
        lock (_gate) return Scalar("SELECT 1 FROM messages WHERE id = $i", ("$i", id)) is not null;
    }

    /// <summary>Marks a queued message delivered; returns the updated row, or null if it wasn't queued.</summary>
    public MessageRow? MarkDelivered(string id)
    {
        lock (_gate)
        {
            var changed = Exec("UPDATE messages SET status = 'delivered', delivered_at = $d WHERE id = $i AND status = 'queued'",
                ("$i", id), ("$d", Now()));
            return changed == 0 ? null : QueryMessages("WHERE id = $i", ("$i", id)).FirstOrDefault();
        }
    }

    public IReadOnlyList<MessageRow> QueuedFor(string recipient)
    {
        lock (_gate) return QueryMessages("WHERE recipient = $r AND status = 'queued' ORDER BY created_at", ("$r", recipient));
    }

    public IReadOnlyList<MessageRow> RecentMessages(int count)
    {
        lock (_gate)
            return QueryMessages("ORDER BY created_at DESC LIMIT $n", ("$n", count)).AsEnumerable().Reverse().ToList();
    }

    private List<MessageRow> QueryMessages(string where, params (string, object?)[] args)
        => Query("SELECT id, council, sender, recipient, text, task, from_human, status, reason, created_at, delivered_at FROM messages " + where,
            r => new MessageRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetInt32(6) != 0, r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8),
                Date(r.GetString(9)), r.IsDBNull(10) ? null : Date(r.GetString(10))), args);

    // ---- files ----

    public void PutFile(string council, string name, byte[] content, string author)
    {
        lock (_gate)
            Exec("""
                INSERT INTO files(council, name, content, author, updated_at) VALUES($c, $n, $b, $a, $t)
                ON CONFLICT(council, name) DO UPDATE SET content = excluded.content, author = excluded.author, updated_at = excluded.updated_at
                """, ("$c", council), ("$n", name), ("$b", content), ("$a", author), ("$t", Now()));
    }

    public byte[]? GetFile(string council, string name)
    {
        lock (_gate) return Scalar("SELECT content FROM files WHERE council = $c AND name = $n", ("$c", council), ("$n", name)) as byte[];
    }

    // ---- audit ----

    public void Audit(string actor, string type, string? council = null, string? subject = null, string? detail = null)
    {
        lock (_gate)
            Exec("INSERT INTO audit(ts, actor, type, council, subject, detail) VALUES($t, $a, $y, $c, $s, $d)",
                ("$t", Now()), ("$a", actor), ("$y", type), ("$c", council), ("$s", subject), ("$d", detail));
    }

    public IReadOnlyList<(DateTimeOffset Ts, string Actor, string Type, string? Council, string? Subject, string? Detail)> AuditTail(int count)
    {
        lock (_gate)
            return Query("SELECT ts, actor, type, council, subject, detail FROM audit ORDER BY id DESC LIMIT $n",
                r => (Date(r.GetString(0)), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ("$n", count));
    }

    // ---- plumbing ----

    private int Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        return cmd.ExecuteNonQuery();
    }

    private object? Scalar(string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = Command(sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(map(r));
        return list;
    }

    private SqliteCommand Command(string sql, (string Name, object? Value)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static string Now() => Iso(DateTimeOffset.UtcNow);
    private static string Iso(DateTimeOffset d) => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Date(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public void Dispose() => _db.Dispose();
}
