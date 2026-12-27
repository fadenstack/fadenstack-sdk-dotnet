using System.Text;
using Fadenstack.Agents;

namespace Fadenstack.UI.Parts;

/// <summary>
/// Words from a model, a tool or a server, as a card shows them: plain text, never Markdown. Hidden characters and stray control
/// characters are out, and the text is cut at a limit, so a long or tricky text cannot stretch a card or hide what it says.
/// </summary>
internal static class UntrustedText
{
    private const string Ellipsis = "\u2026";

    /// <summary>One line: hidden and control characters out, every run of white space one space, cut at <paramref name="max"/>.</summary>
    internal static string OneLine(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var cleaned = UntrustedContent.Clean(text!);
        var builder = new StringBuilder(Math.Min(cleaned.Length, max + 1));
        var space = false;
        foreach (var c in cleaned)
        {
            if (char.IsWhiteSpace(c))
            {
                space = builder.Length > 0;
                continue;
            }
            if (space)
            {
                builder.Append(' ');
                space = false;
            }
            builder.Append(c);
        }
        return Cut(builder.ToString(), max);
    }

    /// <summary>Several lines: hidden and control characters out, line breaks kept (at most one empty line in a row), trimmed, cut at <paramref name="max"/>.</summary>
    internal static string Lines(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var cleaned = UntrustedContent.Clean(text!).Replace("\r\n", "\n").Replace('\r', '\n');
        var builder = new StringBuilder(Math.Min(cleaned.Length, max + 1));
        var breaks = 0;
        foreach (var c in cleaned)
        {
            if (c == '\n')
            {
                breaks++;
                continue;
            }
            if (breaks > 0 && builder.Length > 0)
            {
                builder.Append('\n');
                if (breaks > 1)
                {
                    builder.Append('\n');
                }
            }
            breaks = 0;
            builder.Append(c == '\t' ? ' ' : c);
        }
        return Cut(builder.ToString().Trim(), max);
    }

    /// <summary>The text cut to <paramref name="max"/> characters, with an ellipsis; never in the middle of a surrogate pair.</summary>
    internal static string Cut(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }
        var keep = Math.Max(0, max - 1);
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }
        return text.Substring(0, keep) + Ellipsis;
    }
}
