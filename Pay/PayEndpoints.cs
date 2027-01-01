using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Components;
using MapleKiosk.Web.Services;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MapleKiosk.Web.Pay;

/// <summary>
/// Paying an invoice online. <c>/api/pay</c> is for MapleOffice, which sends its invoices and reads the payments (this site
/// never calls it); <c>/pay/{code}</c> is for the client who scans the invoice's QR code. Stripe's notices come in on the
/// shop's webhook (Shop/AppStoreEndpoints), on the same account. The code in the address is the only secret a client has: it stays out of logs, caches, search engines and referrers.
/// </summary>
public static class PayEndpoints
{
    /// <summary>The address printed on invoices: never www, never the host a request came in on.</summary>
    private const string PublicRoot = "https://maplekiosk.ca";
    private const int MaxJsonBytes = 64 * 1024;
    private const int MaxPdfBytes = 5 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IServiceCollection AddPay(this IServiceCollection services) => services
        .AddSingleton<PaySettings>()
        .AddSingleton<IPayStripe, PayStripe>()
        .AddSingleton(sp => new PayStore(new SiteDb(Path.Combine(DataFolder(sp), "maplekiosk.db"))))
        .AddSingleton(sp => new PayPdfs(Path.Combine(DataFolder(sp), "pay-pdf")))
        .AddSingleton<PayService>()
        .AddSingleton<PayLimits>()
        .AddHostedService<PaySweeper>();

    private static string DataFolder(IServiceProvider sp) => ChatLog.DataFolder(sp.GetRequiredService<IWebHostEnvironment>());

    public static void MapPay(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/pay").AllowAnonymous().DisableAntiforgery().AddEndpointFilter(ApiErrorsAsync);
        var office = api.MapGroup("").AddEndpointFilter(MapleOfficeOnlyAsync);
        office.MapPut("/requests/{code}", PutRequestAsync);
        office.MapPut("/requests/{code}/pdf", PutPdfAsync);
        office.MapGet("/payments", PaymentsAsync);

        var pages = app.MapGroup("/pay").AllowAnonymous().DisableAntiforgery().AddEndpointFilter(PageAsync);
        string[] read = ["GET", "HEAD"];
        pages.MapMethods("", read, (HttpContext http) => Page(new() { Kind = PayPageKind.Start }));
        pages.MapMethods("/{code}", read, InvoiceAsync);
        pages.MapMethods("/{code}/pdf", read, PdfAsync);
        // Only a POST starts a payment: mail programs and scanners open links by themselves.
        pages.MapPost("/{code}/checkout", CheckoutAsync);
        // Anything else under /pay gets the same plain 404, not the site's (which loads the chat and outside fonts).
        pages.Map("/{**rest}", () => NotFound());
    }

    // ---- MapleOffice ----

    private static async Task<IResult> PutRequestAsync(string code, HttpContext http, PayService pay)
    {
        RequireCode(code);
        var invoice = PayRequestReader.Read(code, await BodyAsync(http, MaxJsonBytes));
        // Not the request's own token: a caller that hangs up must not stop the work between Stripe and the database.
        var saved = await pay.PutAsync(invoice, CancellationToken.None);
        return Results.Json(new
        {
            code,
            payUrl = $"{PublicRoot}/pay/{code}",
            revision = saved.Invoice.Revision,
            payableCents = saved.PayableCents,
            status = saved.PayableCents == 0 ? "settled" : "open",
        }, Json, statusCode: saved.Created ? 201 : 200);
    }

    private static async Task<IResult> PutPdfAsync(string code, HttpContext http, PayStore store, PayPdfs pdfs, CancellationToken ct)
    {
        RequireCode(code);
        if (await store.GetAsync(code, ct) is null) throw new PayError(404, "code_unknown", "There is no invoice with this code.");
        var pdf = await BodyAsync(http, MaxPdfBytes);
        if (!pdf.AsSpan().StartsWith("%PDF-"u8)) throw new PayError(422, "pdf_invalid", "The body must be a PDF file.");
        await pdfs.SaveAsync(code, pdf);
        return Results.NoContent();
    }

