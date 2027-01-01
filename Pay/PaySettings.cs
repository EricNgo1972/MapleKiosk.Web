using System.Collections.Concurrent;
using System.Text;
using MapleKiosk.Web.Services;

namespace MapleKiosk.Web.Pay;

/// <summary>
/// The key MapleOffice sends: env var first, then the keyvalue table's row <c>Pay/MapleOfficeKey</c>. The Stripe secret key and
/// webhook secret are the shop's (<see cref="Shop.Config.AppStoreConfig"/>): the same account gets the money.
/// <para>A development run uses the Stripe test account and every other one the live account, so a test payment can
/// never be told to MapleOffice as money.</para>
/// </summary>
public class PaySettings(IWebHostEnvironment env)
{
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, (string Value, DateTime At)> _cache = new();

    public bool Test { get; } = env.IsDevelopment();

    /// <summary>The key MapleOffice sends; "" when unset or shorter than 32 bytes.</summary>
    public virtual async Task<string> MapleOfficeKeyAsync()
    {
        var key = await GetAsync("MAPLEOFFICE_PAY_KEY", "MapleOfficeKey");
        return Encoding.UTF8.GetByteCount(key) >= 32 ? key : "";
    }

    private async Task<string> GetAsync(string envVar, string row)
    {
        if (_cache.TryGetValue(row, out var c) && DateTime.UtcNow - c.At < Keep) return c.Value;
        var value = await KeyValueTable.ResolveAsync(envVar, "Pay", row);
        // A storage hiccup reads as "": keep the last good value instead of locking MapleOffice out.
        if (value.Length == 0 && c.Value is { Length: > 0 }) value = c.Value;
        _cache[row] = (value, DateTime.UtcNow);
        return value;
    }
}
