using System.Globalization;
using MapleKiosk.Web.Services;
using Microsoft.Data.Sqlite;

namespace MapleKiosk.Web.Mcp;

/// <summary>An authorization code a person's consent produced: stored by hash, redeemed once, five minutes long.</summary>
public sealed record McpAuthCode(
    string CodeHash, string ClientId, string RedirectUri, string CodeChallenge, string Resource, string Scope,
    string Email, DateTime ExpiresUtc, DateTime CreatedUtc);

public enum McpTokenKind { Access = 0, Refresh = 1 }

/// <summary>
/// An access or refresh token, stored by hash. Every token descends from one consent (its <see cref="GrantId"/>),
/// so a refresh token presented twice revokes the whole connection.
/// </summary>
public sealed record McpToken(
    string TokenHash, McpTokenKind Kind, string GrantId, string ClientId, string Email, string Resource, string Scope,
    DateTime ExpiresUtc, DateTime CreatedUtc, DateTime? UsedUtc = null, DateTime? RevokedUtc = null);

/// <summary>One live agent connection, as /admin/agents lists it.</summary>
public sealed record McpConnection(string GrantId, string ClientId, string Email, DateTime LastActiveUtc, DateTime ExpiresUtc);

/// <summary>
/// The <c>mcp_code</c> and <c>mcp_token</c> tables of <see cref="SiteDb"/>. Redeeming a code and using a refresh token
/// are each one statement with <c>RETURNING</c>, so two concurrent requests can never both succeed.
/// </summary>
public sealed class McpGrantStore(SiteDb db)
{
    public Task SaveCodeAsync(McpAuthCode c, CancellationToken ct) => ExecAsync("""
        INSERT INTO mcp_code (code_hash, client_id, redirect_uri, code_challenge, resource, scope, email, expires_at, created_at)
        VALUES ($hash, $client, $redirect, $challenge, $resource, $scope, $email, $expires, $created);
        """, ct, ("$hash", c.CodeHash), ("$client", c.ClientId), ("$redirect", c.RedirectUri), ("$challenge", c.CodeChallenge),
        ("$resource", c.Resource), ("$scope", c.Scope), ("$email", c.Email), ("$expires", Iso(c.ExpiresUtc)), ("$created", Iso(c.CreatedUtc)));

    public async Task<McpAuthCode?> RedeemCodeAsync(string codeHash, CancellationToken ct) =>
        (await QueryAsync("""
            DELETE FROM mcp_code WHERE code_hash = $hash
            RETURNING code_hash, client_id, redirect_uri, code_challenge, resource, scope, email, expires_at, created_at;
            """, r => new McpAuthCode(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.GetString(5), r.GetString(6), Parse(r.GetString(7)), Parse(r.GetString(8))), ct, ("$hash", codeHash))).FirstOrDefault();

    public Task SaveTokenAsync(McpToken t, CancellationToken ct) => ExecAsync("""
        INSERT INTO mcp_token (token_hash, kind, grant_id, client_id, email, resource, scope, expires_at, created_at)
        VALUES ($hash, $kind, $grant, $client, $email, $resource, $scope, $expires, $created);
        """, ct, ("$hash", t.TokenHash), ("$kind", (int)t.Kind), ("$grant", t.GrantId), ("$client", t.ClientId), ("$email", t.Email),
        ("$resource", t.Resource), ("$scope", t.Scope), ("$expires", Iso(t.ExpiresUtc)), ("$created", Iso(t.CreatedUtc)));

    private const string TokenColumns =
        "token_hash, kind, grant_id, client_id, email, resource, scope, expires_at, created_at, used_at, revoked_at";

    public async Task<McpToken?> FindActiveAccessTokenAsync(string tokenHash, DateTime nowUtc, CancellationToken ct) =>
        (await QueryAsync($"""
            SELECT {TokenColumns} FROM mcp_token
            WHERE token_hash = $hash AND kind = 0 AND revoked_at IS NULL AND expires_at > $now;
            """, ReadToken, ct, ("$hash", tokenHash), ("$now", Iso(nowUtc)))).FirstOrDefault();

    /// <summary>Marks a refresh token used and returns it; null when it is unknown, spent, revoked or expired.</summary>
    public async Task<McpToken?> UseRefreshTokenAsync(string tokenHash, DateTime nowUtc, CancellationToken ct) =>
        (await QueryAsync($"""
            UPDATE mcp_token SET used_at = $now
            WHERE token_hash = $hash AND kind = 1 AND used_at IS NULL AND revoked_at IS NULL AND expires_at > $now
            RETURNING {TokenColumns};
            """, ReadToken, ct, ("$hash", tokenHash), ("$now", Iso(nowUtc)))).FirstOrDefault();

    public async Task<McpToken?> FindTokenAsync(string tokenHash, CancellationToken ct) =>
        (await QueryAsync($"SELECT {TokenColumns} FROM mcp_token WHERE token_hash = $hash;", ReadToken, ct, ("$hash", tokenHash)))
            .FirstOrDefault();

    /// <summary>Connections with no revoked token and at least one unexpired, most recently active first.</summary>
    public async Task<IReadOnlyList<McpConnection>> ListLiveGrantsAsync(DateTime nowUtc, CancellationToken ct) =>
        await QueryAsync("""
            SELECT grant_id, client_id, email, MAX(created_at) AS last_active, MAX(expires_at)
            FROM mcp_token GROUP BY grant_id, client_id, email
            HAVING COUNT(revoked_at) = 0 AND MAX(expires_at) > $now
            ORDER BY last_active DESC;
            """, r => new McpConnection(r.GetString(0), r.GetString(1), r.GetString(2), Parse(r.GetString(3)), Parse(r.GetString(4))),
            ct, ("$now", Iso(nowUtc)));

    public Task RevokeGrantAsync(string grantId, DateTime nowUtc, CancellationToken ct) => ExecAsync(
        "UPDATE mcp_token SET revoked_at = $now WHERE grant_id = $grant AND revoked_at IS NULL;",
        ct, ("$grant", grantId), ("$now", Iso(nowUtc)));

    /// <summary>Deletes expired codes and tokens (housekeeping; every read checks the expiry itself).</summary>
    public Task PruneAsync(DateTime nowUtc, CancellationToken ct) => ExecAsync(
        "DELETE FROM mcp_code WHERE expires_at <= $now; DELETE FROM mcp_token WHERE expires_at <= $now;", ct, ("$now", Iso(nowUtc)));

    private static McpToken ReadToken(SqliteDataReader r) => new(
        r.GetString(0), (McpTokenKind)r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6),
        Parse(r.GetString(7)), Parse(r.GetString(8)),
        r.IsDBNull(9) ? null : Parse(r.GetString(9)), r.IsDBNull(10) ? null : Parse(r.GetString(10)));

    private async Task ExecAsync(string sql, CancellationToken ct, params (string Name, object Value)[] args)
    {
        await using var conn = db.Open();
        await using var cmd = Command(conn, sql, args);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<SqliteDataReader, T> read, CancellationToken ct,
        params (string Name, object Value)[] args)
    {
        await using var conn = db.Open();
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

    // Round-trip UTC text: fixed width, so it also compares in time order.
    private static string Iso(DateTime utc) => utc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTime Parse(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
