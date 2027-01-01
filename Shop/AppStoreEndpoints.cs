using System.Security.Cryptography;
using System.Text;
using MapleKiosk.Web.Pay;
using MapleKiosk.Web.Shop.Catalog;
using MapleKiosk.Web.Shop.Checkout;
using MapleKiosk.Web.Shop.Config;
using MapleKiosk.Web.Shop.Orders;
using MapleKiosk.Web.Shop.Payments;
using MapleKiosk.Web.Shop.Payments.VietQr;
using MapleKiosk.Web.Shop.PhoneLines;
using Stripe;
// Stripe also defines a CheckoutService; alias ours so the unqualified name is unambiguous.
using CheckoutService = MapleKiosk.Web.Shop.Checkout.CheckoutService;

namespace MapleKiosk.Web.Shop;

public static class AppStoreEndpoints
{
    private const string ApiKeyHeader = "X-AppStore-Key";

    /// <summary>Maps the in-app checkout API. Call once after routing is set up.
    /// Designed to be lifted into a dedicated checkout service later unchanged.</summary>
    public static IEndpointRouteBuilder MapAppStoreEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/checkout").DisableAntiforgery();

        var api = group.MapGroup("").AddEndpointFilter(ApiKeyFilter);
        api.MapGet("/catalog", async (IAppCatalog catalog, CancellationToken ct) => Results.Ok(await catalog.GetActiveAsync(ct)));
        api.MapPost("/orders", async (CreateCheckoutRequest req, CheckoutService checkout, CancellationToken ct) =>
        {
            var result = await checkout.CreateAsync(req, ct);
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });
        api.MapGet("/orders/{orderRef}/status", async (string orderRef, CheckoutService checkout, CancellationToken ct) =>
        {
            var status = await checkout.GetStatusAsync(orderRef, ct);
            return status is null ? Results.NotFound() : Results.Ok(status);
        });

        // "Buy online" on a /{product}/pricing quote: public (guests), same-origin, no API key.
        // Prices are re-resolved from the catalog; the browser only sends the SKUs picked.
        group.MapPost("/quote", async (QuoteCheckoutRequest req, HttpRequest http, QuoteCheckoutService quotes, StripeTestMode testMode,
            CancellationToken ct) =>
        {
            var result = await quotes.CreateAsync(req, $"{http.Scheme}://{http.Host}{http.PathBase}", ct, testMode.IsOn(http.HttpContext.User));
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        // The /shop page's cart (site.js) checking out: public and same-origin like /quote. Card only; the
        // server prices the SKUs and picks where Stripe returns to, so the browser can't redirect anywhere.
        group.MapPost("/shop", async (ShopCheckoutRequest req, HttpRequest http, CheckoutService checkout, StripeTestMode testMode,
            CancellationToken ct) =>
        {
            var email = req.Email?.Trim();
            if (string.IsNullOrEmpty(email) || email.Length > 120 || !email.Contains('@') || email.Contains(' '))
                return Results.BadRequest(new CheckoutResult { Method = AppPaymentMethods.Stripe, Error = "A valid email is required." });

            var culture = req.Culture is "fr" or "vi" or "ru" ? req.Culture : "en";
            var root = $"{http.Scheme}://{http.Host}{http.PathBase}/";
            var result = await checkout.CreateAsync(new CreateCheckoutRequest
            {
                Items = req.Items ?? new(),
                Method = AppPaymentMethods.Stripe,
                Email = email,
                Culture = culture,
                SuccessUrl = $"{root}shop/success",
                CancelUrl = $"{root}{(culture == "en" ? "" : culture + "/")}shop?checkout=cancelled"
            }, ct, testMode.IsOn(http.HttpContext.User));
            return result.Success ? Results.Ok(result) : Results.BadRequest(result);
        });

        // A phone line past its monthly cap is pointed here: Twilio doesn't bill a call that is declined unanswered.
        group.MapMethods("/phone-line/declined", ["GET", "POST"], () =>
            Results.Content("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Reject reason=\"busy\"/></Response>", "text/xml"));

        var hooks = group.MapGroup("/webhooks");
        hooks.MapPost("/stripe", HandleStripeWebhookAsync);
        hooks.MapPost("/bank", HandleBankWebhookAsync);

        app.MapPay();

        return app;
    }

    // API key is optional: when AppStore/ApiKey is unset (e.g. same-app dev) all
    // callers are allowed; when set, it must match. The header is fixed-time compared.
    private static async ValueTask<object?> ApiKeyFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var config = ctx.HttpContext.RequestServices.GetRequiredService<AppStoreConfig>();
        var expected = await config.GetApiKeyAsync();
        if (!string.IsNullOrEmpty(expected))
        {
            var provided = ctx.HttpContext.Request.Headers[ApiKeyHeader].FirstOrDefault();
            if (!FixedTimeEquals(provided, expected)) return Results.Unauthorized();
        }
        return await next(ctx);
    }

