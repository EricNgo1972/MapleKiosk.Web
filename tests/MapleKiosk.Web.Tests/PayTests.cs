using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Onboarding;
using MapleKiosk.Web.Pay;
using MapleKiosk.Web.Services;
using MapleKiosk.Web.Shop;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Stripe;
using Xunit;

namespace MapleKiosk.Web.Tests;

/// <summary>/pay over HTTP: MapleOffice's calls, the client's pages and Stripe's webhook, with a pretend Stripe. No network, no live storage.</summary>
public sealed class PayTests : IAsyncLifetime
{
    private const string Key = "test-key-test-key-test-key-test-key-0123";
    private const string Secret = "whsec_test_secret";
    private const string Code = "AbCdEfGhIjKlMnOpQrStUvWx";

    static PayTests()
    {
        foreach (var name in new[] { "STORAGE_CONNECTION_STRING", "SENDGRID_API_KEY", "TWILIO_ACCOUNT_SID", "TWILIO_AUTH_TOKEN" })
            Environment.SetEnvironmentVariable(name, null); // this process only: never the live storage
        Environment.SetEnvironmentVariable("APPSTORE_STRIPE_WEBHOOK_SECRET", Secret);
    }

    private sealed class Settings(IWebHostEnvironment env) : PaySettings(env)
    {
        public override Task<string> MapleOfficeKeyAsync() => Task.FromResult(Key);
    }

    /// <summary>Behaves as Stripe does: only an open session expires, and a repeated idempotency key gets the first session.</summary>
    private sealed class FakeStripe : IPayStripe
    {
        public readonly ConcurrentDictionary<string, (StripeSessionState State, string Code, long Cents)> Sessions = new();
        private readonly ConcurrentDictionary<string, string> _keys = new();
        private int _n;
        public volatile bool Down;
        public Action<string>? BeforeExpire;

        public async Task<StripeSessionState> CreateAsync(PayRequest invoice, long cents, string pageUrl, string key, CancellationToken ct)
        {
            await CallAsync();
            if (_keys.TryGetValue(key, out var same)) return Sessions[same].State;
            var id = $"cs_{Interlocked.Increment(ref _n)}";
            _keys[key] = id;
            var s = new StripeSessionState(id, "open", $"https://checkout.stripe.com/c/{id}", DateTime.UtcNow.AddHours(24), null);
            Sessions[id] = (s, invoice.Code, cents);
            return s;
        }

        public async Task<StripeSessionState> GetAsync(string id, CancellationToken ct) { await CallAsync(); return Sessions[id].State; }

        public async Task ExpireAsync(string id, CancellationToken ct)
        {
            await CallAsync();
            BeforeExpire?.Invoke(id);
            var s = Sessions[id];
            if (s.State.Status != "open") throw new StripeException("not open");
            Sessions[id] = (s.State with { Status = "expired", Url = null }, s.Code, s.Cents);
        }

        public PaidSession Pay(string id, long? cents = null)
        {
            var s = Sessions[id];
            Assert.Equal("open", s.State.Status);
            var paid = new PaidSession(id, s.Code, "pi_" + id, cents ?? s.Cents, "cad", new DateTime(2027, 1, 12, 15, 4, 5, DateTimeKind.Utc));
            Sessions[id] = (s.State with { Status = "complete", Url = null, Paid = paid }, s.Code, s.Cents);
            return paid;
        }

        public string[] Open => Sessions.Values.Where(s => s.State.Status == "open").Select(s => s.State.Id).ToArray();

        private async Task CallAsync()
        {
            await Task.Delay(30);
            if (Down) throw new HttpRequestException("Stripe can't be reached.");
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Text)> Lines = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format) =>
            Lines.Enqueue((level, format(state, ex) + ex));
        public void Dispose() { }
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pay-{Guid.NewGuid():N}");
    private readonly FakeStripe _stripe = new();
    private readonly Logs _logs = new();
    private WebApplication _app = null!;
    private HttpClient _office = null!, _client = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        var b = WebApplication.CreateBuilder(new WebApplicationOptions
        { ContentRootPath = _root, ApplicationName = typeof(PayService).Assembly.GetName().Name, EnvironmentName = "Test" });
        b.WebHost.UseUrls("http://127.0.0.1:0");
        b.Logging.ClearProviders().AddProvider(_logs).AddFilter("Microsoft", LogLevel.Warning); // as appsettings.json
        b.Services.AddRazorComponents();
        b.Services.AddAuthorization();
        b.Services.AddSingleton<EmailService>().AddSingleton<UserDirectory>();
        b.Services.AddSingleton<DemoLinkStore>().AddSingleton<TrialSignupService>().AddSingleton<FamilyAppCatalog>();
        b.Services.AddWebsiteAssistant();
        b.Services.AddOnboarding();
        b.Services.AddAppStore(); // with /pay, and the webhook both share
        b.Services.AddSingleton<PaySettings, Settings>();
        b.Services.AddSingleton<IPayStripe>(_stripe);
        _app = b.Build();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapAppStoreEndpoints();
        await _app.StartAsync();

