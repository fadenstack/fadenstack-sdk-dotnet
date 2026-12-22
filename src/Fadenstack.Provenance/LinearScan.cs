using System.Text;

namespace Fadenstack.Provenance;

/// <summary>
/// Small scanners that read a text once, from left to right. Each returns what the pattern named in its summary
/// returned, for every input; <c>LinearScanTests</c> compares the two on generated strings.
/// </summary>
internal static class LinearScan
{
    /// <summary><c>Regex("&lt;[^&gt;]*&gt;").Replace(text, replacement)</c>: every <c>&lt;</c> up to the next <c>&gt;</c> becomes <paramref name="replacement"/>; an unclosed <c>&lt;</c> stays.</summary>
    public static string ReplaceTags(string text, string replacement)
    {
        StringBuilder? result = null;
        var from = 0;
        while (true)
        {
            var open = text.IndexOf('<', from);
            if (open < 0)
            {
                break;
            }
            var close = text.IndexOf('>', open + 1);
            if (close < 0)
            {
                break;
            }
            result ??= new StringBuilder(text.Length);
            result.Append(text, from, open - from).Append(replacement);
            from = close + 1;
        }
        return result is null ? text : result.Append(text, from, text.Length - from).ToString();
    }

    /// <summary>
    /// <c>Regex(@"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$").IsMatch(line)</c>: a table's
    /// delimiter row, such as <c>| --- | :-: |</c>. As in .NET, <c>$</c> also matches before a final line feed.
    /// </summary>
    public static bool IsDelimiterRow(string line)
    {
        var n = line.Length;
        if (n > 0 && line[n - 1] == '\n')
        {
            n--;
        }
        var i = SkipBlank(line, 0, n);
        if (i < n && line[i] == '|')
        {
            i++;
        }
        i = SkipBlank(line, i, n);
        var end = Cell(line, i, n);
        if (end < 0)
        {
            return false;
        }
        i = SkipBlank(line, end, n);
        while (true)
        {
            if (i == n)
            {
                return true;
            }
            if (line[i] != '|')
            {
                return false;
            }
            var next = SkipBlank(line, i + 1, n);
            if (next == n)
            {
                return true;
            }
            end = Cell(line, next, n);
            if (end < 0)
            {
                return false;
            }
            i = SkipBlank(line, end, n);
        }
    }

    /// <summary>
    /// <c>Regex(@"(?:^|[ \t]+)#+[ \t]*$").Replace(text, "")</c>: the closing <c>#</c> marks of a heading go, with the
    /// blanks before them. As in .NET, <c>$</c> also matches before a final line feed, which stays.
    /// </summary>
    public static string StripHeadingClose(string text)
    {
        var n = text.Length;
        var feed = n > 0 && text[n - 1] == '\n';
        if (feed)
        {
            n--;
        }
        var end = n;
        while (end > 0 && IsBlank(text[end - 1]))
        {
            end--;
        }
        var marks = end;
        while (marks > 0 && text[marks - 1] == '#')
        {
            marks--;
        }
        if (marks == end)
        {
            return text;
        }
        var start = marks;
        if (marks > 0)
        {
            while (start > 0 && IsBlank(text[start - 1]))
            {
                start--;
            }
            if (start == marks)
            {
                return text;
            }
        }
        return feed ? text.Substring(0, start) + "\n" : text.Substring(0, start);
    }

    private static bool IsBlank(char c) => c == ' ' || c == '\t';

    private static int SkipBlank(string text, int at, int end)
    {
        while (at < end && IsBlank(text[at]))
        {
            at++;
        }
        return at;
    }

    /// <summary>The end of a delimiter cell (<c>:?-+:?</c>) that starts at <paramref name="at"/>, else -1.</summary>
    private static int Cell(string text, int at, int end)
    {
        if (at < end && text[at] == ':')
        {
            at++;
        }
        var dashes = at;
        while (at < end && text[at] == '-')
        {
            at++;
        }
        if (at == dashes)
        {
            return -1;
        }
        if (at < end && text[at] == ':')
        {
            at++;
        }
        return at;
    }
}