    private static async Task<IResult> PaymentsAsync(HttpContext http, PayStore store, CancellationToken ct)
    {
        var after = Query(http, "after", 0);
        var limit = Query(http, "limit", 100);
        if (after < 0) throw new PayError(422, "after_invalid", "after must be a whole number from 0.");
        if (limit is < 1 or > 100) throw new PayError(422, "limit_invalid", "limit must be a whole number from 1 to 100.");

        var found = await store.PaymentsAsync(after, (int)limit + 1, ct);
        return Results.Json(new { payments = found.Take((int)limit), hasMore = found.Count > limit }, Json);
    }

    private static long Query(HttpContext http, string name, long unset) =>
        !http.Request.Query.TryGetValue(name, out var v) ? unset
        : long.TryParse(v.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n
        : throw new PayError(422, $"{name}_invalid", $"{name} must be a whole number.");

    private static void RequireCode(string code)
    {
        if (!PayCode.IsValid(code)) throw new PayError(400, "code_invalid", "The code must be 24 characters from A-Z a-z 0-9 - _.");
    }

    private static async ValueTask<object?> MapleOfficeOnlyAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var services = http.RequestServices;
        var limits = services.GetRequiredService<PayLimits>();
        var expected = await services.GetRequiredService<PaySettings>().MapleOfficeKeyAsync();
        // Our fault, so a 500: MapleOffice never repeats a call after a 401.
        if (expected.Length == 0) throw new InvalidOperationException("Pay: the MapleOffice key is missing or shorter than 32 bytes.");

        var header = http.Request.Headers.Authorization.ToString();
        var sent = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : "";
        // Hashed first, so the comparison takes the same time whatever the length sent.
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(sent)), SHA256.HashData(Encoding.UTF8.GetBytes(expected))))
        {
            if (limits.WrongKey(http)) throw TooMany();
            throw new PayError(401, "key_invalid", "The Authorization header must carry the MapleOffice key.");
        }
        if (limits.Office(http)) throw TooMany();
        return await next(ctx);
    }

    private static PayError TooMany() => new(429, "too_many_calls", "Too many calls. Try again in a minute.");

    private static async ValueTask<object?> ApiErrorsAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        try
        {
            if (NeedsHttps(http)) throw new PayError(400, "https_required", "Call this address with https.");
            return await next(ctx);
        }
        catch (PayError e)
        {
            return Results.Json(new { error = e.Error, message = e.Message }, Json, statusCode: e.Status);
        }
        catch (BadHttpRequestException e)
        {
            return Results.Json(new { error = "request_invalid", message = "The request could not be read." }, Json, statusCode: e.StatusCode);
        }
        catch (Exception e) when (!http.RequestAborted.IsCancellationRequested)
        {
            Log(http).LogError(e, "Pay: an API call failed.");
            return Results.Json(new { error = "server_error", message = "Something went wrong here. Try again." }, Json, statusCode: 500);
        }
    }

    private static async Task<byte[]> BodyAsync(HttpContext http, int max)
    {
        var tooLarge = new PayError(413, "body_too_large", $"The body must be {max} bytes at most.");
        if (http.Request.ContentLength > max) throw tooLarge;
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await http.Request.Body.ReadAsync(buffer, http.RequestAborted)) > 0)
        {
            if (body.Length + n > max) throw tooLarge;
            body.Write(buffer, 0, n);
        }
        return body.ToArray();
    }

    // ---- the client's pages ----

    private static async Task<IResult> InvoiceAsync(string code, HttpContext http, PayService pay, PayStore store, PayPdfs pdfs, CancellationToken ct)
    {
        if (await FindAsync(code, store, ct) is not { } invoice) return NotFound();
        var returned = http.Request.Query["done"] == "1";
        var received = returned && await pay.ReturnedAsync(code, ct);
        return Page(new()
        {
            Kind = PayPageKind.Invoice,
            Invoice = invoice,
            PayableCents = await store.PayableAsync(invoice, ct),
            HasPdf = pdfs.Has(code),
            Received = received,
            Confirming = returned && !received,
            Failed = http.Request.Query["error"] == "1",
        });
    }

    private static async Task<IResult> CheckoutAsync(string code, HttpContext http, PayService pay, PayStore store, IWebHostEnvironment env, CancellationToken ct)
    {
        if (await FindAsync(code, store, ct) is null) return NotFound();
        string next;
        try
        {
            var root = env.IsDevelopment() ? $"{http.Request.Scheme}://{http.Request.Host}" : PublicRoot;
            next = await pay.CheckoutAsync(code, $"{root}/pay/{code}", CancellationToken.None) ?? $"/pay/{code}";
        }
        catch (Exception ex)
        {
            Log(http).LogError(ex, "Pay: no Stripe page could be opened for {Code}.", PayCode.Mask(code));
            next = $"/pay/{code}?error=1";
        }
        http.Response.Headers.Location = next;
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static async Task<IResult> PdfAsync(string code, HttpContext http, PayStore store, PayPdfs pdfs, CancellationToken ct)
    {
        if (await FindAsync(code, store, ct) is not { } invoice || pdfs.Open(code) is not { } pdf) return NotFound();
        var name = new string(invoice.InvoiceNumber.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());
        http.Response.Headers.ContentDisposition = $"inline; filename=\"{name}.pdf\"";
        return Results.Stream(pdf, "application/pdf");
    }

    private static async Task<PayRequest?> FindAsync(string code, PayStore store, CancellationToken ct) =>
        PayCode.IsValid(code) ? await store.GetAsync(code, ct) : null;

    private static async ValueTask<object?> PageAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var h = http.Response.Headers;
        h["X-Robots-Tag"] = "noindex, nofollow";
        h["Referrer-Policy"] = "no-referrer";
        h.CacheControl = "no-store";
        h.XContentTypeOptions = "nosniff";
        // Nothing from other sites, and no script at all. Posting the form leads to Stripe's page.
        h.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; img-src 'self' data:; form-action 'self' https:; base-uri 'none'; frame-ancestors 'none'";

        if (NeedsHttps(http))
            return Results.Redirect($"https://{http.Request.Host}{http.Request.Path}{http.Request.QueryString}", permanent: true, preserveMethod: true);
        if (http.RequestServices.GetRequiredService<PayLimits>().Client(http)) return Page(new() { Kind = PayPageKind.TooMany }, 429);
        try { return await next(ctx); }
        catch (Exception e) when (!http.RequestAborted.IsCancellationRequested)
        {
            // Not left to the site's error page, which loads the chat and outside fonts.
            Log(http).LogError(e, "Pay: a page failed.");
            return Page(new() { Kind = PayPageKind.Error }, 500);
        }
    }

    private static IResult NotFound() => Page(new() { Kind = PayPageKind.NotFound }, 404);

    private static IResult Page(PayPageModel model, int status = 200) =>
        new RazorComponentResult<PayPage>(new Dictionary<string, object?> { ["Model"] = model }) { StatusCode = status };

    private static bool NeedsHttps(HttpContext http) =>
        !http.Request.IsHttps && http.RequestServices.GetRequiredService<IWebHostEnvironment>().IsProduction();

    private static ILogger Log(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("MapleKiosk.Pay");
}

