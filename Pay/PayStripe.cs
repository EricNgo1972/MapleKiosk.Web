using System.Security.Cryptography;
using System.Text;
using MapleKiosk.Web.Shop.Config;
using Stripe;
using Stripe.Checkout;

namespace MapleKiosk.Web.Pay;

/// <summary>A session Stripe says is paid: the amount is what it collected.</summary>
public sealed record PaidSession(string SessionId, string Code, string PaymentIntentId, long AmountCents, string Currency, DateTime PaidAt);

/// <summary>A session read from Stripe: its <c>status</c> (open, complete, expired), its page, and the payment once it is paid.</summary>
public sealed record StripeSessionState(string Id, string Status, string? Url, DateTime ExpiresAt, PaidSession? Paid);

/// <summary>The three calls /pay makes to Stripe; a seam for the tests. Each throws when Stripe refuses or can't be reached.</summary>
public interface IPayStripe
{
    Task<StripeSessionState> CreateAsync(PayRequest invoice, long cents, string pageUrl, string idempotencyKey, CancellationToken ct);
    Task<StripeSessionState> GetAsync(string sessionId, CancellationToken ct);
    Task ExpireAsync(string sessionId, CancellationToken ct);
}

public sealed class PayStripe(AppStoreConfig config, PaySettings settings) : IPayStripe
{
    /// <summary>The metadata key that makes a session ours; the shop's sessions, on the same account, don't have it.</summary>
    public const string CodeKey = "mapleoffice_pay_code";

    // Short: the invoice is locked while we wait (PayService.LockHold).
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public async Task<StripeSessionState> CreateAsync(PayRequest invoice, long cents, string pageUrl, string idempotencyKey, CancellationToken ct)
    {
        var service = await ServiceAsync();
        try { return State(await service.CreateAsync(Options(invoice, cents, pageUrl), new RequestOptions { IdempotencyKey = idempotencyKey }, ct)); }
        catch (StripeException e) when (e.StripeError?.Param == "customer_email")
        {
            // The email only saves typing: one Stripe doesn't like must not make the invoice unpayable.
            return State(await service.CreateAsync(Options(invoice with { ClientEmail = null }, cents, pageUrl),
                new RequestOptions { IdempotencyKey = idempotencyKey + "-noemail" }, ct));
        }
    }

    public async Task<StripeSessionState> GetAsync(string sessionId, CancellationToken ct) =>
        State(await (await ServiceAsync()).GetAsync(sessionId, new SessionGetOptions { Expand = ["payment_intent.latest_charge"] }, cancellationToken: ct));

    public async Task ExpireAsync(string sessionId, CancellationToken ct) =>
        await (await ServiceAsync()).ExpireAsync(sessionId, cancellationToken: ct);

    private async Task<SessionService> ServiceAsync()
    {
        var key = await config.GetStripeSecretKeyAsync(settings.Test);
        if (!key.Contains(settings.Test ? "_test_" : "_live_", StringComparison.Ordinal))
            throw new InvalidOperationException($"Pay: the Stripe {(settings.Test ? "test" : "live")} secret key is missing or of the other mode.");
        return new SessionService(new StripeClient(key, httpClient: new SystemNetHttpClient(Http, maxNetworkRetries: 1)));
    }

    internal static SessionCreateOptions Options(PayRequest p, long cents, string pageUrl)
    {
        var fr = p.Language == "fr";
        var metadata = new Dictionary<string, string> { [CodeKey] = p.Code, ["invoice"] = p.InvoiceNumber };
        return new SessionCreateOptions
        {
            Mode = "payment",
            PaymentMethodTypes = ["card"],
            // Link is a wallet with its own accounts, offered even for "card": cards only.
            WalletOptions = new SessionWalletOptionsOptions { Link = new SessionWalletOptionsLinkOptions { Display = "never" } },
            AdaptivePricing = new SessionAdaptivePricingOptions { Enabled = false },
            Locale = fr ? "fr-CA" : "en",
            CustomerEmail = p.ClientEmail,
            SuccessUrl = pageUrl + "?done=1",
            CancelUrl = pageUrl,
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = new(metadata) },
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Quantity = 1,
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = "cad",
                        UnitAmount = cents,
                        ProductData = new SessionLineItemPriceDataProductDataOptions { Name = $"{(fr ? "Facture" : "Invoice")} {p.InvoiceNumber}" },
                    },
                },
            ],
        };
    }

    private static StripeSessionState State(Session s) =>
        new(s.Id, s.Status, s.Url, s.ExpiresAt, PaidIn(s, s.PaymentIntent?.LatestCharge?.Created ?? DateTime.UtcNow));

    /// <summary>The payment in a session, or null unless it is ours and <c>payment_status</c> is <c>paid</c>.</summary>
    public static PaidSession? PaidIn(Session s, DateTime paidAt) =>
        s.PaymentStatus == "paid" && s.Metadata?.GetValueOrDefault(CodeKey) is { } code
            ? new PaidSession(s.Id, code, s.PaymentIntentId ?? throw new InvalidOperationException("A paid Stripe session has no payment intent."),
                s.AmountTotal ?? throw new InvalidOperationException("A paid Stripe session has no amount."), s.Currency ?? "cad", paidAt)
            : null;

    /// <summary>The same for the same invoice, amount and attempt, so a repeated call gets the first session back. The hour
    /// is in it because Stripe also repeats a failure it answered to a key, for a day.</summary>
    public static string IdempotencyKey(PayRequest p, long cents, long attempt) =>
        "pay-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{p.Code}|{p.Revision}|{cents}|{attempt}|{DateTime.UtcNow:yyyyMMddHH}"))).ToLowerInvariant();
}
