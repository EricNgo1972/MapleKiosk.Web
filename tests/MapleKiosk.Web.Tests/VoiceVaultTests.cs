using System.Net;
using KVault.Client;
using MapleKiosk.Web.Assistant;
using Xunit;

namespace MapleKiosk.Web.Tests;

/// <summary>The voice model from KVault: which profile is used, and what a profile that can't serve says.</summary>
public sealed class VoiceVaultTests
{
    private sealed class Vault(string list, string profile, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public readonly List<string> Asked = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(path);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(path == "/v1/profiles" ? list : profile) });
        }
    }

    private static Task<VoiceSetup> ReadAsync(Vault vault) => VoiceVault.ReadAsync(
        new KVaultClient(new HttpClient(vault), new KVaultClientOptions { BaseUrl = new("https://vault.test"), Token = "kv_x" }), refresh: true, default);

    private static string Profile(string provider = "gemini", string defaults = "null") =>
        $$"""{"alias":"a","capability":"live","provider":"{{provider}}","endpoint":"","apiKey":"k","model":"gemini-x","defaults":{{defaults}},"version":1}""";

    [Theory]
    [InlineData("""[{"alias":"other","capability":"live","version":1},{"alias":"voice-live","capability":"live","version":1}]""", "voice-live")]
    [InlineData("""[{"alias":"chat-smart","capability":"chat","version":1},{"alias":"phone","capability":"live","version":1}]""", "phone")]
    public async Task Uses_voice_live_else_the_first_live_profile(string list, string expected)
    {
        var vault = new Vault(list, Profile(defaults: """{"voice":"Kore"}"""));
        Assert.Equal(new VoiceSetup("k", "gemini-x", "Kore"), await ReadAsync(vault));
        Assert.Equal("/v1/profiles/" + expected, vault.Asked.Last());
    }

    [Fact]
    public async Task Without_a_voice_in_the_profile_the_default_one_speaks() =>
        Assert.Equal(AssistantSettings.DefaultGeminiVoice, (await ReadAsync(new Vault("""[{"alias":"voice-live","capability":"live","version":1}]""", Profile()))).Voice);

    [Fact]
    public async Task Says_why_there_is_no_key()
    {
        var none = await ReadAsync(new Vault("""[{"alias":"chat-smart","capability":"chat","version":1}]""", ""));
        Assert.Equal("", none.GeminiApiKey);
        Assert.Contains("live-voice profile", none.Problem);

        var azure = await ReadAsync(new Vault("""[{"alias":"voice-live","capability":"live","version":1}]""", Profile("azure-openai")));
        Assert.Equal("", azure.GeminiApiKey);
        Assert.Contains("azure-openai", azure.Problem);
    }
}
