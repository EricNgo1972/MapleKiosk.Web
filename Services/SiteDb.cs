using Microsoft.Data.Sqlite;

namespace MapleKiosk.Web.Services;

/// <summary>
/// The site's own SQLite database, <c>{data}/maplekiosk.db</c> in the data folder beside the app
/// (<see cref="Assistant.ChatLog.DataFolder"/>) — local disk, no secrets, survives deploys. WAL mode, so the
/// admin page reads while the form writes. The schema is created on first open; <c>user_version</c> marks
/// which version it is at, for when a column is added later.
/// </summary>
public sealed class SiteDb
{
    private const int SchemaVersion = 6;

    private readonly string _connection;

    public SiteDb(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connection = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

        using var db = Open();
        Exec(db, "PRAGMA journal_mode=WAL;");
        var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version;"));
        if (version < 1)
        {
            Exec(db, """
                CREATE TABLE IF NOT EXISTS leads (
                    id             TEXT PRIMARY KEY,
                    submitted_at   TEXT NOT NULL,
                    company        TEXT NOT NULL,
                    address        TEXT NOT NULL,
                    city           TEXT NOT NULL,
                    postal_code    TEXT NOT NULL,
                    business_type  TEXT NOT NULL,
                    product        TEXT,
                    contact_name   TEXT NOT NULL,
                    email          TEXT NOT NULL,
                    phone          TEXT NOT NULL,
                    culture        TEXT NOT NULL,
                    status         TEXT NOT NULL DEFAULT 'new',
                    contacted_at   TEXT,
                    contacted_by   TEXT,
                    notes          TEXT,
                    email_sent_at  TEXT,
                    email_error    TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_leads_submitted ON leads(submitted_at);
                """);
        }
        if (version < 2)
        {
            // Every text on MapleKiosk's Twilio number, in and out (/admin/sms).
            Exec(db, """
                CREATE TABLE IF NOT EXISTS sms (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    at         TEXT NOT NULL,
                    direction  TEXT NOT NULL,
                    number     TEXT NOT NULL,
                    line       TEXT NOT NULL,
                    body       TEXT NOT NULL,
                    kind       TEXT NOT NULL,
                    ok         INTEGER NOT NULL DEFAULT 1,
                    error      TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_sms_number ON sms(number, at);
                CREATE INDEX IF NOT EXISTS ix_sms_at ON sms(at);
                """);
        }
        if (version < 3)
        {
            // Agent sign-in for /mcp (Mcp/McpGrantStore): codes and tokens, by hash only.
            Exec(db, """
                CREATE TABLE IF NOT EXISTS mcp_code (
                    code_hash       TEXT PRIMARY KEY,
                    client_id       TEXT NOT NULL,
                    redirect_uri    TEXT NOT NULL,
                    code_challenge  TEXT NOT NULL,
                    resource        TEXT NOT NULL,
                    scope           TEXT NOT NULL,
                    email           TEXT NOT NULL,
                    expires_at      TEXT NOT NULL,
                    created_at      TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS mcp_token (
                    token_hash  TEXT PRIMARY KEY,
                    kind        INTEGER NOT NULL,
                    grant_id    TEXT NOT NULL,
                    client_id   TEXT NOT NULL,
                    email       TEXT NOT NULL,
                    resource    TEXT NOT NULL,
                    scope       TEXT NOT NULL,
                    expires_at  TEXT NOT NULL,
                    created_at  TEXT NOT NULL,
                    used_at     TEXT,
                    revoked_at  TEXT
                );
                CREATE INDEX IF NOT EXISTS ix_mcp_token_grant ON mcp_token(grant_id);
                """);
        }
        if (version < 4)
        {
            // The blog (BlogService): stored articles, comments, email subscribers, and who was sent which article.
            Exec(db, """
                CREATE TABLE IF NOT EXISTS blog_posts (
                    slug          TEXT PRIMARY KEY,
                    title         TEXT NOT NULL,
                    summary       TEXT NOT NULL,
                    body          TEXT NOT NULL,
                    product       TEXT NOT NULL,
                    image         TEXT,
                    published_at  TEXT,
                    created_at    TEXT NOT NULL,
                    updated_at    TEXT NOT NULL,
                    updated_by    TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS blog_comments (
                    id         TEXT PRIMARY KEY,
                    slug       TEXT NOT NULL,
                    parent_id  TEXT,
                    name       TEXT NOT NULL,
                    email      TEXT,
                    body       TEXT NOT NULL,
                    status     TEXT NOT NULL,
                    is_team    INTEGER NOT NULL DEFAULT 0,
                    at         TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_blog_comments_slug ON blog_comments(slug, status);
                CREATE TABLE IF NOT EXISTS blog_subscribers (
                    email         TEXT PRIMARY KEY,
                    key           TEXT NOT NULL UNIQUE,
                    status        TEXT NOT NULL,
                    page          TEXT NOT NULL,
                    asked_at      TEXT NOT NULL,
                    confirmed_at  TEXT,
                    ended_at      TEXT
                );
                CREATE TABLE IF NOT EXISTS blog_mailings (
                    slug   TEXT NOT NULL,
                    email  TEXT NOT NULL,
                    at     TEXT NOT NULL,
                    error  TEXT,
                    PRIMARY KEY (slug, email)
                );
                """);
        }
        if (version < 5)
        {
            // The language an article is written in: /blog, /fr/blog, /vi/blog and /ru/blog each list their own.
            Exec(db, "ALTER TABLE blog_posts ADD COLUMN lang TEXT NOT NULL DEFAULT 'en';");
        }
        if (version < 6)
        {
            // Invoices paid at /pay (Pay/PayStore). A payment's sequence is what MapleOffice reads on from: SQLite has one
            // writer at a time, so a lower sequence is always visible before a higher one.
            Exec(db, """
                CREATE TABLE IF NOT EXISTS pay_requests (
                    code              TEXT PRIMARY KEY,
                    revision          INTEGER NOT NULL,
                    invoice_number    TEXT NOT NULL,
                    currency          TEXT NOT NULL,
                    total_cents       INTEGER NOT NULL,
                    amount_due_cents  INTEGER NOT NULL,
                    includes_through  INTEGER NOT NULL,
                    issue_date        TEXT NOT NULL,
                    due_date          TEXT NOT NULL,
                    language          TEXT NOT NULL,
                    seller_name       TEXT NOT NULL,
                    client_name       TEXT NOT NULL,
                    client_email      TEXT,
                    lock_owner        TEXT,
                    lock_until        INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS pay_sessions (
                    n             INTEGER PRIMARY KEY AUTOINCREMENT,
                    session_id    TEXT NOT NULL UNIQUE,
                    code          TEXT NOT NULL,
                    revision      INTEGER NOT NULL,
                    amount_cents  INTEGER NOT NULL,
                    status        TEXT NOT NULL,
                    created_at    TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_pay_sessions_code ON pay_sessions(code);
                CREATE INDEX IF NOT EXISTS ix_pay_sessions_status ON pay_sessions(status);
                CREATE TABLE IF NOT EXISTS pay_payments (
                    sequence           INTEGER PRIMARY KEY AUTOINCREMENT,
                    code               TEXT NOT NULL,
                    invoice_number     TEXT NOT NULL,
                    amount_cents       INTEGER NOT NULL,
                    currency           TEXT NOT NULL,
                    paid_at            TEXT NOT NULL,
                    payment_intent_id  TEXT NOT NULL UNIQUE,
                    session_id         TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_pay_payments_code ON pay_payments(code);
                """);
        }
        if (version < SchemaVersion) Exec(db, $"PRAGMA user_version={SchemaVersion};");
    }

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        Exec(db, "PRAGMA busy_timeout=5000;");
        return db;
    }

    /// <summary>Runs a statement; the number of rows it changed.</summary>
    public async Task<int> ExecAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = Open();
        await using var cmd = Command(conn, sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> read, CancellationToken ct,
        params (string Name, object Value)[] args)
    {
        await using var conn = Open();
        await using var cmd = Command(conn, sql, args);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<T>();
        while (await r.ReadAsync(ct)) list.Add(read(r));
        return list;
    }

    private static SqliteCommand Command(SqliteConnection conn, string sql, (string Name, object Value)[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
