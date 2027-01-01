using Stripe;
using Stripe.Checkout;

namespace MapleKiosk.Web.Pay;

/// <summary>
/// The rules of /pay: an invoice's revisions, one open Stripe page per invoice at the right amount, and each payment kept once.
/// Only Stripe's own answer (a signed webhook or a session read from its API) makes a payment.
/// </summary>
public sealed class PayService(PayStore store, IPayStripe stripe, PaySettings settings, ILogger<PayService> log)
{
    /// <summary>Stripe refuses a smaller charge in CAD.</summary>
    public const long MinimumCents = 50;

    // Longer than the Stripe calls made under it can take (10 s each, tried twice); only a crash ever waits for it.
    private static readonly TimeSpan LockHold = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(25);

    public sealed record Saved(bool Created, PayRequest Invoice, long PayableCents);

    /// <summary>Keeps a new or changed invoice. An open Stripe page for another amount is closed first: if Stripe can't be
    /// reached this throws with nothing changed, and MapleOffice repeats the call.</summary>
    public async Task<Saved> PutAsync(PayRequest sent, CancellationToken ct)
    {
        if (sent.IncludesPaymentsThrough > await store.LastSequenceAsync(ct))
            throw new PayError(422, "includes_payments_through_invalid", "includesPaymentsThrough is above the last payment there is.");

        if (await store.AddAsync(sent, ct)) return new Saved(true, sent, await store.PayableAsync(sent, ct));

        return await LockedAsync(sent.Code, async () =>
        {
            var stored = (await store.GetAsync(sent.Code, ct))!;
            if (sent.Revision < stored.Revision || (sent.Revision == stored.Revision && sent != stored))
                throw new PayError(409, "revision_conflict", $"Revision {stored.Revision} is already stored{(sent.Revision == stored.Revision ? " with other content" : "")}.");
            if (sent.Revision > stored.Revision)
            {
                await CloseSessionsAsync(sent, ct);
                await store.ReplaceAsync(sent, ct);
            }
            return new Saved(false, sent, await store.PayableAsync(sent, ct));
        }, ct);
    }

    /// <summary>The Stripe page to send the client to, or null when there is nothing to pay by card (any more).</summary>
    public Task<string?> CheckoutAsync(string code, string pageUrl, CancellationToken ct) => LockedAsync(code, async () =>
    {
        var invoice = (await store.GetAsync(code, ct))!;
        if (await CloseSessionsAsync(invoice, ct) is { } open) return open.Url;

        var payable = await store.PayableAsync(invoice, ct);
        if (payable < MinimumCents) return null;

        var attempt = (await store.SessionsAsync(code, ct)).Count;
        var made = await stripe.CreateAsync(invoice, payable, pageUrl, PayStripe.IdempotencyKey(invoice, payable, attempt), ct);
        // Kept even if the browser has gone: a session we don't know of couldn't be closed later.
        await store.AddSessionAsync(made.Id, invoice, payable, CancellationToken.None);
        return made.Url;
    }, ct);

    /// <summary>Asks Stripe about the last session, for a client coming back from its page. True when that one is paid.</summary>
    public async Task<bool> ReturnedAsync(string code, CancellationToken ct)
    {
        var last = (await store.SessionsAsync(code, ct)).LastOrDefault();
        if (last is null) return false;
        if (last.Status != PaySessionStatus.Open) return last.Status == PaySessionStatus.Paid;
        try
        {
            if ((await stripe.GetAsync(last.SessionId, ct)).Paid is not { } paid) return false;
            await RecordAsync(paid, ct);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Pay: Stripe couldn't be asked about session {Session}; the webhook or the next check will settle it.", last.SessionId);
            return false;
        }
    }

    /// <summary>Keeps a payment Stripe reported, once. The amount is the one Stripe collected, whatever was expected.</summary>
    public async Task RecordAsync(PaidSession paid, CancellationToken ct)
    {
        var invoice = await store.GetAsync(paid.Code, ct);
        if (invoice is null)
        {
            log.LogError("Pay: Stripe session {Session} was paid for an invoice this site doesn't have ({Code}).", paid.SessionId, PayCode.Mask(paid.Code));
            return;
        }

        var session = (await store.SessionsAsync(paid.Code, ct)).FirstOrDefault(s => s.SessionId == paid.SessionId);
        if (!await store.RecordAsync(invoice, paid, ct)) return;

        log.LogInformation("Pay: {Cents} cents received for {Invoice} ({Intent}).", paid.AmountCents, invoice.InvoiceNumber, paid.PaymentIntentId);
        if (session?.AmountCents != paid.AmountCents || !paid.Currency.Equals("cad", StringComparison.OrdinalIgnoreCase))
            log.LogWarning("Pay: session {Session} of {Invoice} collected {Cents} {Currency}, expected {Expected} CAD cents.",
                paid.SessionId, invoice.InvoiceNumber, paid.AmountCents, paid.Currency, session?.AmountCents);
    }

