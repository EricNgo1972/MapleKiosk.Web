using MapleKiosk.Web.Services;
using Microsoft.Data.Sqlite;

namespace MapleKiosk.Web.Pay;

/// <summary>/pay's tables in the site's database (<see cref="SiteDb"/>).</summary>
public sealed class PayStore(SiteDb db)
{
    private const string RequestColumns =
        "code, revision, invoice_number, currency, total_cents, amount_due_cents, includes_through, issue_date, due_date, language, seller_name, client_name, client_email";
    private const string SessionColumns = "n, session_id, code, revision, amount_cents, status";

    // ---- invoices ----

    public async Task<PayRequest?> GetAsync(string code, CancellationToken ct) =>
        (await db.QueryAsync($"SELECT {RequestColumns} FROM pay_requests WHERE code=@code", r => new PayRequest(
            r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6),
            r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetString(11), r.IsDBNull(12) ? null : r.GetString(12)),
            ct, ("@code", code))).SingleOrDefault();

    /// <summary>False when the code is already there.</summary>
    public async Task<bool> AddAsync(PayRequest p, CancellationToken ct) => await db.ExecAsync($"""
        INSERT INTO pay_requests ({RequestColumns})
        VALUES (@code, @rev, @number, @currency, @total, @due, @through, @issued, @dueDate, @lang, @seller, @client, @email)
        ON CONFLICT(code) DO NOTHING
        """, ct, Args(p)) == 1;

    public Task ReplaceAsync(PayRequest p, CancellationToken ct) => db.ExecAsync("""
        UPDATE pay_requests SET revision=@rev, invoice_number=@number, currency=@currency, total_cents=@total, amount_due_cents=@due,
            includes_through=@through, issue_date=@issued, due_date=@dueDate, language=@lang, seller_name=@seller,
            client_name=@client, client_email=@email
        WHERE code=@code AND revision<@rev
        """, ct, Args(p));

    private static (string, object)[] Args(PayRequest p) =>
    [
        ("@code", p.Code), ("@rev", p.Revision), ("@number", p.InvoiceNumber), ("@currency", p.Currency), ("@total", p.TotalCents),
        ("@due", p.AmountDueCents), ("@through", p.IncludesPaymentsThrough), ("@issued", p.IssueDate), ("@dueDate", p.DueDate),
        ("@lang", p.Language), ("@seller", p.SellerName), ("@client", p.ClientName), ("@email", (object?)p.ClientEmail ?? DBNull.Value),
    ];

    // ---- one request at a time per invoice ----

    /// <summary>
    /// Takes the invoice's lock: a row with an end time rather than an open transaction, because SQLite's own write lock
    /// would hold up the whole site while Stripe answers. False when someone else has it.
    /// </summary>
    public async Task<bool> TryLockAsync(string code, string owner, TimeSpan hold, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.ExecAsync("UPDATE pay_requests SET lock_owner=@owner, lock_until=@until WHERE code=@code AND lock_until<@now", ct,
            ("@owner", owner), ("@until", now.Add(hold).ToUnixTimeMilliseconds()), ("@code", code), ("@now", now.ToUnixTimeMilliseconds())) == 1;
    }

    public Task UnlockAsync(string code, string owner) => db.ExecAsync(
        "UPDATE pay_requests SET lock_owner=NULL, lock_until=0 WHERE code=@code AND lock_owner=@owner", CancellationToken.None,
        ("@code", code), ("@owner", owner));

    // ---- Stripe sessions ----

    public Task<int> AddSessionAsync(string sessionId, PayRequest p, long cents, CancellationToken ct) => db.ExecAsync("""
        INSERT INTO pay_sessions (session_id, code, revision, amount_cents, status, created_at) VALUES (@id, @code, @rev, @cents, 'open', @at)
        ON CONFLICT(session_id) DO NOTHING
        """, ct, ("@id", sessionId), ("@code", p.Code), ("@rev", p.Revision), ("@cents", cents), ("@at", DateTime.UtcNow.ToString("o")));

    public Task<List<PaySession>> SessionsAsync(string code, CancellationToken ct) =>
        db.QueryAsync($"SELECT {SessionColumns} FROM pay_sessions WHERE code=@code ORDER BY n", Session, ct, ("@code", code));

    public Task<List<string>> CodesWithOpenSessionsAsync(CancellationToken ct) =>
        db.QueryAsync("SELECT DISTINCT code FROM pay_sessions WHERE status='open'", r => r.GetString(0), ct);

    public Task ExpiredAsync(string sessionId, CancellationToken ct) =>
        db.ExecAsync("UPDATE pay_sessions SET status='expired' WHERE session_id=@id AND status='open'", ct, ("@id", sessionId));

    private static PaySession Session(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetString(5));

    // ---- payments ----

    /// <summary>Keeps the payment and closes its session, together. False when this payment was already kept.</summary>
    public async Task<bool> RecordAsync(PayRequest p, PaidSession s, CancellationToken ct)
    {
        await using var conn = db.Open();
        // BEGIN IMMEDIATE (not deferred): the sequence is given out and committed under one write lock.
        await using var tx = conn.BeginTransaction(deferred: false);
        await using var add = conn.CreateCommand();
        add.Transaction = tx;
        add.CommandText = """
            INSERT INTO pay_payments (code, invoice_number, amount_cents, currency, paid_at, payment_intent_id, session_id)
            SELECT @code, @number, @cents, @currency, @at, @pi, @id WHERE NOT EXISTS (SELECT 1 FROM pay_payments WHERE payment_intent_id=@pi)
            """;
        add.Parameters.AddWithValue("@code", p.Code);
        add.Parameters.AddWithValue("@number", p.InvoiceNumber);
        add.Parameters.AddWithValue("@cents", s.AmountCents);
        add.Parameters.AddWithValue("@currency", s.Currency.ToUpperInvariant());
        add.Parameters.AddWithValue("@at", s.PaidAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture));
        add.Parameters.AddWithValue("@pi", s.PaymentIntentId);
        add.Parameters.AddWithValue("@id", s.SessionId);
        var added = await add.ExecuteNonQueryAsync(ct) == 1;

        await using var close = conn.CreateCommand();
        close.Transaction = tx;
        close.CommandText = "UPDATE pay_sessions SET status='paid' WHERE session_id=@id";
        close.Parameters.AddWithValue("@id", s.SessionId);
        await close.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return added;
    }

    public Task<List<PayPayment>> PaymentsAsync(long after, int count, CancellationToken ct) => db.QueryAsync(
        "SELECT sequence, code, invoice_number, amount_cents, currency, paid_at, payment_intent_id FROM pay_payments WHERE sequence>@after ORDER BY sequence LIMIT @n",
        r => new PayPayment(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5), r.GetString(6)),
        ct, ("@after", after), ("@n", count));

    public async Task<long> LastSequenceAsync(CancellationToken ct) =>
        (await db.QueryAsync("SELECT COALESCE(MAX(sequence),0) FROM pay_payments", r => r.GetInt64(0), ct)).Single();

    /// <summary>What is left to pay: the amount MapleOffice says is owed, less the payments it didn't know of yet.</summary>
    public async Task<long> PayableAsync(PayRequest p, CancellationToken ct)
    {
        var since = (await db.QueryAsync("SELECT COALESCE(SUM(amount_cents),0) FROM pay_payments WHERE code=@code AND sequence>@through",
            r => r.GetInt64(0), ct, ("@code", p.Code), ("@through", p.IncludesPaymentsThrough))).Single();
        return Math.Max(0, p.AmountDueCents - since);
    }
}
