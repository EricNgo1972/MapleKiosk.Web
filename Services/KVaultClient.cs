// Vendored from EricNgo1972/kvault: src/KVault.Client/KVaultClient.cs, unchanged, so the site stays a standalone deployable.
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace KVault.Client;

public sealed class KVaultClientOptions
{
    /// <summary>The vault's address, e.g. https://kvault.maplekiosk.ca/</summary>
    public Uri BaseUrl { get; set; } = null!;

    /// <summary>This app's vault token (kv_…), from the vault's Apps page.</summary>
    public string Token { get; set; } = "";

    /// <summary>How often a cached profile is checked against the vault for a newer version.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>After the vault could not be reached, how long to keep serving the cached profile before trying again.</summary>
    public TimeSpan RetryAfterFailure { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>Everything needed to call the provider directly. Hold it in memory only; never write <see cref="ApiKey"/> to disk or a log.</summary>
public sealed class LlmProfile
{
    public string Alias { get; set; } = "";
    /// <summary>chat | image | tts | stt | live | embedding</summary>
    public string Capability { get; set; } = "";
    /// <summary>azure-openai | gemini | anthropic</summary>
    public string Provider { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    /// <summary>For Azure OpenAI: the deployment name. For Gemini and Anthropic: the model name or alias.</summary>
    public string Model { get; set; } = "";
    /// <summary>Azure only; empty = Azure's v1 route.</summary>
    public string ApiVersion { get; set; } = "";
    /// <summary>The profile's default parameters as a JSON object, or null.</summary>
    public JsonElement? Defaults { get; set; }
    public long Version { get; set; }
}

/// <summary>A profile this app is granted, as the vault lists it: no provider, key or model.</summary>
public sealed class ProfileSummary
{
    public string Alias { get; set; } = "";
    /// <summary>chat | embedding | ocr | …</summary>
    public string Capability { get; set; } = "";
    public long Version { get; set; }
}

public sealed class KVaultException : Exception
{
    public KVaultException(string message, HttpStatusCode? status = null, Exception? inner = null) : base(message, inner) => Status = status;

    /// <summary>The vault's answer, or null when it could not be reached.</summary>
    public HttpStatusCode? Status { get; }
}

/// <summary>
/// Fetches provider profiles from the KVault by alias and keeps them in memory. Thread-safe; create one
/// per app (or register as a singleton) and reuse it.
/// <code>
/// var vault = new KVaultClient(new KVaultClientOptions { BaseUrl = new(url), Token = token });
/// var p = await vault.GetProfileAsync("chat-smart");   // cached; checked for a newer version every few minutes
/// // … call the provider with p.Endpoint, p.ApiKey, p.Model. If it rejects the key:
/// p = await vault.RefreshAsync("chat-smart");          // fetch again (the key was rotated), then retry once
/// </code>
/// A vault outage does not stop a running app: the cached profile keeps being returned. Only a profile that
/// was never fetched cannot be served.
/// </summary>
public sealed class KVaultClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed class Entry
    {
        public LlmProfile Profile = null!;
        public DateTime CheckedAtUtc;
    }

    private sealed class Summary
    {
        public string Alias { get; set; } = "";
        public long Version { get; set; }
    }

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly KVaultClientOptions _options;
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public KVaultClient(KVaultClientOptions options) : this(new HttpClient(), options, ownsHttp: true) { }

    /// <summary>Use with IHttpClientFactory. BaseAddress/Timeout are set from <paramref name="options"/>.</summary>
    public KVaultClient(HttpClient http, KVaultClientOptions options) : this(http, options, ownsHttp: false) { }

    private KVaultClient(HttpClient http, KVaultClientOptions options, bool ownsHttp)
    {
        if (options.BaseUrl is null) throw new ArgumentException("BaseUrl is required", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Token)) throw new ArgumentException("Token is required", nameof(options));
        _http = http;
        _ownsHttp = ownsHttp;
        _options = options;
        _http.BaseAddress = new Uri(options.BaseUrl.AbsoluteUri.TrimEnd('/') + "/");
        _http.Timeout = options.Timeout;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.Token.Trim());
    }

