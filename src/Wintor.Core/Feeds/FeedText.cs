using System.Globalization;
using System.Net;
using System.Text;

namespace Wintor.Core.Feeds;

/// <summary>Text out of feeds: HTML to plain text, and the words that rules compare.</summary>
internal static class FeedText
{
    /// <summary>Drops tags, decodes entities, joins the lines and cuts to a length.</summary>
    public static string ToPlain(string? html, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return "";
        }

        string decoded = WebUtility.HtmlDecode(StripTags(html));
        var text = new StringBuilder(Math.Min(decoded.Length, maxLength));
        foreach (char c in decoded)
        {
            // Direction overrides can make a name read as another one.
            if (c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }

            if (!char.IsWhiteSpace(c) && !char.IsControl(c))
            {
                text.Append(c);
            }
            else if (text.Length > 0 && text[^1] != ' ')
            {
                text.Append(' ');
            }

            if (text.Length >= maxLength)
            {
                break;
            }
        }

        if (text.Length > 0 && char.IsHighSurrogate(text[^1]))
        {
            text.Length--;
        }

        return text.ToString().Trim();
    }

    /// <summary>
    /// Runs of letters and digits, without case and accents: "Ubuntu-24.04" is "ubuntu", "24", "04".
    /// </summary>
    public static List<string> Words(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormKD))
        {
            if (char.IsLetterOrDigit(c))
            {
                word.Append(char.ToLowerInvariant(c));
            }
            else if (CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.Surrogate)
                && word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        return words;
    }

    /// <summary>A number of bytes: "734003200", "700 MB", "1.4 GiB".</summary>
    public static long? ParseSize(string? text)
    {
        string value = text?.Trim() ?? "";
        int end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] is '.' or ','))
        {
            end++;
        }

        if (!double.TryParse(value[..end].Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number))
        {
            return null;
        }

        // Sites write "GB" and mean 1024 far more often than not.
        double unit = value[end..].Trim().ToUpperInvariant() switch
        {
            "" or "B" or "BYTES" => 1,
            "KB" or "KIB" => 1024,
            "MB" or "MIB" => 1024 * 1024,
            "GB" or "GIB" => 1024 * 1024 * 1024,
            "TB" or "TIB" => 1024d * 1024 * 1024 * 1024,
            _ => 0,
        };
        double bytes = number * unit;
        return bytes is >= 1 and < 1e18 ? (long)bytes : null;
    }

    private static string StripTags(string html)
    {
        if (!html.Contains('<', StringComparison.Ordinal))
        {
            return html;
        }

        var text = new StringBuilder(html.Length);
        int position = 0;
        while (position < html.Length)
        {
            int open = html.IndexOf('<', position);
            if (open < 0 || open + 1 >= html.Length)
            {
                break;
            }

            // "a < b" is text; a tag starts with a letter, "/" or "!".
            if (!char.IsAsciiLetter(html[open + 1]) && html[open + 1] is not ('/' or '!'))
            {
                text.Append(html, position, open + 1 - position);
                position = open + 1;
                continue;
            }

            int close = html.IndexOf('>', open);
            if (close < 0)
            {
                break;
            }

            text.Append(html, position, open - position).Append(' ');
            position = close + 1;
        }

        return text.Append(html, position, html.Length - position).ToString();
    }
}
