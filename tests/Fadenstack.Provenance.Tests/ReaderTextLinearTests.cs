using System.Diagnostics;
using System.Text;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>
/// The reader text reads in one pass and gives what the reader before it gave (<see cref="OldReaderText"/>), but for the two limits: link text
/// nested more than <see cref="ReaderText.MaxLinkDepth"/> deep is read as text, and markup longer than <see cref="ReaderText.MaxLength"/> is not
/// read (Compliance's blind review, 22 Dec: unclosed tags, quote markers, brackets and links took time growing with the square of their number).
/// </summary>
public class ReaderTextLinearTests
{
    private static readonly string[] Pieces =
    {
        "<a ", "<p>", "</p>", "<b", ">", "<", "=", "\"", "'", "<!--", "-->", "<script>", "</script>", "&amp;", " ", "  ", "\n", "\t", "a", "Wort",
        "[", "]", "(", ")", "![", "](", "\\", "`", "``", "```", "*", "**", "_", "__", "~", "> ", ">", "#", "# ", "- ", "1. ", "|", "---", "<http://a",
        "<x@y.z>", "[a]: /u", "[x]", "[]", "\r\n", ":",
    };

    private static List<string> Samples(int seed, int count)
    {
        var random = new Random(seed);
        var all = new List<string> { "" };
        for (var i = 0; i < count; i++)
        {
            var length = random.Next(0, 80);
            var text = new StringBuilder();
            while (text.Length < length)
            {
                text.Append(Pieces[random.Next(Pieces.Length)]);
            }
            all.Add(text.ToString());
        }
        return all;
    }

    private static readonly List<string> Strings = Samples(20261222, 40000);

    [Fact]
    public void Html_reads_as_the_reader_before_it_read()
    {
        foreach (var text in Strings)
        {
            Assert.Equal(OldReaderText.FromHtml(text), ReaderText.FromHtml(text));
        }
    }

    [Fact]
    public void Markdown_reads_as_the_reader_before_it_read()
    {
        foreach (var text in Strings)
        {
            Assert.Equal(OldReaderText.FromMarkdown(text), ReaderText.FromMarkdown(text));
        }
    }

    [Fact]
    public void The_table_of_tag_ends_gives_each_start_what_one_search_gives()
    {
        foreach (var text in Strings.Take(5000))
        {
            var ends = ReaderText.TagEnds(text);
            for (var k = 0; k < text.Length; k++)
            {
                Assert.Equal(OldTagEnd(text, k), ends[k]);
            }
        }
    }

    [Fact]
    public void The_table_of_pairs_gives_each_opener_what_one_search_gives()
    {
        foreach (var text in Strings.Take(5000))
        {
            var reading = new ReaderText.Reading(text);
            for (var k = 0; k < text.Length; k++)
            {
                if (text[k] == '[')
                {
                    Assert.Equal(OldMatching(text, k, '[', ']'), reading.Match(k, '[', ']'));
                }
                else if (text[k] == '(')
                {
                    Assert.Equal(OldMatching(text, k, '(', ')'), reading.Match(k, '(', ')'));
                }
            }
        }
    }

    [Fact]
    public void A_reading_finds_the_closing_run_of_backticks_one_search_finds()
    {
        foreach (var text in Strings.Take(5000))
        {
            var reading = new ReaderText.Reading(text);
            for (var k = 0; k < text.Length; k++)
            {
                if (text[k] == '`' && (k == 0 || text[k - 1] != '`'))
                {
                    var run = 1;
                    while (k + run < text.Length && text[k + run] == '`')
                    {
                        run++;
                    }
                    Assert.Equal(OldBackticks(text, k + run, run), reading.Backticks(k + run, run));
                }
            }
        }
    }

    // One search, as the reader before searched.
    private static int OldBackticks(string s, int from, int length)
    {
        for (var k = from < s.Length ? s.IndexOf('`', from) : -1; k >= 0; k = k < s.Length ? s.IndexOf('`', k) : -1)
        {
            var run = 1;
            while (k + run < s.Length && s[k + run] == '`')
            {
                run++;
            }
            if (run == length)
            {
                return k;
            }
            k += run;
        }
        return -1;
    }

    public static TheoryData<string, string> Slow => new()
    {
        { "text/html", Repeat("<a ") },
        { "text/markdown", Repeat("<a ") },
        { "text/markdown", Repeat(">") },
        { "text/markdown", Repeat("[") },
        { "text/markdown", Repeat("<http://a") },
        { "text/markdown", Repeat("[a](b") },
        { "text/markdown", Repeat("*a ") + Repeat("a_ ") },
        { "text/markdown", new string('[', 200_000) + new string(']', 200_000) },
        { "text/markdown", Repeat("`a``b") },
        { "text/html", Repeat("<a x=\"") },
        { "text/html", Repeat("<a") },
        { "text/html", Repeat("<!") },
        { "text/markdown", Repeat("<a") },
        { "text/markdown", "[x]: /u\n" + new string('[', 200_000) + "x" + new string(']', 200_000) },
        { "text/markdown", "[" + new string('x', 1_000) + "]: /u\n" + new string('[', 200_000) + new string('x', 1_000) + new string(']', 200_000) },
        { "text/markdown", "[" + new string('x', 200_000) + "]: /u\n" + new string('[', 100_000) + new string(']', 100_000) },
        { "text/markdown", "[" + new string('x', 999) + "]: /u\n" + string.Concat(Enumerable.Repeat(new string('[', 499) + new string(']', 499) + " ", 399)) },
        { "text/markdown", string.Join(" ", Enumerable.Range(1, 893).Select(k => new string('`', k))) },
    };