    /// <summary>Test hook: the clock used for cache ages.</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>The profile for <paramref name="alias"/>, from memory when it was checked recently.</summary>
    public async Task<LlmProfile> GetProfileAsync(string alias, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alias)) throw new ArgumentException("alias is required", nameof(alias));

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _cache.TryGetValue(alias, out var entry);
            if (entry is not null && UtcNow() - entry.CheckedAtUtc < _options.RefreshInterval) return entry.Profile;
            if (entry is null) return await FetchAsync(alias, ct).ConfigureAwait(false);

            // Due for a check: one cheap call says which cached profiles have a newer version.
            List<Summary> current;
            try
            {
                current = await SendAsync<List<Summary>>("v1/profiles", ct).ConfigureAwait(false);
            }
            catch (KVaultException e) when (IsOutage(e))
            {
                // The vault is unreachable: keep serving what we have, and try again shortly.
                entry.CheckedAtUtc = UtcNow() - _options.RefreshInterval + _options.RetryAfterFailure;
                return entry.Profile;
            }

            var versions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in current) versions[s.Alias] = s.Version;
            var now = UtcNow();
            foreach (var cachedAlias in new List<string>(_cache.Keys))
            {
                if (!versions.TryGetValue(cachedAlias, out var version)) _cache.Remove(cachedAlias);          // deleted or no longer granted
                else if (_cache[cachedAlias].Profile.Version == version) _cache[cachedAlias].CheckedAtUtc = now;
                else if (!string.Equals(cachedAlias, alias, StringComparison.OrdinalIgnoreCase)) _cache[cachedAlias].CheckedAtUtc = DateTime.MinValue;
            }

            if (_cache.TryGetValue(alias, out entry) && entry.Profile.Version == versions[alias]) return entry.Profile;
            return await FetchAsync(alias, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The profiles this app is granted, asked of the vault every time (it is one small call). Use it to find a
    /// profile by what it is rather than by its alias, then fetch it with <see cref="GetProfileAsync"/>.
    /// </summary>
    public async Task<IReadOnlyList<ProfileSummary>> ListProfilesAsync(CancellationToken ct = default)
        => await SendAsync<List<ProfileSummary>>("v1/profiles", ct).ConfigureAwait(false);

    /// <summary>
    /// Fetches <paramref name="alias"/> from the vault now, whatever is cached. Call it when the provider
    /// rejects the key (it was rotated), then retry the provider call once.
    /// </summary>
    public async Task<LlmProfile> RefreshAsync(string alias, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(alias)) throw new ArgumentException("alias is required", nameof(alias));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await FetchAsync(alias, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<LlmProfile> FetchAsync(string alias, CancellationToken ct)
    {
        try
        {
            var profile = await SendAsync<LlmProfile>("v1/profiles/" + Uri.EscapeDataString(alias.Trim()), ct).ConfigureAwait(false);
            _cache[alias] = new Entry { Profile = profile, CheckedAtUtc = UtcNow() };
            return profile;
        }
        catch (KVaultException e) when (!IsOutage(e))
        {
            // Refused (revoked token, alias not granted or deleted): what is cached is no longer ours to use.
            _cache.Remove(alias);
            throw;
        }
    }

    private static bool IsOutage(KVaultException e) => e.Status is null || (int)e.Status.Value >= 500;

    private async Task<T> SendAsync<T>(string path, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(path, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new KVaultException("The KVault could not be reached: " + e.Message, null, e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new KVaultException("The KVault did not answer in time.", null, e);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new KVaultException($"The KVault answered {(int)response.StatusCode}: {Detail(body)}", response.StatusCode);
            try
            {
                return JsonSerializer.Deserialize<T>(body, Json) ?? throw new JsonException("empty body");
            }
            catch (JsonException e)
            {
                // Something in front of the vault (a proxy's error page) answered instead of it.
                throw new KVaultException("The KVault's answer could not be read.", HttpStatusCode.BadGateway, e);
            }
        }
    }

    private static string Detail(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("detail", out var detail) && detail.GetString() is { Length: > 0 } d) return d;
                if (doc.RootElement.TryGetProperty("title", out var title) && title.GetString() is { Length: > 0 } t) return t;
            }
        }
        catch (JsonException) { /* not JSON */ }
        return "request refused";
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        _gate.Dispose();
    }
}
