using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fadenstack.Http;
using Fadenstack.Models;

namespace Fadenstack.Provenance;

/// <summary>Media types as the pipeline sorts them: text, pictures, and code and data that need no mark.</summary>
internal static class MediaTypes
{
    /// <summary>The type without parameters, in lower case: <c>text/html; charset=utf-8</c> is <c>text/html</c>.</summary>
    public static string Bare(string mediaType)
    {
        var semicolon = mediaType.IndexOf(';');
        return (semicolon >= 0 ? mediaType.Substring(0, semicolon) : mediaType).Trim().ToLowerInvariant();
    }

    public static bool Is(string mediaType, string expected) => Bare(mediaType) == expected;

    public static bool IsImage(string mediaType) => Bare(mediaType).StartsWith("image/", StringComparison.Ordinal);

    public static bool IsText(string mediaType)
    {
        var bare = Bare(mediaType);
        return bare.StartsWith("text/", StringComparison.Ordinal) || bare == "application/xhtml+xml";
    }

    public static bool IsHtml(string mediaType) => Is(mediaType, "text/html") || Is(mediaType, "application/xhtml+xml");

    /// <summary>
    /// Source code, scripts and structured data (JSON, XML, YAML, SQL, CSS): exempt from marking. <c>text/x-*</c> (but
    /// <c>text/x-markdown</c>), <c>+json</c>, <c>+xml</c> (but XHTML), and the types in <see cref="Code"/>; a picture
    /// never is (<c>image/svg+xml</c>). The TypeScript SDK's <c>isCode</c> is the same.
    /// </summary>
    public static bool IsCode(string mediaType)
    {
        var bare = Bare(mediaType);
        if (bare.StartsWith("image/", StringComparison.Ordinal))
        {
            return false;
        }
        return (bare.StartsWith("text/x-", StringComparison.Ordinal) && bare != "text/x-markdown")
            || bare.EndsWith("+json", StringComparison.Ordinal)
            || (bare.EndsWith("+xml", StringComparison.Ordinal) && bare != "application/xhtml+xml")
            || Code.Contains(bare);
    }

    private static readonly HashSet<string> Code = new(StringComparer.Ordinal)
    {
        "application/json", "application/xml", "text/xml", "application/javascript", "text/javascript", "application/x-yaml",
        "application/yaml", "text/yaml", "application/toml", "application/sql", "text/css", "application/x-sh", "application/x-powershell",
    };
}

/// <summary>About how many tokens a text is, without the model's tokenizer.</summary>
internal static class TokenEstimate
{
    /// <summary>One token per CJK character and one per four other characters, as the gateway estimates.</summary>
    public static int Of(string text)
    {
        var cjk = 0;
        var other = 0;
        foreach (var c in text)
        {
            if (IsCjk(c))
            {
                cjk++;
            }
            else
            {
                other++;
            }
        }
        return cjk + (other + 3) / 4;
    }

    internal static bool IsCjk(char c) =>
        c is >= '぀' and <= 'ヿ' or >= '㐀' and <= '䶿' or >= '一' and <= '鿿'
            or >= '가' and <= '힯' or >= '豈' and <= '﫿';
}

/// <summary>
/// Short labels (GL 68: single words, captions, UI and data labels) need no mark: the rule the pipeline applies to a
/// placement, public so a host can apply it to the parts it writes on its own -- Excel, per cell.
/// </summary>
public static class Labels
{
    private static readonly char[] SentenceMarks = { '.', '!', '?', ';', '。', '！', '？' };

    /// <summary>
    /// After the normalisation of hashing (HTML without its tags): empty, or at most three words and 40 characters
    /// (eight characters for text with CJK characters) without any sentence mark (<c>. ! ? ; 。 ！ ？</c>): "Approved",
    /// "Q3 revenue", <c>&lt;b&gt;Approved&lt;/b&gt;</c>. Anything that reads as a sentence is marked. The TypeScript
    /// SDK's <c>isLabel</c> is the same.
    /// </summary>
    public static bool IsLabel(string text, string mediaType = "text/plain")
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }
        var normalized = ContentHash.Normalize(MediaTypes.IsHtml(mediaType ?? "text/plain") ? LinearScan.ReplaceTags(text, " ") : text);
        if (normalized.Length == 0)
        {
            return true;
        }
        if (normalized.IndexOfAny(SentenceMarks) >= 0)
        {
            return false;
        }
        return normalized.Any(TokenEstimate.IsCjk)
            ? normalized.Length <= 8
            : normalized.Length <= 40 && normalized.Split(' ').Length <= 3;
    }
}

