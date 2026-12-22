using System.Net.Http.Headers;
using System.Security;
using System.Text;

namespace MapleKiosk.Web.Assistant.Voice;

/// <summary>
/// The few calls the site makes to Twilio's REST API on the platform account (<see cref="PhoneHookup.CredentialsAsync"/>):
/// send a text, ring a number with a spoken message, and redirect a live call (put it through to a person).
/// Each returns false, logged, when it didn't go — never throws.
/// </summary>
internal static class TwilioApi
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>One SMS from MapleKiosk's number, recorded for the SMS inbox (/admin/sms) as <paramref name="kind"/>.</summary>
    public static async Task<bool> SendSmsAsync(string from, string to, string body, ILogger logger, CancellationToken ct,
        string kind = Services.SmsKind.Reply)
    {
        var error = await PostAsync("Messages.json", new() { ["From"] = from, ["To"] = to, ["Body"] = body }, $"text to {to}", logger, ct);
        if (Services.SmsStore.Current is { } log) await log.AddAsync(false, to, from, body, kind, error is null, error);
        return error is null;
    }

    /// <summary>Rings <paramref name="to"/> from <paramref name="from"/> and says <paramref name="twiml"/>.</summary>
    public static async Task<bool> CallAsync(string from, string to, string twiml, ILogger logger, CancellationToken ct) =>
        await PostAsync("Calls.json", new() { ["From"] = from, ["To"] = to, ["Twiml"] = twiml }, $"call to {to}", logger, ct) is null;

    /// <summary>Replaces what a live call is doing with <paramref name="twiml"/> — the media stream ends, the TwiML runs.</summary>
    public static async Task<bool> RedirectAsync(string callSid, string twiml, ILogger logger, CancellationToken ct) =>
        await PostAsync($"Calls/{Uri.EscapeDataString(callSid)}.json", new() { ["Twiml"] = twiml }, $"redirect of call {callSid}", logger, ct) is null;

    /// <summary>
    /// Put the caller through to <paramref name="person"/>: first the line tells them to hold (in <paramref name="lang"/>;
    /// French then English when it is unknown), then they hear ringing — never silence — while the person's
    /// phone rings (25 s). The person hears <see cref="ScreenTwiml"/> and presses a key to take the call, so a
    /// voicemail that picks up never gets the caller. How it ended goes to <see cref="PhoneHookup.TransferDoneRoute"/>,
    /// which apologises when nobody took it. The person sees MapleKiosk's number, so they know it's a transfer.
    /// </summary>
    public static string DialTwiml(string person, string line, string? lang = null) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response>"
        + HoldTwiml(lang)
        + $"<Dial callerId=\"{SecurityElement.Escape(line)}\" timeout=\"25\" ringTone=\"us\" answerOnBridge=\"true\" "
        + $"method=\"POST\" action=\"{SecurityElement.Escape(PhoneHookup.TransferDoneUrl(lang))}\">"
        + $"<Number method=\"POST\" url=\"{SecurityElement.Escape(PhoneHookup.TransferScreenUrl)}\">{SecurityElement.Escape(person)}</Number></Dial>"
        + "</Response>";

    /// <summary>What the staff phone hears on answering a transfer, before the caller is connected: no key, no caller.</summary>
    public static string ScreenTwiml =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response><Gather numDigits=\"1\" timeout=\"6\">"
        + "<Say language=\"en-US\">MapleKiosk customer on the line. Press 1 to take the call.</Say><Pause length=\"2\"/>"
        + "<Say language=\"en-US\">Press 1 to take the call.</Say></Gather><Hangup/></Response>";

    /// <summary>Whether the person really talked to the caller: answered AND connected (a voicemail or an unanswered
    /// <see cref="ScreenTwiml"/> is answered but never bridged).</summary>
    internal static bool Connected(string? dialStatus, string? bridged) =>
        dialStatus is "completed" or "answered" && !string.Equals(bridged, "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>Nobody took the transfer: sorry, a message was sent to Eric, he will call back soon — in the caller's
    /// language (French then English when unknown) — then hang up.</summary>
    internal static string MissedTwiml(string? lang)
    {
        const string who = AssistantSettings.StaffName;
        const string fr = "<Say language=\"fr-CA\">Désolée, " + who + " ne peut pas répondre pour le moment. Je lui ai déjà envoyé un message. Il vous rappellera bientôt. Merci, au revoir.</Say>";
        const string en = "<Say language=\"en-US\">I'm sorry, " + who + " can't pick up the phone right now. I have already sent him a message. He will call you back soon. Thank you, goodbye.</Say>";
        const string vi = "<Say voice=\"Google.vi-VN-Standard-A\" language=\"vi-VN\">Xin lỗi anh chị, hiện tại anh " + who + " không nghe máy được. Em đã gửi tin nhắn cho anh " + who + " rồi. Anh ấy sẽ gọi lại sớm. Cảm ơn anh chị, xin chào.</Say>";
        const string ru = "<Say voice=\"Google.ru-RU-Standard-A\" language=\"ru-RU\">Извините, Эрик сейчас не может ответить. Я уже отправила ему сообщение. Он скоро вам перезвонит. Спасибо, до свидания.</Say>";
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response>"
            + lang switch { "en" => en, "fr" => fr, "vi" => vi, "ru" => ru, _ => fr + en }
            + "<Hangup/></Response>";
    }

    private const string HoldFr = "<Say language=\"fr-CA\">Un instant, s'il vous plaît. Je transfère votre appel.</Say>";
    private const string HoldEn = "<Say language=\"en-US\">Please wait a moment. I'm transferring your call.</Say>";

    // Polly has no Vietnamese: Google's voices do both.
    private const string HoldVi = "<Say voice=\"Google.vi-VN-Standard-A\" language=\"vi-VN\">Anh chị vui lòng chờ một chút. Em đang chuyển cuộc gọi.</Say>";
    private const string HoldRu = "<Say voice=\"Google.ru-RU-Standard-A\" language=\"ru-RU\">Пожалуйста, подождите. Я перевожу ваш звонок.</Say>";

    /// <summary>"Please wait a moment, I'm transferring your call", in the caller's language (French then English when unknown).</summary>
    internal static string HoldTwiml(string? lang) => lang switch
    {
        "en" => HoldEn,
        "fr" => HoldFr,
        "vi" => HoldVi,
        "ru" => HoldRu,
        _ => HoldFr + HoldEn,
    };

    /// <summary>A message read out twice to the person who picks up, then hang up.</summary>
    public static string AnnounceTwiml(string text) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Response>"
        + $"<Say language=\"en-US\">{SecurityElement.Escape(text)}</Say><Pause length=\"1\"/>"
        + $"<Say language=\"en-US\">Again: {SecurityElement.Escape(text)}</Say><Hangup/></Response>";

    /// <summary>Null when Twilio accepted it; otherwise why not (also logged).</summary>
    private static async Task<string?> PostAsync(string path, Dictionary<string, string> form, string what, ILogger logger,
        CancellationToken ct)
    {
        if (await PhoneHookup.CredentialsAsync() is not { } creds)
        {
            logger.LogError("Twilio: no {What} — no Twilio/AccountSid or Twilio/AuthToken in the keyvalue table.", what);
            return "Twilio account not set";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(creds.Sid)}/{path}")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{creds.Sid}:{creds.Token}")));

        try
        {
            using var response = await Http.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Twilio: {What} accepted.", what);
                return null;
            }
            var body = await response.Content.ReadAsStringAsync(ct);
            logger.LogError("Twilio: refused the {What} ({Status}): {Body}", what, (int)response.StatusCode, body);
            return $"Twilio refused it ({(int)response.StatusCode}): {(body.Length <= 300 ? body : body[..300])}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Twilio: the {What} failed.", what);
            return ex.Message;
        }
    }
}
