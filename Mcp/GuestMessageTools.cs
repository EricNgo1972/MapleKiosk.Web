using System.ComponentModel;
using System.Security.Claims;
using MapleKiosk.Web.Assistant;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MapleKiosk.Web.Mcp;

public sealed record GuestMessageSummary(string Id, DateTimeOffset At, string Status, bool Urgent, string Topic, string Name,
    string? Business, string? Email, string? Phone, string Language, string Source, string Message);

public sealed record GuestMessageList(int Total, IReadOnlyList<GuestMessageSummary> Messages);

public sealed record GuestMessageDetail(string Id, string Status, GuestContact? Contact, string Language, string Source,
    IReadOnlyList<GuestMessage> Messages, IReadOnlyList<GuestReply> Replies, string? Summary, IReadOnlyList<ChatLine> Transcript,
    bool TranscriptCut, string Page);

/// <summary>The tools of /mcp. Reading and answering only: nothing here deletes, or writes to an address the guest didn't leave.</summary>
[McpServerToolType]
public sealed class GuestMessageTools(GuestInbox inbox, ChatLog chats, IHttpContextAccessor http)
{
    private const int MaxLines = 100;
    private const string IdHelp = "The message's id from list_guest_messages.";

    [McpServerTool(Name = "list_guest_messages", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Messages guests left for MapleKiosk (contact form, website chat, SMS, voice, phone), newest first: who, how to reach them, " +
                 "what they wrote, and whether someone answered.")]
    public Task<GuestMessageList> List(
        [Description("waiting (default: nobody answered yet), answered, or all.")] string status = GuestInbox.Waiting,
        [Description("How far back, in days (1-365).")] int days = 30,
        [Description("At most this many (1-100).")] int limit = 25,
        CancellationToken ct = default) => Run(async () =>
    {
        var wanted = status.Trim().ToLowerInvariant() switch
        {
            "all" => null,
            GuestInbox.Waiting => GuestInbox.Waiting,
            GuestInbox.Answered => GuestInbox.Answered,
            _ => throw new GuestInboxException("status is waiting, answered or all."),
        };
        var found = await inbox.ListAsync(Math.Clamp(days, 1, 365), wanted, ct);
        return new GuestMessageList(found.Count, found.Take(Math.Clamp(limit, 1, 100)).Select(c =>
        {
            var m = c.TakenMessages.MaxBy(x => x.At)!;
            return new GuestMessageSummary(c.Id, m.At, GuestInbox.StatusOf(c), m.Urgent, m.Topic, c.Contact?.Name ?? "Guest",
                c.Contact?.Business, c.Contact?.Email, c.Contact?.Phone, c.Lang, Source(c), m.Text);
        }).ToList());
    });

    [McpServerTool(Name = "get_guest_message", ReadOnly = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("One guest's message in full: contact, every message they left, the replies already sent, and the conversation around it. Read it before replying.")]
    public Task<GuestMessageDetail> Get([Description(IdHelp)] string id, CancellationToken ct = default) => Run(async () =>
    {
        var c = await inbox.GetAsync(id, ct);
        var lines = await chats.MessagesAsync(c.Id, ct);
        return new GuestMessageDetail(c.Id, GuestInbox.StatusOf(c), c.Contact, c.Lang, Source(c), c.TakenMessages, c.Replies, c.Summary,
            lines.TakeLast(MaxLines).ToList(), lines.Count > MaxLines, Services.SiteHost.Root + "chats/" + c.Id);
    });

    [McpServerTool(Name = "reply_to_guest", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("Send a reply to the guest, as MapleKiosk, at the email or phone they left. It goes out at once and can't be taken back. " +
                 "Write in the guest's language. Their answer to an email goes to the sales@ or support@ mailbox, not here. " +
                 "Repeating the same text for the same message does not send it twice.")]
    public Task<string> Reply(
        [Description(IdHelp)] string id,
        [Description("The reply, plain text, with greeting and signature. At most 600 characters by sms.")] string text,
        [Description("email or sms. Blank: email when they left one, otherwise sms.")] string? channel = null,
        [Description("Email subject. Blank: \"Your message to MapleKiosk\" in the guest's language.")] string? subject = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var by = http.HttpContext?.User.FindFirst(ClaimTypes.Email)?.Value ?? "agent";
        var r = await inbox.ReplyAsync(id, text, channel, subject, by, ct);
        return r.AlreadySent ? $"Already sent earlier by {r.Channel} to {r.To}; not sent again."
            : $"Sent by {r.Channel} to {r.To}." + (r.Recorded ? "" : " It could not be recorded, so the message still shows as waiting: do not send it again.");
    });

    [McpServerTool(Name = "mark_guest_message_handled", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Take a message off the waiting list without replying (answered by phone, spam, a test), or put it back.")]
    public Task<string> MarkHandled([Description(IdHelp)] string id,
        [Description("false puts it back on the waiting list.")] bool handled = true, CancellationToken ct = default) => Run(async () =>
    {
        await inbox.SetHandledAsync(id, handled, ct);
        return handled ? "Marked handled." : "No longer marked handled.";
    });

    private static string Source(ChatConversation c) =>
        c.LastPage == CustomerMessageTool.ContactPage ? "Contact form" : ChatChannel.Label(ChatChannel.Of(c));

    // Only these messages are written for the agent; any other exception stays a generic error.
    private static async Task<T> Run<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (GuestInboxException ex) { throw new McpException(ex.Message); }
    }
}