    private static async Task<IResult> HandleStripeWebhookAsync(
        HttpRequest request, AppStoreConfig config, AppOrderService orders, PhoneLineService phoneLines, PayService pay, ILoggerFactory loggerFactory)
    {
        var log = loggerFactory.CreateLogger("AppStore.StripeWebhook");
        var secret = await config.GetStripeWebhookSecretAsync();
        if (string.IsNullOrEmpty(secret))
        {
            log.LogError("App Store Stripe webhook secret not configured.");
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }

        string json;
        using (var reader = new StreamReader(request.Body)) json = await reader.ReadToEndAsync();
        var signature = request.Headers["Stripe-Signature"].FirstOrDefault() ?? "";

        // The live and test accounts both post here, each signing with its own endpoint secret.
        var testSecret = await config.GetStripeWebhookSecretAsync(test: true);

        // An invoice paid at /pay (Pay/), not an order of the shop. Its few session fields are the same in every Stripe API
        // version, so the signature is enough; the shop's events below must also be of this library's version.
        if ((Verify(json, signature, secret, anyVersion: true) ?? Verify(json, signature, testSecret, anyVersion: true)) is { } signed
            && await pay.OnStripeEventAsync(signed)) return Results.Ok();

        var stripeEvent = Verify(json, signature, secret) ?? Verify(json, signature, testSecret);
        if (stripeEvent is null) { log.LogWarning("Stripe webhook signature verification failed."); return Results.BadRequest(); }

        // Which account the event came from; orders only accept events from their own (AppOrderService checks).
        var test = !stripeEvent.Livemode;
        var ct = request.HttpContext.RequestAborted;
        if (stripeEvent.Type is EventTypes.CheckoutSessionCompleted or EventTypes.CheckoutSessionAsyncPaymentSucceeded)
        {
            // "no_payment_required" = a subscription that starts on a free trial: confirmed, nothing charged yet.
            if (stripeEvent.Data.Object is Stripe.Checkout.Session session
                && !string.IsNullOrEmpty(session.ClientReferenceId)
                && session.PaymentStatus is "paid" or "no_payment_required")
            {
                await orders.MarkPaidAsync(session.ClientReferenceId, session.PaymentIntentId ?? session.SubscriptionId ?? session.Id,
                    ct, session.CustomerId, session.SubscriptionId, test);

                // Stripe's own invoices, renewal emails and portal then speak the buyer's language around the
                // (English) item names. Best effort: the order is already confirmed.
                if (!string.IsNullOrEmpty(session.CustomerId) && session.Metadata?.GetValueOrDefault("lang") is "fr" or "vi" or "ru" or "en")
                    await SetCustomerLanguageAsync(config, test, session.CustomerId, session.Metadata["lang"], log, ct);
            }
        }
        else if (stripeEvent.Type is EventTypes.CustomerSubscriptionCreated or EventTypes.CustomerSubscriptionUpdated
                 or EventTypes.CustomerSubscriptionDeleted)
        {
            // From here Stripe runs the subscription: it renews, retries failed cards and emails the
            // customer, who cancels or changes card in the Stripe customer portal. We only mirror its
            // state onto the order (Checkout copied our orderRef into the subscription's metadata).
            if (stripeEvent.Data.Object is Subscription sub
                && sub.Metadata is not null && sub.Metadata.TryGetValue("orderRef", out var orderRef))
            {
                var periodEnd = sub.Items?.Data?.Select(i => (DateTime?)i.CurrentPeriodEnd).Max();
                await orders.UpdateSubscriptionAsync(orderRef, sub.Id, sub.CustomerId, sub.Status,
                    periodEnd is { } end ? new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)) : null, ct, test);
                // A phone line whose billing ended for good gets its number's release scheduled (never throws).
                await phoneLines.OnSubscriptionChangedAsync(orderRef, DateTimeOffset.UtcNow, ct);
            }
        }

        return Results.Ok();
    }

    private static Event? Verify(string json, string signature, string secret, bool anyVersion = false)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        try { return EventUtility.ConstructEvent(json, signature, secret, throwOnApiVersionMismatch: !anyVersion); }
        catch (StripeException) { return null; }
    }

    private static async Task SetCustomerLanguageAsync(AppStoreConfig config, bool test, string customerId, string lang, ILogger log,
        CancellationToken ct)
    {
        try
        {
            var client = new StripeClient(await config.GetStripeSecretKeyAsync(test));
            await new CustomerService(client).UpdateAsync(customerId, new CustomerUpdateOptions { PreferredLocales = [lang] }, cancellationToken: ct);
        }
        catch (StripeException ex)
        {
            log.LogWarning(ex, "Couldn't set Stripe customer {CustomerId}'s language to {Lang}.", customerId, lang);
        }
    }

    private static async Task<IResult> HandleBankWebhookAsync(
        HttpRequest request, IBankConfirmationSource source, AppOrderService orders, ILoggerFactory loggerFactory)
    {
        var log = loggerFactory.CreateLogger("AppStore.BankWebhook");
        var ct = request.HttpContext.RequestAborted;

        string raw;
        using (var reader = new StreamReader(request.Body)) raw = await reader.ReadToEndAsync();

        var credit = await source.ParseAsync(request, raw, ct);
        if (credit is null) return Results.Unauthorized();

        var order = await orders.GetAsync(credit.Reference, ct);
        if (order is null) { log.LogWarning("Bank webhook: no order for {Reference}; acking.", credit.Reference); return Results.Ok(); }

        if (credit.Amount + 0.5m < order.Total)
        {
            log.LogWarning("Bank webhook: {Reference} underpaid ({Paid} < {Due}); not confirming.",
                credit.Reference, credit.Amount, order.Total);
            return Results.Ok();
        }

        await orders.MarkPaidAsync(credit.Reference, credit.ProviderTxnId, ct, test: false);
        return Results.Ok();
    }

    private static bool FixedTimeEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
