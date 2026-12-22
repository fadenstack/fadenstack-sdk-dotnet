using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>The linear scanners give the results of the patterns they replaced, and read long texts in one pass.</summary>
public class LinearScanTests
{
    // The patterns the scanners replaced, kept here to compare the two on generated strings.
    private static readonly Regex OldTag = new("<[^>]*>", RegexOptions.CultureInvariant);
    private static readonly Regex OldDelimiterRow = new(@"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.CultureInvariant);
    private static readonly Regex OldHeadingClose = new(@"(?:^|[ \t]+)#+[ \t]*$", RegexOptions.CultureInvariant);

    private static readonly string[] Chars =
        { "<", ">", "a", " ", "\t", "\n", "\"", "'", "=", "/", "|", "-", ":", "#", "`", "p", "!", "\u00a0", "\r" };

    private static readonly string[] Pieces =
        { "<a", "<p", " ", "  ", "x", "=", ">", "/>", "<", "|", "---", ":-:", "#", " #", "##", "\n" };

    private static List<string> Samples(int seed, int count)
    {
        var random = new Random(seed);
        var all = new List<string> { "" };
        for (var i = 0; i < count; i++)
        {
            var length = random.Next(0, 61);
            var text = new StringBuilder();
            if (i % 2 == 0)
            {
                for (var k = 0; k < length; k++)
                {
                    text.Append(Chars[random.Next(Chars.Length)]);
                }
            }
            else
            {
                while (text.Length < length)
                {
                    text.Append(Pieces[random.Next(Pieces.Length)]);
                }
                text.Length = length;
            }
            all.Add(text.ToString());
        }
        return all;
    }

    private static readonly List<string> Strings = Samples(20261222, 30000);

    [Fact]
    public void Tags_are_replaced_as_the_pattern_did()
    {
        foreach (var text in Strings)
        {
            Assert.Equal(OldTag.Replace(text, " "), LinearScan.ReplaceTags(text, " "));
        }
    }

    [Fact]
    public void Delimiter_rows_are_found_as_the_pattern_did()
    {
        var rows = 0;
        foreach (var text in Strings)
        {
            var expected = OldDelimiterRow.IsMatch(text);
            rows += expected ? 1 : 0;
            Assert.True(expected == LinearScan.IsDelimiterRow(text), $"{expected}: {text.Replace("\n", "\\n")}");
        }
        Assert.True(rows > 20, $"rows: {rows}");
    }

    [Fact]
    public void Closing_heading_marks_go_as_the_pattern_removed_them()
    {
        foreach (var text in Strings)
        {
            Assert.Equal(OldHeadingClose.Replace(text, ""), LinearScan.StripHeadingClose(text));
        }
    }

    [Fact]
    public void Labels_see_the_same_text_without_tags()
    {
        Assert.True(Labels.IsLabel("<b>Approved</b>", "text/html"));
        Assert.True(Labels.IsLabel("<b>Q3 <i>revenue</i></b>", "text/html"));
        Assert.False(Labels.IsLabel("<p>It is done.</p>", "text/html"));
    }

    private static void Within(Action run)
    {
        var watch = Stopwatch.StartNew();
        run();
        Assert.True(watch.ElapsedMilliseconds < 3000, $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void One_megabyte_of_unclosed_tags_is_read_in_one_pass()
    {
        Within(() => Assert.Equal(new string('<', 1_000_000), LinearScan.ReplaceTags(new string('<', 1_000_000), " ")));
        Within(() => LinearScan.ReplaceTags(string.Concat(Enumerable.Repeat("<a ", 333_333)), " "));
    }

    [Fact]
    public void One_megabyte_of_blanks_and_marks_is_read_in_one_pass()
    {
        var blanks = new string(' ', 1_000_000);
        Within(() => Assert.False(LinearScan.IsDelimiterRow(blanks + "x")));
        Within(() => Assert.False(LinearScan.IsDelimiterRow("-" + blanks + "|" + blanks + "x")));
        Within(() => Assert.False(LinearScan.IsDelimiterRow(string.Concat(Enumerable.Repeat("|-", 500_000)) + "x")));
        Within(() => Assert.Equal(blanks + "x", LinearScan.StripHeadingClose(blanks + "x")));
        Within(() => Assert.Equal("a", LinearScan.StripHeadingClose("a" + blanks + string.Concat(Enumerable.Repeat("#", 1_000_000)) + blanks)));
    }
}
