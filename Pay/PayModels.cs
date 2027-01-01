using System.Globalization;
using System.Net.Mail;
using System.Text.Json;

namespace MapleKiosk.Web.Pay;

/// <summary>An invoice as MapleOffice sent it. Amounts are whole cents, taxes included.</summary>
public sealed record PayRequest(
    string Code, long Revision, string InvoiceNumber, string Currency, long TotalCents, long AmountDueCents,
    long IncludesPaymentsThrough, string IssueDate, string DueDate, string Language, string SellerName,
    string ClientName, string? ClientEmail);

/// <summary>A payment Stripe collected. <see cref="Sequence"/> is one increasing number across all invoices.</summary>
public sealed record PayPayment(
    long Sequence, string Code, string InvoiceNumber, long AmountCents, string Currency, string PaidAt, string StripePaymentIntentId);

/// <summary>A Stripe page opened for an invoice; <see cref="Status"/> is one of <see cref="PaySessionStatus"/>.</summary>
public sealed record PaySession(long N, string SessionId, string Code, long Revision, long AmountCents, string Status);

public static class PaySessionStatus
{
    public const string Open = "open", Paid = "paid", Expired = "expired";
}

/// <summary>An answer other than success: the HTTP status, and the body's <c>error</c> and <c>message</c>.</summary>
public sealed class PayError(int status, string error, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Error { get; } = error;
}

public static class PayCode
{
    public static bool IsValid(string? code) =>
        code is { Length: 24 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>For the logs: the whole code opens the invoice, so it is never written there.</summary>
    public static string Mask(string code) => code.Length > 4 ? code[..4] + "…" : "…";
}

/// <summary>Reads the JSON of <c>PUT /api/pay/requests/{code}</c>: 400 when it isn't a JSON object, 422 when a value isn't allowed.</summary>
public static class PayRequestReader
{
    /// <summary>Stripe's own ceiling for one charge: $999,999.99.</summary>
    public const long MaxCents = 99_999_999;

    public static PayRequest Read(string code, ReadOnlyMemory<byte> body)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException) { throw Unreadable(); }
        using (doc)
        {
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object) throw Unreadable();

            var revision = Whole(o, "revision", "revision_invalid", 1, long.MaxValue, "revision must be a whole number from 1.");
            var number = Text(o, "invoiceNumber", "invoice_number_invalid", 40);
            if (Raw(o, "currency") != "CAD") throw Invalid("currency_invalid", "currency must be CAD.");
            var total = Whole(o, "totalCents", "total_invalid", 0, MaxCents, $"totalCents must be a whole number of cents from 0 to {MaxCents}.");
            var due = Whole(o, "amountDueCents", "amount_due_invalid", 0, total, "amountDueCents must be between 0 and totalCents.");
            var through = Whole(o, "includesPaymentsThrough", "includes_payments_through_invalid", 0, long.MaxValue,
                "includesPaymentsThrough must be a whole number from 0.");
            var issued = Date(o, "issueDate", "issue_date_invalid");
            var dueDate = Date(o, "dueDate", "due_date_invalid");
            var language = Raw(o, "language");
            if (language is not ("fr" or "en")) throw Invalid("language_invalid", "language must be fr or en.");
            var seller = Text(o, "sellerName", "seller_name_invalid", 200);
            var client = Text(o, "clientName", "client_name_invalid", 200);

            return new PayRequest(code, revision, number, "CAD", total, due, through, issued, dueDate, language, seller, client, Email(o));
        }
    }

    private static PayError Unreadable() => new(400, "json_invalid", "The body must be a JSON object in UTF-8.");
    private static PayError Invalid(string error, string message) => new(422, error, message);

    // An escaped half of a surrogate pair ("\ud800") parses as JSON but can't be read as text.
    private static string? Raw(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        try { return v.GetString(); }
        catch (InvalidOperationException) { throw Unreadable(); }
    }

    private static long Whole(JsonElement o, string name, string error, long min, long max, string message) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= min && n <= max
            ? n : throw Invalid(error, message);

    private static string Text(JsonElement o, string name, string error, int max) =>
        Raw(o, name) is { } s && !string.IsNullOrWhiteSpace(s) && s.Length <= max && !s.Any(char.IsControl)
            ? s : throw Invalid(error, $"{name} must be 1 to {max} characters of plain text.");

    private static string Date(JsonElement o, string name, string error) =>
        Raw(o, name) is { } s && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            ? s : throw Invalid(error, $"{name} must be a date written YYYY-MM-DD.");

    private static string? Email(JsonElement o)
    {
        if (!o.TryGetProperty("clientEmail", out var v) || v.ValueKind == JsonValueKind.Null) return null;
        var s = Raw(o, "clientEmail");
        if (s is "") return null;
        return s is { Length: <= 254 } && MailAddress.TryCreate(s, out var m) && m.Address == s
            ? s : throw Invalid("client_email_invalid", "clientEmail must be an email address.");
    }
}
