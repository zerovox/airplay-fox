using System.Globalization;

namespace AirplayFox.Protocol;

/// <summary>The 64-bit "ft" (features) value from a speaker's _raop._tcp TXT record.</summary>
public static class Features
{
    public const int SupportsPtp = 41;
    public const int SupportsSetPeersExtendedMessage = 52;

    /// <summary>"ft=0xLOW,0xHIGH" (or just "0xLOW" on old devices) as one number; null when absent or unreadable.</summary>
    public static ulong? Parse(IEnumerable<string> txt)
    {
        var ft = txt.FirstOrDefault(s => s.StartsWith("ft=", StringComparison.OrdinalIgnoreCase));
        if (ft is null) return null;
        var halves = ft[3..].Split(',');
        if (!TryHex(halves[0], out var low)) return null;
        uint high = 0;
        if (halves.Length > 1 && !TryHex(halves[1], out high)) return null;
        return (ulong)high << 32 | low;
    }

    public static bool Has(IEnumerable<string> txt, int bit) => Parse(txt) is { } ft && (ft & 1UL << bit) != 0;

    private static readonly string[] AppleModelPrefixes = ["AudioAccessory", "AppleTV", "Mac", "iMac", "iPhone", "iPad"];

    /// <summary>True when the TXT "am" (model) is an Apple one, e.g. AudioAccessory5,1 (HomePod mini) or AppleTV14,1.</summary>
    public static bool IsAppleModel(IEnumerable<string> txt) =>
        txt.FirstOrDefault(s => s.StartsWith("am=", StringComparison.OrdinalIgnoreCase)) is { } am
        && AppleModelPrefixes.Any(p => am[3..].StartsWith(p, StringComparison.Ordinal));

    private static bool TryHex(string s, out uint value)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }
}
