using System.Net;
using System.Net.Mail;
using MapleKiosk.Web.Assistant;
using MapleKiosk.Web.Assistant.Voice;
using MapleKiosk.Web.Services;

namespace MapleKiosk.Web.Mcp;

/// <summary>How a reply leaves the site. Each returns null when it was accepted, else why not.</summary>
public interface IGuestSender
{
    Task<string?> EmailAsync(string to, string subject, string html, string replyTo);
    Task<string?> SmsAsync(string phone, string text, CancellationToken ct);
}

public sealed class GuestSender(EmailService email, ILogger<GuestSender> logger) : IGuestSender
{
    public Task<string?> EmailAsync(string to, string subject, string html, string replyTo) =>
        email.SendAsync(to, subject, html, replyTo);

    public async Task<string?> SmsAsync(string phone, string text, CancellationToken ct)
    {
        var line = await PhoneHookup.LineNumberAsync();
        if (line is null) return "MapleKiosk's phone line isn't known yet.";
        if (AutoTexts.Recipient(phone, line, await AssistantSettings.StaffPhoneAsync()) is not { } to)
            return "That isn't a Canadian or US number we can text.";
        return await TwilioApi.SendSmsAsync(line, to, text, logger, ct, SmsKind.Team) ? null : "The text was refused (see /admin/sms).";
    }
}

/// <summary>A request the agent can correct: its message is what the agent is told.</summary>
public sealed class GuestInboxException(string message) : Exception(message);

public sealed record GuestReplyOutcome(string Channel, string To, bool AlreadySent, bool Recorded);

/// <summary>
/// The messages guests left (the /contact form, and take_message on the chat, SMS, voice and phone) and the replies to
/// them. Both live on the conversation (<see cref="ChatLog"/>), so /chats shows what an agent answered.
/// <para>A reply only ever goes to the address the guest left on that conversation: the caller can't name a recipient,
/// so text hidden in a guest's message can't make an agent write to someone else.</para>
/// </summary>
public sealed class GuestInbox(ChatLog chats, IGuestSender sender, ILogger<GuestInbox> logger)
{
    public const string Waiting = "waiting", Answered = "answered";
    public const int MaxEmail = 10_000, MaxSms = 600;

    // One reply at a time: an agent's retry sees the first one recorded, and doesn't send it twice.
    private readonly SemaphoreSlim _sending = new(1, 1);

    /// <summary>"waiting" until a reply went out, or someone marked it handled, after the guest's latest message.</summary>
    public static string StatusOf(ChatConversation c)
    {
        var last = c.TakenMessages.Max(m => m.At);
        return c.HandledAt >= last || c.Replies.Any(r => r.Error is null && r.At >= last) ? Answered : Waiting;
    }

    /// <summary>Conversations with a message, newest message first.</summary>
    public async Task<List<ChatConversation>> ListAsync(int days, string? status, CancellationToken ct) =>
        (await chats.ListAsync(days, ct))
            .Where(c => c.TakenMessages.Count > 0 && (status is null || StatusOf(c) == status))
            .OrderByDescending(c => c.TakenMessages.Max(m => m.At)).ToList();

    public async Task<ChatConversation> GetAsync(string id, CancellationToken ct) =>
        await chats.GetAsync(id.Trim().ToLowerInvariant(), ct) is { TakenMessages.Count: > 0 } c
            ? c
            : throw new GuestInboxException("No guest message with that id. Use an id from list_guest_messages.");

    public async Task SetHandledAsync(string id, bool handled, CancellationToken ct)
    {
        var c = await GetAsync(id, ct);
        if (!await chats.SetHandledAsync(c.Id, handled ? DateTimeOffset.UtcNow : null, ct))
            throw new GuestInboxException("It could not be saved. Try again.");
    }

    public async Task<GuestReplyOutcome> ReplyAsync(string id, string? text, string? channel, string? subject, string by, CancellationToken ct)
    {
        text = (text ?? "").Trim();
        if (text.Length == 0) throw new GuestInboxException("The reply is empty.");

        await _sending.WaitAsync(ct);
        try
        {
            var c = await GetAsync(id, ct);
            var email = MailAddress.TryCreate(c.Contact?.Email, out var parsed) ? parsed.Address : null;
            var phone = c.Contact?.Phone;
            channel = string.IsNullOrWhiteSpace(channel) ? (email is not null ? "email" : "sms") : channel.Trim().ToLowerInvariant();
            var to = channel switch
            {
                "email" => email ?? throw new GuestInboxException("This guest left no usable email address" + (phone is null ? "." : "; reply by sms.")),
                "sms" => phone ?? throw new GuestInboxException("This guest left no phone number" + (email is null ? "." : "; reply by email.")),
                _ => throw new GuestInboxException("channel is email or sms."),
            };
            var max = channel == "sms" ? MaxSms : MaxEmail;
            if (text.Length > max) throw new GuestInboxException($"The reply is too long for {channel}: {text.Length} characters, at most {max}.");

            var message = c.TakenMessages.MaxBy(m => m.At)!;
            if (c.Replies.Any(r => r.Error is null && r.At >= message.At && r.Channel == channel && r.Text == text))
                return new(channel, to, AlreadySent: true, Recorded: true);

            ct.ThrowIfCancellationRequested();
            // From here it runs to the end even if the agent hangs up: what was sent must be recorded.
            var error = channel == "email"
                ? await sender.EmailAsync(to, Subject(subject, c.Lang), Html(text, message.Text), ReplyTo(message.Topic))
                : await sender.SmsAsync(to, text, CancellationToken.None);
            var recorded = await chats.AddReplyAsync(c.Id, new GuestReply(channel, to, text, DateTimeOffset.UtcNow, by, error), CancellationToken.None);

            if (error is not null)
            {
                logger.LogWarning("Guest reply on conversation {Id} by {By} failed: {Error}", c.Id, by, error);
                throw new GuestInboxException($"Not sent: {error}");
            }
            logger.LogInformation("Guest reply sent on conversation {Id} by {By} ({Channel}).", c.Id, by, channel);
            return new(channel, to, AlreadySent: false, recorded);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Where the guest's answer goes: a mailbox people read, not the site's no-reply sender.</summary>
    internal static string ReplyTo(string topic) => topic is "support" or "setup" ? "support@maplekiosk.ca" : "sales@maplekiosk.ca";

    internal static string Subject(string? subject, string lang)
    {
        var s = string.Join(' ', (subject ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (s.Length > 0) return s.Length <= 150 ? s : s[..150];
        return lang switch
        {
            "fr" => "Votre message à MapleKiosk",
            "vi" => "Tin nhắn của anh chị gửi MapleKiosk",
            "ru" => "Ваше сообщение для MapleKiosk",
            _ => "Your message to MapleKiosk",
        };
    }

    internal static string Html(string reply, string original) => $"""
        <div style="font-family:Arial,sans-serif;font-size:15px;white-space:pre-wrap">{WebUtility.HtmlEncode(reply)}</div>
        <blockquote style="font-family:Arial,sans-serif;font-size:13px;color:#666;border-left:3px solid #ddd;margin:24px 0 0;padding:4px 12px;white-space:pre-wrap">{WebUtility.HtmlEncode(original)}</blockquote>
        """;
}
