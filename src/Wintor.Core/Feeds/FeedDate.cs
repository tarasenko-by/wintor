using System.Globalization;
using System.Text.RegularExpressions;

namespace Wintor.Core.Feeds;

/// <summary>Dates as feeds write them: RFC 822 with its liberties, ISO 8601, and what is close enough to either.</summary>
internal static partial class FeedDate
{
    private static readonly string[] Formats =
    [
        "d MMM yyyy H:m:s zzz", "d MMM yyyy H:m zzz", "d MMM yy H:m:s zzz", "d MMM yy H:m zzz",
        "d MMM yyyy H:m:s", "d MMM yyyy H:m", "d MMM yyyy",
    ];

    private static readonly Dictionary<string, string> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GMT"] = "+00:00", ["UTC"] = "+00:00", ["UT"] = "+00:00", ["Z"] = "+00:00",
        ["EST"] = "-05:00", ["EDT"] = "-04:00", ["CST"] = "-06:00", ["CDT"] = "-05:00",
        ["MST"] = "-07:00", ["MDT"] = "-06:00", ["PST"] = "-08:00", ["PDT"] = "-07:00",
        ["CET"] = "+01:00", ["CEST"] = "+02:00", ["MSK"] = "+03:00",
    };

    public static DateTimeOffset? Parse(string? text)
    {
        // Longer than any date: not worth a look.
        if (string.IsNullOrWhiteSpace(text) || text.Length > 80)
        {
            return null;
        }

        // The weekday is redundant, and wrong often enough to fail an otherwise good date.
        string value = Weekday().Replace(text.Trim(), "");
        value = Zone().Replace(value, m => Zones.TryGetValue(m.Groups[1].Value, out string? offset) ? " " + offset : m.Value);
        value = ShortOffset().Replace(value, " $1$2:$3");

        const DateTimeStyles Styles = DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal;
        CultureInfo culture = CultureInfo.InvariantCulture;
        if (!DateTimeOffset.TryParseExact(value, Formats, culture, Styles, out DateTimeOffset date)
            && !DateTimeOffset.TryParse(value, culture, Styles, out date))
        {
            return null;
        }

        // Zero dates ("0001", "1970") mean "unknown".
        return date.Year > 1990 ? date.ToUniversalTime() : null;
    }

    [GeneratedRegex(@"^\p{L}+\.?,\s*")]
    private static partial Regex Weekday();

    [GeneratedRegex(@"\s+([A-Za-z]{1,4})$")]
    private static partial Regex Zone();

    [GeneratedRegex(@"\s+([+-])([0-9]{2}):?([0-9]{2})$")]
    private static partial Regex ShortOffset();
}
