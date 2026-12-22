using MapleKiosk.Web.Services;

namespace MapleKiosk.Web.Assistant;

/// <summary>The assistant's language model, as resolved (or as an admin is editing it).</summary>
public sealed record LlmSetup(string Provider, string Endpoint, string Model, string ApiKey);

/// <summary>The voice agent's Gemini Live setup.</summary>
public sealed record VoiceSetup(string GeminiApiKey, string Model, string Voice);

/// <summary>
/// What an admin sets for the assistant on /admin/assistant, kept in the shared keyvalue table under the
/// partition <c>Assistant</c> (rows LlmProvider, LlmEndpoint, LlmModel, LlmApiKey, GeminiApiKey, GeminiModel,
/// GeminiVoice, Knowledge). The site's own rows win; anything left blank falls back to env vars
/// (LLM_*, GEMINI_API_KEY) and then to the platform's shared LLM-AzureOpenAI rows, so the assistant works
/// before anyone opens the page.
/// </summary>
public static class AssistantSettings
{
    public const string Partition = "Assistant";
    private const string SharedLlm = "LLM-AzureOpenAI";

    public const string DefaultGeminiModel = "gemini-3.8-live";
    public const string DefaultGeminiVoice = "Aoede";

    /// <summary>Providers the factory knows, as the admin picks them.</summary>
    public static readonly string[] Providers = { "AzureOpenAI", "OpenAI", "Gemini", "Anthropic", "OpenRouter", "OpenAICompatible" };

    /// <summary>Who gets customers' messages and chat leads until the team has one person per topic.</summary>
    public const string DefaultMessageInbox = "ericngo0305@gmail.com";

    /// <summary>The person in charge: row Assistant/MessageInbox (/admin/assistant), else the default.</summary>
    public static async Task<string> MessageInboxAsync()
    {
        var own = (await KeyValueTable.ReadAsync(Partition, "MessageInbox")).Trim();
        return own == "" ? DefaultMessageInbox : own;
    }

    /// <summary>Saves the person in charge; blank goes back to the default.</summary>
    public static Task SaveMessageInboxAsync(string inbox) =>
        KeyValueTable.WriteAsync(Partition, "MessageInbox", inbox.Trim());

    /// <summary>The assistant's name when /admin/assistant sets none.</summary>
    public const string DefaultAgentName = "Lisa";

    /// <summary>Who the staff phone belongs to: the name a caller hears when nobody picks up a transfer.</summary>
    public const string StaffName = "Eric";

    private static string? _agentName;
    private static DateTime _agentNameAtUtc;

    /// <summary>The assistant's name: row Assistant/AgentName (/admin/assistant), else <see cref="DefaultAgentName"/>.
    /// Kept for a minute: the chat bubble on every page asks for it.</summary>
    public static async Task<string> AgentNameAsync()
    {
        if (_agentName is { } cached && DateTime.UtcNow - _agentNameAtUtc < TimeSpan.FromMinutes(1)) return cached;
        var own = (await KeyValueTable.ReadAsync(Partition, "AgentName")).Trim();
        _agentNameAtUtc = DateTime.UtcNow;
        return _agentName = own == "" ? DefaultAgentName : own;
    }

    /// <summary>Saves the assistant's name; blank (or the default) goes back to the default.</summary>
    public static async Task SaveAgentNameAsync(string name)
    {
        var n = name.Trim();
        if (n.Length > 40) n = n[..40];
        await KeyValueTable.WriteAsync(Partition, "AgentName", n == DefaultAgentName ? "" : n);
        _agentName = null;
    }

    /// <summary>Text written for "Lisa" (and the Russian "Лиза"), with the assistant's actual name.</summary>
    public static string Named(string text, string name) =>
        name == DefaultAgentName ? text : text.Replace("Лиза", name).Replace(DefaultAgentName, name);

    /// <summary>The person a guest is put through to when they ask for one (call_person): row
    /// Assistant/StaffPhone (/admin/assistant), E.164. Null when not set: the tool is then not offered.</summary>
    public static async Task<string?> StaffPhoneAsync() =>
        Voice.PhoneHookup.E164((await KeyValueTable.ReadAsync(Partition, "StaffPhone")).Trim());

    /// <summary>Saves the staff phone, normalised to E.164 (a 10-digit number is North American); blank clears it.
    /// False when it isn't a phone number.</summary>
    public static async Task<bool> SaveStaffPhoneAsync(string phone)
    {
        if (string.IsNullOrWhiteSpace(phone)) { await KeyValueTable.WriteAsync(Partition, "StaffPhone", null); return true; }
        if (Voice.PhoneHookup.E164(phone) is not { } e164) return false;
        await KeyValueTable.WriteAsync(Partition, "StaffPhone", e164);
        return true;
    }