    private static string Repeat(string piece) => string.Concat(Enumerable.Repeat(piece, 400_000 / piece.Length));

    [Theory]
    [MemberData(nameof(Slow))]
    public void Four_hundred_thousand_characters_of_a_slow_pattern_read_in_a_moment(string mediaType, string text)
    {
        // Before: 160,000 characters took 4 to 12 seconds, and four times as many sixteen times as long. Now about 0.1 s; 10 s is room
        // for a busy machine, never for a square.
        var watch = Stopwatch.StartNew();
        ReaderText.Of(text, mediaType);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }

    [Fact]
    public void Markup_longer_than_the_limit_is_not_read_and_has_no_text_hash()
    {
        var at = "<p>" + new string('x', ReaderText.MaxLength - 7) + "</p>";
        Assert.Equal(ReaderText.MaxLength, at.Length);
        Assert.Equal("\n" + new string('x', ReaderText.MaxLength - 7) + "\n", ReaderText.Of(at, "text/html"));
        Assert.NotNull(ReaderText.Sha256(at, "text/html"));

        var over = at + " ";
        Assert.Same(over, ReaderText.Of(over, "text/html"));
        Assert.Same(over, ReaderText.Of(over, "text/markdown"));
        Assert.Null(ReaderText.Sha256(over, "text/html"));
        Assert.Null(ReaderText.Sha256(over, "text/markdown"));
    }

    [Fact]
    public void Link_text_nested_deeper_than_the_limit_is_read_as_text_and_never_runs_out_of_stack()
    {
        string Nested(int depth) => new string('[', depth) + "Wort" + string.Concat(Enumerable.Repeat("](u)", depth));
        var within = Nested(ReaderText.MaxLinkDepth + 1); // the outer link and 32 inside it
        Assert.Equal(OldReaderText.FromMarkdown(within), ReaderText.FromMarkdown(within));
        Assert.Equal("Wort\n", ReaderText.FromMarkdown(within));

        var deeper = Nested(ReaderText.MaxLinkDepth + 2);
        Assert.Equal("[Wort](u)\n", ReaderText.FromMarkdown(deeper));

        var deep = Nested(100_000); // the reader before this one ran out of stack here
        Assert.StartsWith(new string('[', 100_000 - ReaderText.MaxLinkDepth - 1) + "Wort](u)", ReaderText.FromMarkdown(deep));
    }

    [Fact]
    public void A_label_of_999_characters_at_most_names_its_definition_and_a_text_with_more_characters_than_any_label_names_none()
    {
        var label = new string('x', ReaderText.MaxLabelLength);
        var shorter = label.Substring(2);
        var named = $"[{label}]: /u\nWort [{label}] [ {shorter} ] [{label}x]";
        Assert.Equal($"Wort {label} [ {shorter} ] [{label}x]\n", ReaderText.FromMarkdown(named));
        Assert.Equal(OldReaderText.FromMarkdown(named), ReaderText.FromMarkdown(named));
        var spaced = $"[{shorter}]: /u\nWort [{shorter}] [ {shorter} ]";
        Assert.Equal($"Wort {shorter}  {shorter} \n", ReaderText.FromMarkdown(spaced));
        Assert.Equal(OldReaderText.FromMarkdown(spaced), ReaderText.FromMarkdown(spaced));
        var longer = label + "x";
        Assert.Equal($"Wort [{longer}]\n", ReaderText.FromMarkdown($"[{longer}]: /u\nWort [{longer}]"));
    }

    // One search each, as the reader before read them.
    private static int OldTagEnd(string html, int from)
    {
        var quote = '\0';
        var equals = false;
        for (var k = from; k < html.Length; k++)
        {
            var c = html[k];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
            }
            else if (c == '>')
            {
                return k + 1;
            }
            else if (c == '=')
            {
                equals = true;
            }
            else if (equals && c is '"' or '\'')
            {
                quote = c;
                equals = false;
            }
            else if (!(c is '\t' or '\n' or '\f' or '\r' or ' '))
            {
                equals = false;
            }
        }
        return -1;
    }

    private static int OldMatching(string s, int at, char opener, char closer)
    {
        var depth = 0;
        for (var k = at; k < s.Length; k++)
        {
            var c = s[k];
            if (c == '\\')
            {
                k++;
            }
            else if (c == opener)
            {
                depth++;
            }
            else if (c == closer && --depth == 0)
            {
                return k;
            }
        }
        return -1;
    }
}