        var at = new Uri(_app.Urls.Single());
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = at };
        _office = new HttpClient { BaseAddress = at };
        _office.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        _office.Dispose();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
        Assert.DoesNotContain(_logs.Lines, l => l.Text.Contains(Code) || l.Text.Contains(Key)); // in every test
    }

    // ---- helpers ----

    private static JsonObject Invoice(long revision = 1, long due = 57775, long through = 0) => new()
    {
        ["revision"] = revision, ["invoiceNumber"] = "INV-00042", ["currency"] = "CAD", ["totalCents"] = 57775, ["amountDueCents"] = due,
        ["includesPaymentsThrough"] = through, ["issueDate"] = "2027-01-05", ["dueDate"] = "2027-02-04", ["language"] = "en",
        ["sellerName"] = "Example <b>Seller</b> Inc.", ["clientName"] = "Example Client Inc.", ["clientEmail"] = "billing@example.com",
    };

    private static JsonObject With(string name, JsonNode? value) { var i = Invoice(); i[name] = value; return i; }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private async Task<(int Status, JsonElement Body)> PutAsync(JsonObject invoice, string code = Code) => await PutAsync(invoice.ToJsonString(), code);

    private async Task<(int Status, JsonElement Body)> PutAsync(string json, string code = Code)
    {
        using var r = await _office.PutAsync($"/api/pay/requests/{code}", Body(json));
        return ((int)r.StatusCode, JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement);
    }

    private async Task<long> PutOkAsync(JsonObject invoice, string code = Code)
    {
        var (status, body) = await PutAsync(invoice, code);
        Assert.True(status is 200 or 201, $"{status} {body}");
        return body.GetProperty("payableCents").GetInt64();
    }

    private async Task<JsonElement> PaymentsAsync(string query = "") =>
        JsonDocument.Parse(await _office.GetStringAsync("/api/pay/payments" + query)).RootElement;

    private async Task<string> PayButtonAsync(string code = Code)
    {
        using var r = await _client.PostAsync($"/pay/{code}/checkout", null);
        Assert.Equal(HttpStatusCode.SeeOther, r.StatusCode);
        return r.Headers.Location!.ToString();
    }

    private static string IdIn(string url) => url.Split('/').Last();

    private async Task<string> PageAsync(string path = "/pay/" + Code) => WebUtility.HtmlDecode(await _client.GetStringAsync(path));

    private async Task<HttpStatusCode> WebhookAsync(PaidSession p, string secret = Secret, string type = "checkout.session.completed",
        string status = "paid", bool ours = true, bool live = true)
    {
        var json = JsonSerializer.Serialize(new
        {
            id = "evt_1", @object = "event", type, livemode = live, created = 1799766245, api_version = ours ? "2020-01-01" : StripeConfiguration.ApiVersion,
            data = new
            {
                @object = new
                {
                    id = p.SessionId, @object = "checkout.session", payment_status = status, status = "complete", amount_total = p.AmountCents, currency = "cad",
                    payment_intent = p.PaymentIntentId, metadata = ours ? new Dictionary<string, string> { [PayStripe.CodeKey] = p.Code } : new() { ["orderRef"] = "MK1" },
                },
            },
        });
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var m = new HttpRequestMessage(HttpMethod.Post, "/api/checkout/webhooks/stripe") { Content = Body(json) };
        m.Headers.Add("Stripe-Signature", $"t={t},v1={EventUtility.ComputeSignature(secret, t.ToString(), json)}");
        using var r = await _client.SendAsync(m);
        return r.StatusCode;
    }

    // ---- MapleOffice ----

    [Fact]
    public async Task Without_the_right_key_nothing_answers()
    {
        foreach (var auth in new[] { null, "Bearer wrong", "Bearer", "Basic " + Key })
        {
            using var m = new HttpRequestMessage(HttpMethod.Get, "/api/pay/payments");
            if (auth is not null) m.Headers.TryAddWithoutValidation("Authorization", auth);
            using var r = await _client.SendAsync(m);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Contains("\"error\":\"key_invalid\"", await r.Content.ReadAsStringAsync());
        }
        using var put = await _client.PutAsync($"/api/pay/requests/{Code}", Body(Invoice().ToJsonString()));
        Assert.Equal(HttpStatusCode.Unauthorized, put.StatusCode);
        using var pdf = await _client.PutAsync($"/api/pay/requests/{Code}/pdf", new ByteArrayContent("%PDF-"u8.ToArray()));
        Assert.Equal(HttpStatusCode.Unauthorized, pdf.StatusCode);
    }

    [Fact]
    public async Task A_new_invoice_is_created_and_answered_as_agreed()
    {
        var (status, b) = await PutAsync(Invoice());
        Assert.Equal(201, status);
        Assert.Equal($$"""{"code":"{{Code}}","payUrl":"https://maplekiosk.ca/pay/{{Code}}","revision":1,"payableCents":57775,"status":"open"}""", b.GetRawText());

        (_, b) = await PutAsync(Invoice(2, due: 0));
        Assert.Equal("settled", b.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvW.")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvWxy")]
    [InlineData("AbCdEfGhIjKlMnOpQrStUvW%C3%A9")]
    public async Task A_bad_code_is_refused(string code) => Assert.Equal(400, (await PutAsync(Invoice(), code)).Status);

    [Fact]
    public async Task Values_that_are_not_allowed_are_refused()
    {
        foreach (var bad in new[]
        {
            With("amountDueCents", 577.75), With("totalCents", 577.75), With("amountDueCents", -1), With("totalCents", -1), With("amountDueCents", 57776),
            With("totalCents", 100_000_000_000), With("amountDueCents", "57775"), With("amountDueCents", null), With("currency", "USD"), With("currency", "cad"),
            With("revision", 0), With("revision", 1.5), With("includesPaymentsThrough", -1), With("includesPaymentsThrough", 1), With("language", "vi"),
            With("issueDate", "2027-02-30"), With("dueDate", "04/02/2027"), With("invoiceNumber", ""), With("invoiceNumber", new string('x', 41)),
            With("sellerName", new string('x', 201)), With("clientName", "a\nb"), With("clientEmail", "nobody"),
        })
        {
            var (status, b) = await PutAsync(bad);
            Assert.True(status == 422, $"{status} for {bad}");
            Assert.NotEqual("", b.GetProperty("message").GetString());
        }
        foreach (var unreadable in new[] { "", "{", "[]", "{\"invoiceNumber\":\"\\ud800\",\"revision\":1}" })
            Assert.Equal(400, (await PutAsync(unreadable)).Status);
        Assert.Equal(413, (await PutAsync(With("sellerName", new string('x', 70_000)))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync("/pay/" + Code)).StatusCode); // nothing was kept
    }

    [Fact]
    public async Task Revisions_only_go_forward()
    {
        Assert.Equal(201, (await PutAsync(Invoice())).Status);
        Assert.Equal(200, (await PutAsync(Invoice())).Status);
        Assert.Equal(409, (await PutAsync(With("clientName", "Another"))).Status);
        Assert.Equal(200, (await PutAsync(Invoice(3, due: 1000))).Status);
        Assert.Equal(409, (await PutAsync(Invoice(2))).Status);
        Assert.Contains("$10.00 CAD", await PageAsync());
    }

    [Fact]
    public async Task Codes_differ_by_case()
    {
        await PutOkAsync(Invoice());
        Assert.Equal(201, (await PutAsync(Invoice(due: 100), Code.ToLowerInvariant())).Status);
        Assert.Contains("$577.75", await PageAsync());
    }

    [Fact]
    public async Task The_pdf_is_checked_replaced_and_shown()
    {
        var url = $"/api/pay/requests/{Code}/pdf";
        async Task<int> Put(byte[] b) { using var r = await _office.PutAsync(url, new ByteArrayContent(b)); return (int)r.StatusCode; }
        Assert.Equal(404, await Put("%PDF-1"u8.ToArray()));
        await PutOkAsync(Invoice());
        Assert.DoesNotContain("PDF", await PageAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/pay/{Code}/pdf")).StatusCode);
        Assert.Equal(422, await Put("<html>"u8.ToArray()));
        Assert.Equal(413, await Put(new byte[5 * 1024 * 1024 + 1]));
        Assert.Equal(204, await Put("%PDF-1"u8.ToArray()));
        Assert.Equal(204, await Put("%PDF-2"u8.ToArray()));
        Assert.Contains("View the invoice (PDF)", await PageAsync());
        using var got = await _client.GetAsync($"/pay/{Code}/pdf");
        Assert.Equal("%PDF-2", await got.Content.ReadAsStringAsync());
        Assert.Equal("application/pdf", got.Content.Headers.ContentType!.MediaType);
        Assert.Equal("inline; filename=\"INV-00042.pdf\"", got.Content.Headers.ContentDisposition!.ToString());
        Assert.Contains("no-store", got.Headers.CacheControl!.ToString());
    }

    // ---- paying ----

    [Fact]
    public async Task A_payment_counts_until_the_invoice_includes_it()
    {
        await PutOkAsync(Invoice());
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(_stripe.Pay(IdIn(await PayButtonAsync()), 50000)));
        var p = (await PaymentsAsync()).GetProperty("payments")[0];
        Assert.Equal(50000, p.GetProperty("amountCents").GetInt64());
        var seq = p.GetProperty("sequence").GetInt64();

        Assert.Equal(7775, await PutOkAsync(Invoice(2))); // MapleOffice didn't know of it yet
        Assert.Equal(7775, await PutOkAsync(Invoice(3, due: 7775, through: seq)));
        Assert.Equal(0, await PutOkAsync(Invoice(4, due: 0, through: seq)));
        Assert.Contains("This invoice is paid. Thank you.", await PageAsync());
        Assert.DoesNotContain("Pay by card", await PageAsync());
        Assert.Contains(_logs.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("expected 57775")); // 50000 wasn't the amount asked
    }

    [Fact]
    public async Task The_same_webhook_twice_is_one_payment()
    {
        await PutOkAsync(Invoice());
        var paid = _stripe.Pay(IdIn(await PayButtonAsync()));
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => WebhookAsync(paid)));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a));
        var payments = (await PaymentsAsync()).GetProperty("payments");
        Assert.Equal(1, payments.GetArrayLength());
        Assert.Equal(["sequence", "code", "invoiceNumber", "amountCents", "currency", "paidAt", "stripePaymentIntentId"], payments[0].EnumerateObject().Select(x => x.Name));
        Assert.EndsWith("Z", payments[0].GetProperty("paidAt").GetString());
        Assert.Equal("CAD", payments[0].GetProperty("currency").GetString());
    }

    [Fact]
    public async Task Webhooks_that_prove_nothing_change_nothing()
    {
        await PutOkAsync(Invoice());
        var paid = _stripe.Pay(IdIn(await PayButtonAsync()));
        Assert.Equal(HttpStatusCode.BadRequest, await WebhookAsync(paid, secret: "whsec_false"));
        using var none = await _client.PostAsync("/api/checkout/webhooks/stripe", Body("{}"));
        Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(paid, status: "unpaid"));
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(paid, ours: false)); // the shop's
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(paid, live: false)); // test money
        Assert.Equal(0, (await PaymentsAsync()).GetProperty("payments").GetArrayLength());
    }

    [Fact]
    public async Task An_expiry_notice_closes_the_session()
    {
        await PutOkAsync(Invoice());
        var id = IdIn(await PayButtonAsync());
        await WebhookAsync(new PaidSession(id, Code, "pi_none", 57775, "cad", DateTime.UtcNow), type: "checkout.session.expired", status: "unpaid");
        _stripe.Down = true; // an open session would have to be asked about
        Assert.Equal(20000, await PutOkAsync(Invoice(2, due: 20000)));
    }

    [Fact]
    public async Task A_payment_that_cannot_be_saved_is_answered_500_so_Stripe_repeats_it()
    {
        await PutOkAsync(Invoice());
        var paid = _stripe.Pay(IdIn(await PayButtonAsync()));
        var db = new SiteDb(Path.Combine(MapleKiosk.Web.Assistant.ChatLog.DataFolder(_app.Services.GetRequiredService<IWebHostEnvironment>()), "maplekiosk.db"));
        await db.ExecAsync("ALTER TABLE pay_payments RENAME TO away", default);
        Assert.Equal(HttpStatusCode.InternalServerError, await WebhookAsync(paid));
        await db.ExecAsync("ALTER TABLE away RENAME TO pay_payments", default);
        Assert.Equal(HttpStatusCode.OK, await WebhookAsync(paid));
        Assert.Equal(1, (await PaymentsAsync()).GetProperty("payments").GetArrayLength());
    }

    [Fact]
    public async Task A_double_click_and_two_browsers_share_one_session()
    {
        await PutOkAsync(Invoice());
        var urls = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PayButtonAsync()));
        Assert.Single(urls.Distinct());
        Assert.Single(_stripe.Sessions);
        await WebhookAsync(_stripe.Pay(IdIn(urls[0])));
        Assert.Equal($"/pay/{Code}", await PayButtonAsync()); // nothing left: no new session
        Assert.Single(_stripe.Sessions);
    }

    [Fact]
    public async Task A_changed_amount_closes_the_open_page()
    {
        await PutOkAsync(Invoice());
        var first = IdIn(await PayButtonAsync());
        Assert.Equal(20000, await PutOkAsync(Invoice(2, due: 20000)));
        Assert.Empty(_stripe.Open);
        var second = IdIn(await PayButtonAsync());
        Assert.NotEqual(first, second);
        Assert.Equal(20000, _stripe.Sessions[second].Cents);
        // The same amount again keeps the page open.
        await PutOkAsync(Invoice(3, due: 20000));
        Assert.Equal(second, IdIn(await PayButtonAsync()));
    }

    [Fact]
    public async Task A_page_paid_just_before_the_change_is_recorded_first()
    {
        await PutOkAsync(Invoice());
        await PayButtonAsync();
        _stripe.BeforeExpire = id => _stripe.Pay(id); // paid between our question and our expiry
        Assert.Equal(0, await PutOkAsync(Invoice(2, due: 20000)));
        Assert.Equal(57775, (await PaymentsAsync()).GetProperty("payments")[0].GetProperty("amountCents").GetInt64());
    }

    [Fact]
    public async Task When_Stripe_is_down_an_open_page_keeps_the_old_invoice()
    {
        await PutOkAsync(Invoice());
        await PayButtonAsync();
        _stripe.Down = true;
        Assert.Equal(500, (await PutAsync(Invoice(2, due: 20000))).Status);
        Assert.Contains("$577.75", await PageAsync());
        Assert.Equal($"/pay/{Code}?error=1", await PayButtonAsync());
        _stripe.Down = false;
        Assert.Equal(20000, await PutOkAsync(Invoice(2, due: 20000)));
    }

    [Fact]
    public async Task Coming_back_proves_nothing_until_Stripe_says_paid()
    {
        await PutOkAsync(Invoice());
        Assert.Contains("We are confirming your payment", await PageAsync($"/pay/{Code}?done=1"));
        var id = IdIn(await PayButtonAsync());
        Assert.Contains("We are confirming your payment", await PageAsync($"/pay/{Code}?done=1"));
        Assert.Equal(0, (await PaymentsAsync()).GetProperty("payments").GetArrayLength());
        var paid = _stripe.Pay(id);
        Assert.Contains("Payment received", await PageAsync($"/pay/{Code}?done=1")); // before any webhook
        await WebhookAsync(paid);
        Assert.Equal(1, (await PaymentsAsync()).GetProperty("payments").GetArrayLength());
    }

    [Fact]
    public async Task The_regular_check_finds_a_payment_no_webhook_told()
    {
        await PutOkAsync(Invoice());
        _stripe.Pay(IdIn(await PayButtonAsync()));
        await _app.Services.GetRequiredService<PayService>().CheckOpenSessionsAsync(default);
        Assert.Equal(1, (await PaymentsAsync()).GetProperty("payments").GetArrayLength());
    }

    [Fact]
    public async Task Payments_are_read_in_parts_while_more_arrive()
    {
        string CodeOf(int i) => $"{i:D24}";
        for (var i = 0; i < 25; i++) await PutOkAsync(Invoice(), CodeOf(i));
        var paying = Task.WhenAll(Enumerable.Range(0, 25).Select(i => WebhookAsync(new PaidSession($"cs_x{i}", CodeOf(i), $"pi_x{i}", 57775, "cad", DateTime.UtcNow))));

        var seen = new List<string>();
        long after = 0;
        for (var idle = false; ;)
        {
            var finished = paying.IsCompleted;
            var page = await PaymentsAsync($"?after={after}&limit=4");
            var rows = page.GetProperty("payments").EnumerateArray().ToList();
            Assert.True(rows.Count <= 4);
            foreach (var r in rows)
            {
                Assert.True(r.GetProperty("sequence").GetInt64() > after);
                after = r.GetProperty("sequence").GetInt64();
                seen.Add(r.GetProperty("code").GetString()!);
            }
            idle = finished && !page.GetProperty("hasMore").GetBoolean();
            if (idle) break;
        }
        await paying;
        Assert.Equal(Enumerable.Range(0, 25).Select(CodeOf), seen.Order());
        foreach (var bad in new[] { "?after=-1", "?after=x", "?limit=0", "?limit=101" })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _office.GetAsync("/api/pay/payments" + bad)).StatusCode);
    }

    // ---- pages ----

    [Fact]
    public async Task The_page_is_private_and_escapes_what_it_shows()
    {
        await PutOkAsync(Invoice());
        using var r = await _client.GetAsync("/pay/" + Code);
        var html = await r.Content.ReadAsStringAsync();
        Assert.Contains("Example &lt;b&gt;Seller", html);
        Assert.Contains("February 4, 2027", html);
        Assert.DoesNotContain("billing@example.com", html);
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain("//", html.Replace("<!DOCTYPE html>", "")); // no address of another site
        Assert.Equal("noindex, nofollow", r.Headers.GetValues("X-Robots-Tag").Single());
        Assert.Equal("no-referrer", r.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
        Assert.Empty(_stripe.Sessions);
    }

    [Fact]
    public async Task In_French_and_below_fifty_cents_without_a_button()
    {
        var fr = Invoice(due: 49);
        fr["language"] = "fr";
        await PutOkAsync(fr);
        var html = await PageAsync();
        Assert.Contains("Montant à payer", html);
        Assert.Contains("4 février 2027", html);
        Assert.DoesNotContain("Payer par carte", html);
        Assert.Equal($"/pay/{Code}", await PayButtonAsync());
        Assert.Empty(_stripe.Sessions);
    }

    [Fact]
    public async Task Unknown_addresses_are_plain_404s_and_a_GET_never_pays()
    {
        await PutOkAsync(Invoice());
        foreach (var path in new[] { "/pay/" + new string('x', 24), "/pay/nope", $"/pay/{Code}/other", $"/pay/{Code}/checkout" })
        {
            using var r = await _client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.Contains("Page not found", await r.Content.ReadAsStringAsync());
            Assert.Equal("no-store", r.Headers.CacheControl!.ToString());
        }
        Assert.Empty(_stripe.Sessions);
        Assert.Contains("Scan the QR code", await PageAsync("/pay"));
    }

    [Fact]
    public async Task Too_many_calls_from_one_address_are_held_back()
    {
        HttpStatusCode last = default;
        for (var i = 0; i < 41; i++) last = (await _client.GetAsync("/pay")).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task Stripe_is_asked_for_one_card_payment_in_Canadian_dollars()
    {
        await Task.CompletedTask;
        var o = PayStripe.Options(new PayRequest(Code, 1, "INV-7", "CAD", 100, 100, 0, "2027-01-01", "2027-01-02", "fr", "S", "C", "c@example.com"), 100, "https://maplekiosk.ca/pay/x");
        Assert.Equal("payment", o.Mode);
        Assert.Equal(["card"], o.PaymentMethodTypes);
        Assert.False(o.AdaptivePricing.Enabled);
        Assert.Equal("fr-CA", o.Locale);
        Assert.Equal("c@example.com", o.CustomerEmail);
        Assert.Equal("https://maplekiosk.ca/pay/x?done=1", o.SuccessUrl);
        Assert.Equal(Code, o.Metadata[PayStripe.CodeKey]);
        Assert.Equal(Code, o.PaymentIntentData.Metadata[PayStripe.CodeKey]);
        var line = Assert.Single(o.LineItems);
        Assert.Equal((100L, "cad", "Facture INV-7"), (line.PriceData.UnitAmount, line.PriceData.Currency, line.PriceData.ProductData.Name));
    }
}