    /// <summary>Only the admin's own rows — what the settings page shows and edits.</summary>
    public static async Task<(LlmSetup Llm, VoiceSetup Voice, string Knowledge)> ReadOwnAsync() =>
        (new LlmSetup(
            await KeyValueTable.ReadAsync(Partition, "LlmProvider"),
            await KeyValueTable.ReadAsync(Partition, "LlmEndpoint"),
            await KeyValueTable.ReadAsync(Partition, "LlmModel"),
            await KeyValueTable.ReadAsync(Partition, "LlmApiKey")),
         new VoiceSetup(
            await KeyValueTable.ReadAsync(Partition, "GeminiApiKey"),
            await KeyValueTable.ReadAsync(Partition, "GeminiModel"),
            await KeyValueTable.ReadAsync(Partition, "GeminiVoice")),
         await KeyValueTable.ReadAsync(Partition, "Knowledge"));

    /// <summary>
    /// Saves what the admin entered. A secret left blank keeps the stored one (the page never shows it);
    /// <paramref name="clearLlmKey"/>/<paramref name="clearGeminiKey"/> remove it.
    /// </summary>
    public static async Task SaveAsync(LlmSetup llm, VoiceSetup voice, string knowledge, bool clearLlmKey, bool clearGeminiKey)
    {
        await KeyValueTable.WriteAsync(Partition, "LlmProvider", llm.Provider);
        await KeyValueTable.WriteAsync(Partition, "LlmEndpoint", llm.Endpoint);
        await KeyValueTable.WriteAsync(Partition, "LlmModel", llm.Model);
        if (clearLlmKey) await KeyValueTable.WriteAsync(Partition, "LlmApiKey", null);
        else if (!string.IsNullOrWhiteSpace(llm.ApiKey)) await KeyValueTable.WriteAsync(Partition, "LlmApiKey", llm.ApiKey);

        if (clearGeminiKey) await KeyValueTable.WriteAsync(Partition, "GeminiApiKey", null);
        else if (!string.IsNullOrWhiteSpace(voice.GeminiApiKey)) await KeyValueTable.WriteAsync(Partition, "GeminiApiKey", voice.GeminiApiKey);
        await KeyValueTable.WriteAsync(Partition, "GeminiModel", voice.Model);
        await KeyValueTable.WriteAsync(Partition, "GeminiVoice", voice.Voice);
        await KeyValueTable.WriteAsync(Partition, "Knowledge", knowledge);
    }

    /// <summary>The language model the assistant uses: the admin's rows, else env, else the shared rows.</summary>
    public static async Task<LlmSetup> ResolveLlmAsync()
    {
        var own = (await ReadOwnAsync()).Llm;
        if (!string.IsNullOrWhiteSpace(own.Provider) && !string.IsNullOrWhiteSpace(own.ApiKey + own.Endpoint))
            return own with { Model = FirstModel(own.Model) };

        var provider = await KeyValueTable.ResolveAsync("LLM_PROVIDER", SharedLlm, "Provider");
        var apiKey = await KeyValueTable.ResolveAsync("LLM_API_KEY", SharedLlm, "APIKey");
        // Azure Table row keys are case-sensitive; the platform's row is "EndPoint".
        var endpoint = await KeyValueTable.ResolveAsync("LLM_ENDPOINT", SharedLlm, "EndPoint");
        if (endpoint == "") endpoint = await KeyValueTable.ResolveAsync("LLM_ENDPOINT", SharedLlm, "Endpoint");
        var models = await KeyValueTable.ResolveAsync("LLM_MODELS", SharedLlm, "Models");
        if (models == "") models = await KeyValueTable.ResolveAsync("LLM_MODELS", SharedLlm, "Model");
        return new LlmSetup(provider == "" ? "AzureOpenAI" : provider, endpoint, FirstModel(models), apiKey);
    }

    /// <summary>The voice agent's Gemini setup: the admin's rows, else env GEMINI_API_KEY, with defaults.</summary>
    public static async Task<VoiceSetup> ResolveVoiceAsync()
    {
        var own = (await ReadOwnAsync()).Voice;
        var key = own.GeminiApiKey != "" ? own.GeminiApiKey : Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim() ?? "";
        return new VoiceSetup(key,
            own.Model != "" ? own.Model : DefaultGeminiModel,
            own.Voice != "" ? own.Voice : DefaultGeminiVoice);
    }

    // "gpt-4.1-mini|gpt-5.4" → "gpt-4.1-mini": the platform's rows list models, first one is the default.
    private static string FirstModel(string models) =>
        models.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";

    /// <summary>"sk-…a1b2" — enough to recognise a stored key, never enough to use it.</summary>
    public static string Mask(string secret) =>
        string.IsNullOrWhiteSpace(secret) ? "" : secret.Length <= 8 ? "••••" : $"{secret[..3]}…{secret[^4..]}";
}