public enum PayPageKind { Start, Invoice, NotFound, TooMany, Error }

public sealed class PayPageModel
{
    public PayPageKind Kind { get; init; }
    public PayRequest? Invoice { get; init; }
    public long PayableCents { get; init; }
    public bool HasPdf { get; init; }
    public bool Received { get; init; }
    public bool Confirming { get; init; }
    public bool Failed { get; init; }
}

/// <summary>How often one address may call, per minute and per day.</summary>
public sealed class PayLimits
{
    private readonly VisitorLimiter _clients = new(), _office = new(), _wrongKeys = new();

    public bool Client(HttpContext http) => _clients.OverLimit(AssistantEndpoints.Visitor(http), 40, 2000, int.MaxValue);
    public bool Office(HttpContext http) => _office.OverLimit(AssistantEndpoints.Visitor(http), 300, 50_000, int.MaxValue);
    public bool WrongKey(HttpContext http) => _wrongKeys.OverLimit(AssistantEndpoints.Visitor(http), 20, 500, int.MaxValue);
}

/// <summary>The invoices' PDFs, as files: the database is copied every night and kept 30 times, and MapleOffice can send a PDF again.</summary>
public sealed class PayPdfs(string folder)
{
    // The code's hash, not the code: it is a secret, and differs only by case on a disk that may ignore it.
    private string PathOf(string code) => Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) + ".pdf");

    public bool Has(string code) => File.Exists(PathOf(code));

    public Stream? Open(string code)
    {
        try { return new FileStream(PathOf(code), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public async Task SaveAsync(string code, byte[] pdf)
    {
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, pdf);
            File.Move(temp, PathOf(code), overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
