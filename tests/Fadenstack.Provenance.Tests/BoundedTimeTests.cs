using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>
/// Personal data and edit kinds take bounded time on long texts, and find what they found before (TS: the same tests). The patterns
/// the finders replace are kept here, to show that both give the same matches.
/// </summary>
public class BoundedTimeTests
{
    private static readonly Regex Email = new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", RegexOptions.CultureInvariant);
    private static readonly Regex Phone = new(@"(?<![\w.:-])\+?\d[\d ()/.-]{5,}\d(?![\w-])", RegexOptions.CultureInvariant);

    private static string[] Values(string text, List<(int Start, int End)> found) => found.Select(f => text.Substring(f.Start, f.End - f.Start)).ToArray();

    [Fact]
    public void Long_runs_without_a_match_are_read_in_linear_time()
    {
        // ASVS 5.0 V1.3.12: the patterns read such a run again from each of its characters: 33 s (.NET 10) to 114 s (.NET Framework) for 50 KB.
        const int half = 200_000;
        foreach (var text in new[]
                 {
                     new string('a', half), Repeat("1.", half / 2), "x@" + Repeat("a-", half / 2), "x@" + Repeat("a.", half / 2), Repeat(" 1-", half / 3),
                 })
        {
            var started = Stopwatch.StartNew();
            PersonalData.Find(text);
            Assert.True(started.ElapsedMilliseconds < 3000, text.Substring(0, 6) + ": " + started.ElapsedMilliseconds + " ms");
        }
    }

    [Fact]
    public void The_finders_find_what_the_patterns_found()
    {
        Assert.Equal(new[] { "b@c.de", "x.y@mail.example.co" }, Values("a@b@c.de x.y@mail.example.co1 z@q.r", PersonalData.Emails("a@b@c.de x.y@mail.example.co1 z@q.r")));
        var phone = "+49 (30) 123-4567-x and 1-2-3-4-5-6-7"; // no number ends before a "-"
        Assert.Equal(new[] { "1-2-3-4-5-6-7" }, Values(phone, PersonalData.Phones(phone)));
        var tel = "tel 030 1234567. or 030/123 45";
        Assert.Equal(new[] { "030 1234567", "030/123 45" }, Values(tel, PersonalData.Phones(tel)));

        // Random texts of the characters that matter, digits and letters of other scripts among them: the same matches as the patterns.
        const string alphabet = "aZ0 9@.-+_%:()/x\u0663\u00e9\u0301\u203f\u200d\u4e2d";
        var random = new Random(56);
        for (var n = 0; n < 40_000; n++)
        {
            var text = new StringBuilder();
            for (var length = random.Next(1, 40); length > 0; length--)
            {
                text.Append(alphabet[random.Next(alphabet.Length)]);
            }
            var s = text.ToString();
            Assert.Equal(Email.Matches(s).Cast<Match>().Select(m => m.Value).ToArray(), Values(s, PersonalData.Emails(s)));
            Assert.Equal(Phone.Matches(s).Cast<Match>().Select(m => m.Value).ToArray(), Values(s, PersonalData.Phones(s)));
        }
    }

    [Fact]
    public void Two_long_words_are_too_long_to_compare_character_by_character()
    {
        var started = Stopwatch.StartNew();
        Assert.Equal(0, SimilarityEditClassifier.WordSimilarity(new string('a', 20_000), new string('b', 20_000)));
        Assert.Equal(EditKind.Rewritten, SimilarityEditClassifier.Suggest(new string('a', 20_000), new string('a', 19_999) + "b"));
        Assert.True(started.ElapsedMilliseconds < 1000, started.ElapsedMilliseconds + " ms"); // 20 s before
        Assert.Equal(EditKind.Corrected, SimilarityEditClassifier.Suggest(new string('x', 300) + " end", new string('x', 299) + "y end"));
    }

    [Fact]
    public void Prose_at_the_word_bound_is_compared_in_bounded_time()
    {
        var before = string.Join(" ", Enumerable.Range(1, 2000).Select(i => "wordx" + (i % 97)));
        var after = string.Join(" ", Enumerable.Range(1, 2000).Select(i => "wordy" + ((i + 3) % 89)));

        var started = Stopwatch.StartNew();
        var similarity = SimilarityEditClassifier.WordSimilarity(before, after);

        Assert.True(started.ElapsedMilliseconds < 3000, started.ElapsedMilliseconds + " ms"); // 6.6 s before (.NET 10)
        Assert.Equal(0.7160238095238087, similarity, 12);
    }

    [Fact]
    public void Below_the_bound_the_similarity_is_what_it_was()
    {
        var random = new Random(40);
        for (var n = 0; n < 3000; n++)
        {
            var a = Words(random);
            var b = random.Next(3) == 0 ? a.Select(w => random.Next(4) == 0 ? Words(random, 1)[0] : w).ToList() : Words(random);

            var expected = Before(a, b);

            Assert.Equal(expected, SimilarityEditClassifier.WordSimilarity(string.Join(" ", a), string.Join(" ", b)));
        }
    }

    private static List<string> Words(Random random, int? count = null) =>
        Enumerable.Range(0, count ?? random.Next(1, 12)).Select(_ => new string(Enumerable.Range(0, random.Next(1, 9)).Select(_ => "abc"[random.Next(3)]).ToArray())).ToList();

    /// <summary>The similarity as 0.3.4 measured it: one less the word edit distance over the longer word count.</summary>
    private static double Before(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var longest = Math.Max(a.Count, b.Count);
        return longest == 0 ? 1 : 1 - Distance(a, b, WordCost) / longest;
    }

    private static double Distance<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, double> cost)
    {
        var previous = new double[b.Count + 1];
        var current = new double[b.Count + 1];
        for (var j = 0; j <= b.Count; j++)
        {
            previous[j] = j;
        }
        for (var i = 1; i <= a.Count; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Count; j++)
            {
                current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost(a[i - 1], b[j - 1]));
            }
            (previous, current) = (current, previous);
        }
        return previous[b.Count];
    }

    private static double WordCost(string x, string y) =>
        string.Equals(x, y, StringComparison.Ordinal) ? 0
        : Math.Abs(x.Length - y.Length) > 3 ? 1
        : Math.Min(1, Distance(x.ToCharArray(), y.ToCharArray(), (p, q) => p == q ? 0 : 1) / Math.Max(x.Length, y.Length));

    private static string Repeat(string part, int times) => new StringBuilder(part.Length * times).Insert(0, part, times).ToString();
}