/// <summary>Finds what looks like data about a person, so it never goes into a mark or a fact.</summary>
internal static class PersonalData
{
    // The TypeScript SDK's findPersonalData finds the same, in the same order. Mail addresses and phone numbers are found in one pass
    // each (Emails, Phones): their patterns read a long run without a match again from each of its characters, seconds for 50 KB
    // (ASVS 5.0 V1.3.12: no pattern that backtracks over untrusted input). The patterns with bounded repetition stay patterns.
    private static readonly Regex Iban = new(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,4})?\b", RegexOptions.CultureInvariant);
    private static readonly Regex Ip = new(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b", RegexOptions.CultureInvariant);
    private static readonly Regex Uuid = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);
    private static readonly Regex Time = new(@"\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?", RegexOptions.CultureInvariant);

    /// <summary>
    /// What <paramref name="value"/> looks like it holds (<c>e-mail address</c>, <c>IBAN</c>, <c>IP address</c>,
    /// <c>phone number</c>: seven digits or more), or null. Ids (UUIDs, such as record ids) and times are left out first.
    /// </summary>
    public static string? Find(string value)
    {
        value = Time.Replace(Uuid.Replace(value, " "), " ");
        if (Emails(value).Count > 0)
        {
            return "e-mail address";
        }
        if (Iban.IsMatch(value))
        {
            return "IBAN";
        }
        if (Ip.IsMatch(value))
        {
            return "IP address";
        }
        // What the patterns before found is no phone number (an IBAN's digits).
        value = Ip.Replace(Iban.Replace(value, " "), " ");
        return Phones(value).Any(m => value.Substring(m.Start, m.End - m.Start).Count(char.IsDigit) >= 7) ? "phone number" : null;
    }

    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsLabel(char c) => IsAsciiLetter(c) || c is >= '0' and <= '9' or '-';

    private static bool IsLocal(char c) => IsLabel(c) || c is '.' or '_' or '%' or '+';

    /// <summary>The pattern's <c>\w</c>: a letter, a non-spacing mark, a decimal digit of any script, or a connector such as <c>_</c>.</summary>
    private static bool IsWord(char c) =>
        char.IsLetter(c) || char.IsDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.ConnectorPunctuation;

    /// <summary>
    /// Mail addresses, as <c>[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}</c> finds them, in linear time: start and
    /// end of each. A match starts where the run of local characters before an "@" starts (not before the last match's end). Its domain
    /// is a label, then as many ".label" as there are; it ends after the letters at the start of the last of them that starts with two
    /// letters or more. TS: <c>emails</c>.
    /// </summary>
    internal static List<(int Start, int End)> Emails(string text)
    {
        var found = new List<(int Start, int End)>();
        var last = 0;
        for (var at = text.IndexOf('@'); at >= 0; at = at + 1 < text.Length ? text.IndexOf('@', at + 1) : -1)
        {
            var start = at;
            while (start > last && IsLocal(text[start - 1]))
            {
                start--;
            }
            if (start == at)
            {
                continue;
            }
            var k = at + 1;
            while (k < text.Length && IsLabel(text[k]))
            {
                k++;
            }
            if (k == at + 1)
            {
                continue;
            }
            var end = -1;
            while (k + 1 < text.Length && text[k] == '.' && IsLabel(text[k + 1]))
            {
                var label = k + 1;
                var letters = label;
                while (letters < text.Length && IsAsciiLetter(text[letters]))
                {
                    letters++;
                }
                k = label;
                while (k < text.Length && IsLabel(text[k]))
                {
                    k++;
                }
                if (letters - label >= 2)
                {
                    end = letters; // a later label that qualifies wins
                }
            }
            if (end < 0)
            {
                continue;
            }
            found.Add((start, end));
            last = end;
            at = Math.Max(at, end - 1);
        }
        return found;
    }

    /// <summary>
    /// Phone numbers, as <c>(?&lt;![\w.:-])\+?\d[\d ()/.-]{5,}\d(?![\w-])</c> finds them, in linear time: start and end of each. A
    /// match starts at a digit (or a "+" and a digit) that no word character, ".", ":" or "-" comes before, and ends after the last
    /// digit of the run of digits and separators after it that no word character or "-" follows, with five characters or more between
    /// them. TS: <c>phones</c>.
    /// </summary>
    internal static List<(int Start, int End)> Phones(string text)
    {
        var n = text.Length;
        // For each place: the last digit in its run of digits and separators that may end a match, or -1.
        var lastEnd = new int[n + 1];
        lastEnd[n] = -1;
        for (var k = n - 1; k >= 0; k--)
        {
            var c = text[k];
            if (char.IsDigit(c) || c is ' ' or '(' or ')' or '/' or '.' or '-')
            {
                var ends = char.IsDigit(c) && (k + 1 == n || !(IsWord(text[k + 1]) || text[k + 1] == '-'));
                lastEnd[k] = lastEnd[k + 1] >= 0 ? lastEnd[k + 1] : ends ? k : -1;
            }
            else
            {
                lastEnd[k] = -1;
            }
        }
        var found = new List<(int Start, int End)>();
        for (var s = 0; s < n; s++)
        {
            if (s > 0 && (IsWord(text[s - 1]) || text[s - 1] is '.' or ':' or '-'))
            {
                continue;
            }
            var digit = text[s] == '+' && s + 1 < n && char.IsDigit(text[s + 1]) ? s + 1 : char.IsDigit(text[s]) ? s : -1;
            if (digit < 0)
            {
                continue;
            }
            var end = lastEnd[digit + 1];
            if (end < 0 || end < digit + 6)
            {
                continue;
            }
            found.Add((s, end + 1));
            s = end;
        }
        return found;
    }
}

/// <summary>Signed records as marks keep them: the server's JSON, compact.</summary>
internal static class ProvenanceJson
{
    public static string Compact(SignedRecord record) => JsonSerializer.Serialize(record, FadenstackJson.Options);

    public static string Compact(object value) => JsonSerializer.Serialize(value, FadenstackJson.Options);

    /// <summary>Whether a value is a record id as the server issues them and marks carry them: a UUID.</summary>
    public static bool IsRecordId(string? value) => value is not null && RecordId.IsMatch(value);

    private static readonly Regex RecordId = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
        RegexOptions.CultureInvariant);
}

/// <summary>HTML attribute values as both SDKs write them: <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c> and <c>"</c> escaped, nothing else.</summary>
internal static class HtmlText
{
    public static string Attribute(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    public static string Escape(string value) => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
