using System.Text.Json;
using KVault.Client;
using MapleKiosk.Web.Services;

namespace MapleKiosk.Web.Assistant;

/// <summary>
/// The voice agent's Gemini key, model and voice, from KVault (kvault.maplekiosk.ca). The site keeps one thing: its
/// vault token (row Assistant/KVaultToken, else env KVAULT_TOKEN; the address is KVAULT_URL when it isn't the usual
/// one). It uses the profile <c>voice-live</c>, else the first live-voice profile the token is granted; the voice name
/// is <c>"voice"</c> in the profile's default parameters. Changes in KVault reach the site within five minutes, and a
/// KVault outage keeps the last profile fetched.
/// </summary>
public static class VoiceVault
{
    public const string PreferredAlias = "voice-live";
    public const string DefaultUrl = "https://kvault.maplekiosk.ca";
    private const string TokenRow = "KVaultToken";

    private static readonly object Lock = new();
    private static (string Url, string Token, KVaultClient Client)? _client;
    private static string? _alias;

    /// <summary>The site's vault token; "" when none is set.</summary>
    public static async Task<string> TokenAsync()
    {
        var own = await KeyValueTable.ReadAsync(AssistantSettings.Partition, TokenRow);
        return own != "" ? own : Environment.GetEnvironmentVariable("KVAULT_TOKEN")?.Trim() ?? "";
    }

    /// <summary>Saves the token; null removes it.</summary>
    public static Task SaveTokenAsync(string? token) => KeyValueTable.WriteAsync(AssistantSettings.Partition, TokenRow, token);

    /// <summary>The setup behind <paramref name="token"/>. Never throws: without a key, <see cref="VoiceSetup.Problem"/> says why.</summary>
    /// <param name="refresh">Ask KVault now instead of using the profile in memory.</param>
    public static async Task<VoiceSetup> ReadAsync(string token, bool refresh = false, CancellationToken ct = default)
    {
        try
        {
            var url = Environment.GetEnvironmentVariable("KVAULT_URL")?.Trim() is { Length: > 0 } u ? u : DefaultUrl;
            return await ReadAsync(ClientFor(url, token), refresh, ct);
        }
        catch (Exception ex) when (ex is KVaultException or UriFormatException or FormatException)
        {
            return Failed(ex.Message);
        }
    }

    internal static async Task<VoiceSetup> ReadAsync(KVaultClient vault, bool refresh, CancellationToken ct)
    {
        var alias = refresh ? null : _alias;
        if (alias is null)
        {
            var live = (await vault.ListProfilesAsync(ct)).Where(p => p.Capability == "live").Select(p => p.Alias).ToList();
            alias = live.Contains(PreferredAlias) ? PreferredAlias : live.FirstOrDefault();
            if (alias is null) return Failed("This token isn't granted a live-voice profile in KVault.");
            _alias = alias;
        }

        LlmProfile profile;
        try
        {
            profile = refresh ? await vault.RefreshAsync(alias, ct) : await vault.GetProfileAsync(alias, ct);
        }
        catch (KVaultException ex) when (ex.Status is not null && (int)ex.Status < 500)
        {
            _alias = null; // renamed or no longer granted: look for a live profile again next time
            throw;
        }
        return FromProfile(profile);
    }

    internal static VoiceSetup FromProfile(LlmProfile p)
    {
        if (p.Provider != "gemini") return Failed($"The KVault profile “{p.Alias}” is for {p.Provider}; the voice assistant needs Gemini.");
        var voice = p.Defaults is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("voice", out var v)
                    && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } name
            ? name : AssistantSettings.DefaultGeminiVoice;
        return new VoiceSetup(p.ApiKey, p.Model, voice);
    }

    private static VoiceSetup Failed(string why) => new("", AssistantSettings.DefaultGeminiModel, AssistantSettings.DefaultGeminiVoice, why);

    // One client per token, so its memory of the profile lasts; a new token starts clean.
    private static KVaultClient ClientFor(string url, string token)
    {
        lock (Lock)
        {
            if (_client is { } c && c.Url == url && c.Token == token) return c.Client;
            // 5 s: a phone call is waiting (Twilio gives the webhook 15).
            var client = new KVaultClient(new KVaultClientOptions { BaseUrl = new(url), Token = token, Timeout = TimeSpan.FromSeconds(5) });
            _client = (url, token, client);
            _alias = null;
            return client;
        }
    }
}