    /// <summary>Takes a notice from the shop's webhook, its signature already checked. True when it is about an invoice, so not
    /// the shop's. Throws when a payment can't be saved, so that Stripe sends it again.</summary>
    public async Task<bool> OnStripeEventAsync(Event e)
    {
        if (e.Data.Object is not Session s || s.Metadata?.ContainsKey(PayStripe.CodeKey) != true) return false;
        if (e.Livemode == settings.Test) return true; // the other account's: test money is never told as real
        if (e.Type == EventTypes.CheckoutSessionExpired) await store.ExpiredAsync(s.Id, CancellationToken.None);
        else if (e.Type == EventTypes.CheckoutSessionCompleted && PayStripe.PaidIn(s, e.Created) is { } paid)
            await RecordAsync(paid, CancellationToken.None);
        return true;
    }

    /// <summary>The safety net: asks Stripe about every session still open here.</summary>
    public async Task CheckOpenSessionsAsync(CancellationToken ct)
    {
        foreach (var code in await store.CodesWithOpenSessionsAsync(ct))
        {
            try
            {
                await LockedAsync(code, async () => await CloseSessionsAsync((await store.GetAsync(code, ct))!, ct), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Pay: the open Stripe session of {Code} couldn't be checked; trying again next round.", PayCode.Mask(code));
            }
        }
    }

    /// <summary>
    /// Brings the invoice's open sessions up to date with Stripe: a paid one is recorded, and one that is for another amount
    /// than <paramref name="invoice"/> is expired. Returns the one still right to pay, if any. Call it locked.
    /// </summary>
    private async Task<StripeSessionState?> CloseSessionsAsync(PayRequest invoice, CancellationToken ct)
    {
        StripeSessionState? right = null;
        foreach (var s in (await store.SessionsAsync(invoice.Code, ct)).Where(s => s.Status == PaySessionStatus.Open))
        {
            var now = await stripe.GetAsync(s.SessionId, ct);
            if (await SettledAsync(now, ct)) continue;

            if (right is null && now.Url is not null && now.ExpiresAt > DateTime.UtcNow.AddMinutes(5)
                && s.AmountCents == await store.PayableAsync(invoice, ct))
            {
                right = now;
                continue;
            }

            try { await stripe.ExpireAsync(s.SessionId, ct); }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Stripe only expires an open session: it may have been paid a moment ago.
                if (await SettledAsync(await stripe.GetAsync(s.SessionId, ct), ct)) continue;
                throw;
            }
            await store.ExpiredAsync(s.SessionId, ct);
        }
        return right;
    }

    private async Task<bool> SettledAsync(StripeSessionState s, CancellationToken ct)
    {
        if (s.Paid is { } paid) await RecordAsync(paid, ct);
        else if (s.Status == "expired") await store.ExpiredAsync(s.Id, ct);
        else return false;
        return true;
    }

    private async Task<T> LockedAsync<T>(string code, Func<Task<T>> work, CancellationToken ct)
    {
        var owner = Guid.NewGuid().ToString("N");
        var giveUp = DateTime.UtcNow + LockWait;
        while (!await store.TryLockAsync(code, owner, LockHold, ct))
        {
            if (DateTime.UtcNow > giveUp) throw new TimeoutException("Pay: the invoice stayed locked by another request.");
            await Task.Delay(100, ct);
        }
        try { return await work(); }
        finally { await store.UnlockAsync(code, owner); }
    }
}

/// <summary>Every 10 minutes, <see cref="PayService.CheckOpenSessionsAsync"/>: for a webhook that never came.</summary>
public sealed class PaySweeper(PayService pay, ILogger<PaySweeper> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(10));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try { await pay.CheckOpenSessionsAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { log.LogError(ex, "Pay: the check of open Stripe sessions failed; trying again next round."); }
            }
        }
        catch (OperationCanceledException) { /* the site is stopping */ }
    }
}
