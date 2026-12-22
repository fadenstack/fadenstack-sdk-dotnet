using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Fadenstack.Models;

namespace Fadenstack.Provenance;

/// <summary>
/// The text a reader sees of HTML and Markdown -- what someone copies out of the editor, the mail or the rendered page
/// -- so a record of markup is found by the words people copy (<see cref="RecordRequest.TextSha256"/>) and an edit is
/// judged by its words, not its tags. Both SDKs extract it the same way (the TypeScript SDK's <c>readerText</c>);
/// <c>reader-text-vectors.json</c> is the test.
/// <list type="bullet">
/// <item>HTML: comments and the contents of <c>script</c>, <c>style</c>, <c>template</c>, <c>head</c> and <c>title</c> go;
/// block elements (<c>p</c>, <c>div</c>, <c>br</c>, <c>li</c>, headings, table rows and cells, ...) become line breaks;
/// every other tag goes without a trace; entities are decoded (HTML 4's named entities and <c>&amp;apos;</c>, decimal and
/// hex references; an unknown one stays as it is).</item>
/// <item>Markdown, as a renderer shows it: front matter goes; fenced code keeps its lines and loses its fences; heading,
/// emphasis (<c>*</c>, <c>_</c>, <c>~</c>, matched as pairs), list, task and quote markers go; inline code keeps its
/// text; a link keeps its text and an image its alt text; reference definitions, thematic breaks and table delimiter
/// rows go, table cells are separated by white space; backslash escapes are resolved; HTML inside is read as HTML is.
/// Lines are read one by one: emphasis across a line break, indented code and HTML blocks are read as plain lines.</item>
/// </list>
/// </summary>
public static class ReaderText
{
    private const char Bom = (char)0xFEFF;

    private static readonly HashSet<string> HtmlTypes = new(StringComparer.Ordinal) { "text/html", "application/xhtml+xml" };

    private static readonly HashSet<string> MarkdownTypes = new(StringComparer.Ordinal) { "text/markdown", "text/x-markdown" };

    /// <summary>Whether content of this media type has a reader's text other than itself: HTML, XHTML and Markdown.</summary>
    public static bool AppliesTo(string mediaType)
    {
        var type = MediaTypes.Bare(mediaType ?? "");
        return HtmlTypes.Contains(type) || MarkdownTypes.Contains(type);
    }

    /// <summary>
    /// The longest markup read for its reader's text, in UTF-16 code units (TypeScript's <c>length</c>): a longer text is not read, so
    /// a text's size bounds the time it takes (Compliance's blind review, 22 Dec). Every SDK uses the same number.
    /// </summary>
    internal const int MaxLength = 1_000_000;

    /// <summary>
    /// The text a reader sees of <paramref name="text"/>: of HTML and Markdown as <see cref="FromHtml"/> and <see cref="FromMarkdown"/> read it,
    /// anything else as it is. Markup longer than a million UTF-16 code units is not read: it comes back as it is.
    /// </summary>
    public static string Of(string text, string mediaType)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }
        if (text.Length > MaxLength)
        {
            return text;
        }
        var type = MediaTypes.Bare(mediaType ?? "");
        return HtmlTypes.Contains(type) ? FromHtml(text) : MarkdownTypes.Contains(type) ? FromMarkdown(text) : text;
    }

    /// <summary>
    /// For HTML and Markdown: SHA-256 of the text a reader sees, normalised as content is hashed
    /// (<see cref="ContentHash.TextSha256"/>), hex -- the record request's <c>text_sha256</c>. Null for any other media type,
    /// and for markup with no text to read or longer than a million UTF-16 code units (it is not read).
    /// </summary>
    public static string? Sha256(string text, string mediaType)
    {
        if (!AppliesTo(mediaType) || (text ?? throw new ArgumentNullException(nameof(text))).Length > MaxLength)
        {
            return null;
        }
        var plain = ContentHash.Normalize(Of(text, mediaType));
        return plain.Length == 0 ? null : ContentHash.TextSha256(plain);
    }

    // -- HTML ---------------------------------------------------------------------------------------

    /// <summary>Elements whose content no reader sees.</summary>
    internal static readonly HashSet<string> Dropped = new(StringComparer.Ordinal) { "script", "style", "template", "head", "title" };

    /// <summary>Elements that never have content or an end tag.</summary>
    internal static readonly HashSet<string> Void = new(StringComparer.Ordinal)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    /// <summary>Elements that start a line of their own.</summary>
    private static readonly HashSet<string> Blocks = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "body", "br", "caption", "center", "dd", "details", "dialog", "dir", "div", "dl",
        "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr",
        "html", "legend", "li", "main", "menu", "nav", "ol", "option", "p", "pre", "section", "summary", "table", "tbody", "td",
        "tfoot", "th", "thead", "tr", "ul",
    };

    /// <summary>The plain text of HTML: what a reader sees, with a line break for each block element.</summary>
    public static string FromHtml(string html)
    {
        if (html is null)
        {
            throw new ArgumentNullException(nameof(html));
        }
        return TextOfHtml(html.Length > 0 && html[0] == Bom ? html.Substring(1) : html);
    }

    /// <summary>Whether an element (by its name in lower case) is a block: it starts a line of its own and holds lines. <c>br</c> is a line break, not a block.</summary>
    internal static bool IsBlockElement(string name) => Blocks.Contains(name) && name != "br";

    /// <summary>Told each tag <see cref="TextOfHtml"/> reads (but those of dropped elements): to follow which element the text is in.</summary>
    internal interface ITagHook
    {
        /// <summary>Whether the text from here to the next tag is kept.</summary>
        bool Keeping { get; }

        /// <summary>A tag: its name in lower case, whether it is an end tag, its attributes as written, whether it closes itself (<c>/&gt;</c>).</summary>
        void Tag(string name, bool closing, string attributes, bool selfClosing);
    }

    /// <summary>The reader's text of HTML; with a <paramref name="hook"/>, only the text it keeps (line breaks for blocks always: they are white space).</summary>
    internal static string TextOfHtml(string html, ITagHook? hook = null)
    {
        var output = new StringBuilder(html.Length);
        Scan(html, piece =>
        {
            if (piece.Kind == HtmlPieceKind.Text)
            {
                if (hook is null || hook.Keeping)
                {
                    output.Append(DecodeEntities(html.Substring(piece.Start, piece.End - piece.Start)));
                }
            }
            else if (piece.Kind == HtmlPieceKind.Tag)
            {
                hook?.Tag(piece.Name, piece.Closing, piece.Attributes, piece.SelfClosing);
                if (Blocks.Contains(piece.Name))
                {
                    output.Append('\n');
                }
            }
        });
        return output.ToString();
    }

    internal enum HtmlPieceKind
    {
        Text,
        /// <summary>A comment, a doctype, CDATA, a processing instruction.</summary>
        Comment,
        /// <summary>A dropped element whole (<c>script</c>, <c>style</c>, ...): its start tag to its end tag.</summary>
        Dropped,
        /// <summary>An element's start or end tag.</summary>
        Tag,
    }

    /// <summary>A piece of HTML as <see cref="Scan"/> reads it, from <see cref="Start"/> to <see cref="End"/>; a tag's or a dropped element's name in lower case.</summary>
    internal readonly record struct HtmlPiece(
        HtmlPieceKind Kind, int Start, int End, string Name = "", bool Closing = false, string Attributes = "", bool SelfClosing = false);

    /// <summary>HTML in pieces, in order and covering all of it, as the reader's text reads it (the TypeScript SDK's <c>scanHtml</c>).</summary>
    internal static void Scan(string html, Action<HtmlPiece> visit)
    {
        var n = html.Length;
        var text = 0; // where the text not yet visited starts
        void Flush(int end)
        {
            if (end > text)
            {
                visit(new HtmlPiece(HtmlPieceKind.Text, text, end));
            }
        }
        // Each "<" that is not a tag would otherwise read on to the end again: lastGt ends the search for a ">" at once, nameFrom and
        // nameTo keep where the last tag name read ends (a "<" inside it ends there too), and ends gives where each tag closes once one
        // was never closed. The TypeScript SDK reads tags the same way.
        var lastGt = html.LastIndexOf('>');
        int nameFrom = -1, nameTo = -1;
        int[]? ends = null;
        var i = 0;
        while (i < n && (i = html.IndexOf('<', i)) >= 0)
        {
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                Flush(i);
                var comment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                var commentEnd = comment < 0 ? n : comment + 3;
                visit(new HtmlPiece(HtmlPieceKind.Comment, i, commentEnd));
                i = text = commentEnd;
                continue;
            }
            var next = i + 1 < n ? html[i + 1] : '\0';
            if (next is '!' or '?')
            {
                // <!DOCTYPE ...>, <![CDATA[...]]>, <?xml ...?>: to the next ">"
                var gt = i + 2 > lastGt ? -1 : html.IndexOf('>', i + 2);
                if (gt < 0)
                {
                    i++;
                    continue;
                }
                Flush(i);
                visit(new HtmlPiece(HtmlPieceKind.Comment, i, gt + 1));
                i = text = gt + 1;
                continue;
            }
            var closing = next == '/';
            var nameAt = closing ? i + 2 : i + 1;
            if (nameAt >= n || !IsAsciiLetter(html[nameAt]))
            {
                i++; // a "<" in the text
                continue;
            }
            var j = nameAt;
            if (nameAt > nameFrom && nameAt < nameTo)
            {
                j = nameTo;
            }
            else
            {
                while (j < n && !EndsTagName(html[j]))
                {
                    j++;
                }
                (nameFrom, nameTo) = (nameAt, j);
            }
            var close = ends is null ? TagEnd(html, j) : ends[j];
            if (close < 0)
            {
                ends ??= TagEnds(html);
                i++; // never closed: text
                continue;
            }
            Flush(i);
            var name = AsciiLower(html.Substring(nameAt, j - nameAt));
            var selfClosing = html[close - 2] == '/';
            if (!closing && Dropped.Contains(name) && !selfClosing)
            {
                var end = AfterEndTag(html, name, close);
                visit(new HtmlPiece(HtmlPieceKind.Dropped, i, end, name));
                i = text = end;
                continue;
            }
            visit(new HtmlPiece(HtmlPieceKind.Tag, i, close, name, closing, html.Substring(j, close - 1 - j), selfClosing));
            i = text = close;
        }
        Flush(n);
    }

    /// <summary>A tag name in lower case: ASCII letters only, so both SDKs agree on every name.</summary>
    private static string AsciiLower(string name)
    {
        var chars = name.ToCharArray();
        for (var k = 0; k < chars.Length; k++)
        {
            if (chars[k] is >= 'A' and <= 'Z')
            {
                chars[k] = (char)(chars[k] + 32);
            }
        }
        return new string(chars);
    }

    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    /// <summary>HTML's white space: tab, line feed, form feed, carriage return, space.</summary>
    private static bool IsHtmlSpace(char c) => c is '\t' or '\n' or '\f' or '\r' or ' ';

    private static bool EndsTagName(char c) => IsHtmlSpace(c) || c is '/' or '>';

    /// <summary>Just after the <c>&gt;</c> of a tag whose attributes start at <paramref name="from"/> (a <c>&gt;</c> in a quoted value does not end it); -1 for none.</summary>
    private static int TagEnd(string html, int from)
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
            else if (!IsHtmlSpace(c))
            {
                equals = false;
            }
        }
        return -1;
    }

    /// <summary>
    /// <see cref="TagEnd"/> for every start at once, read from the end: element k is <c>TagEnd(html, k)</c>. The scan's state at a place
    /// (in a quote, or after an <c>=</c>) decides the rest, so each state's answer at k follows from the answers at k + 1.
    /// </summary>
    internal static int[] TagEnds(string html)
    {
        var n = html.Length;
        var plain = new int[n + 1]; // no quote open and no "=" before: the state TagEnd starts in
        plain[n] = -1;
        int afterEquals = -1, inDouble = -1, inSingle = -1; // the other states' answers, at k + 1
        for (var k = n - 1; k >= 0; k--)
        {
            var c = html[k];
            var next = plain[k + 1];
            var p = c == '>' ? k + 1 : c == '=' ? afterEquals : next;
            var e = c == '>' ? k + 1 : c == '=' ? afterEquals : c == '"' ? inDouble : c == '\'' ? inSingle : IsHtmlSpace(c) ? afterEquals : next;
            inDouble = c == '"' ? next : inDouble;
            inSingle = c == '\'' ? next : inSingle;
            afterEquals = e;
            plain[k] = p;
        }
        return plain;
    }

    /// <summary>Just after the end tag <c>&lt;/name ...&gt;</c> from <paramref name="from"/> on, ignoring ASCII case; the text's end when there is none.</summary>
    private static int AfterEndTag(string html, string name, int from)
    {
        for (var k = html.IndexOf("</", from, StringComparison.Ordinal); k >= 0; k = html.IndexOf("</", k + 2, StringComparison.Ordinal))
        {
            var at = k + 2 + name.Length;
            if (at <= html.Length && AsciiLower(html.Substring(k + 2, name.Length)) == name && (at >= html.Length || EndsTagName(html[at])))
            {
                var gt = html.IndexOf('>', at);
                return gt < 0 ? html.Length : gt + 1;
            }
        }
        return html.Length;
    }

    /// <summary>HTML 4's named entities and <c>apos</c>, by name and code point; the TypeScript SDK has the same table.</summary>
    internal const string EntityTable =
        "quot 34 amp 38 apos 39 lt 60 gt 62 nbsp 160 iexcl 161 cent 162 pound 163 curren 164 yen 165 brvbar 166 sect 167 uml 168 "
        + "copy 169 ordf 170 laquo 171 not 172 shy 173 reg 174 macr 175 deg 176 plusmn 177 sup2 178 sup3 179 acute 180 micro 181 "
        + "para 182 middot 183 cedil 184 sup1 185 ordm 186 raquo 187 frac14 188 frac12 189 frac34 190 iquest 191 Agrave 192 "
        + "Aacute 193 Acirc 194 Atilde 195 Auml 196 Aring 197 AElig 198 Ccedil 199 Egrave 200 Eacute 201 Ecirc 202 Euml 203 "
        + "Igrave 204 Iacute 205 Icirc 206 Iuml 207 ETH 208 Ntilde 209 Ograve 210 Oacute 211 Ocirc 212 Otilde 213 Ouml 214 "
        + "times 215 Oslash 216 Ugrave 217 Uacute 218 Ucirc 219 Uuml 220 Yacute 221 THORN 222 szlig 223 agrave 224 aacute 225 "
        + "acirc 226 atilde 227 auml 228 aring 229 aelig 230 ccedil 231 egrave 232 eacute 233 ecirc 234 euml 235 igrave 236 "
        + "iacute 237 icirc 238 iuml 239 eth 240 ntilde 241 ograve 242 oacute 243 ocirc 244 otilde 245 ouml 246 divide 247 "
        + "oslash 248 ugrave 249 uacute 250 ucirc 251 uuml 252 yacute 253 thorn 254 yuml 255 OElig 338 oelig 339 Scaron 352 "
        + "scaron 353 Yuml 376 fnof 402 circ 710 tilde 732 Alpha 913 Beta 914 Gamma 915 Delta 916 Epsilon 917 Zeta 918 Eta 919 "
        + "Theta 920 Iota 921 Kappa 922 Lambda 923 Mu 924 Nu 925 Xi 926 Omicron 927 Pi 928 Rho 929 Sigma 931 Tau 932 Upsilon 933 "
        + "Phi 934 Chi 935 Psi 936 Omega 937 alpha 945 beta 946 gamma 947 delta 948 epsilon 949 zeta 950 eta 951 theta 952 "
        + "iota 953 kappa 954 lambda 955 mu 956 nu 957 xi 958 omicron 959 pi 960 rho 961 sigmaf 962 sigma 963 tau 964 "
        + "upsilon 965 phi 966 chi 967 psi 968 omega 969 thetasym 977 upsih 978 piv 982 ensp 8194 emsp 8195 thinsp 8201 "
        + "zwnj 8204 zwj 8205 lrm 8206 rlm 8207 ndash 8211 mdash 8212 lsquo 8216 rsquo 8217 sbquo 8218 ldquo 8220 rdquo 8221 "
        + "bdquo 8222 dagger 8224 Dagger 8225 bull 8226 hellip 8230 permil 8240 prime 8242 Prime 8243 lsaquo 8249 rsaquo 8250 "
        + "oline 8254 frasl 8260 euro 8364 image 8465 weierp 8472 real 8476 trade 8482 alefsym 8501 larr 8592 uarr 8593 "
        + "rarr 8594 darr 8595 harr 8596 crarr 8629 lArr 8656 uArr 8657 rArr 8658 dArr 8659 hArr 8660 forall 8704 part 8706 "
        + "exist 8707 empty 8709 nabla 8711 isin 8712 notin 8713 ni 8715 prod 8719 sum 8721 minus 8722 lowast 8727 radic 8730 "
        + "prop 8733 infin 8734 ang 8736 and 8743 or 8744 cap 8745 cup 8746 int 8747 there4 8756 sim 8764 cong 8773 asymp 8776 "
        + "ne 8800 equiv 8801 le 8804 ge 8805 sub 8834 sup 8835 nsub 8836 sube 8838 supe 8839 oplus 8853 otimes 8855 perp 8869 "
        + "sdot 8901 lceil 8968 rceil 8969 lfloor 8970 rfloor 8971 lang 9001 rang 9002 loz 9674 spades 9824 clubs 9827 "
        + "hearts 9829 diams 9830";

    private static readonly Lazy<Dictionary<string, string>> NamedEntities = new(() =>
    {
        var parts = EntityTable.Split(' ');
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var k = 0; k < parts.Length; k += 2)
        {
            map[parts[k]] = char.ConvertFromUtf32(int.Parse(parts[k + 1], CultureInfo.InvariantCulture));
        }
        return map;
    });

    private static readonly Regex Entity = new("&(?:#([0-9]{1,7})|#[xX]([0-9a-fA-F]{1,6})|([A-Za-z][A-Za-z0-9]{0,31}));", RegexOptions.CultureInvariant);

    /// <summary>
    /// Text with its character references decoded: the named ones of HTML 4 (and <c>&amp;apos;</c>, case as written), decimal
    /// and hex ones up to U+10FFFF but surrogates and U+0000. Anything else stays as it is.
    /// </summary>
    public static string DecodeEntities(string text)
    {
        if (text is null || text.IndexOf('&') < 0)
        {
            return text ?? "";
        }
        return Entity.Replace(text, m =>
        {
            if (m.Groups[3].Success)
            {
                return NamedEntities.Value.TryGetValue(m.Groups[3].Value, out var named) ? named : m.Value;
            }
            var code = m.Groups[1].Success
                ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)
                : int.Parse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return code is > 0 and <= 0x10FFFF and (< 0xD800 or > 0xDFFF) ? char.ConvertFromUtf32(code) : m.Value;
        });
    }

    // -- Markdown -----------------------------------------------------------------------------------

    private static readonly Regex LineBreak = new("\r\n|\r|\n", RegexOptions.CultureInvariant);
    private static readonly Regex Blank = new(@"^[ \t]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The length of a quote marker (<c>^ {0,3}&gt; ?</c>) at <paramref name="at"/>, or 0: read in place, so a line of many markers is not copied once per
    /// marker (Compliance's blind review, 22 Dec).
    /// </summary>
    internal static int QuoteAt(string line, int at)
    {
        var k = at;
        while (k < line.Length && k - at < 3 && line[k] == ' ')
        {
            k++;
        }
        if (k >= line.Length || line[k] != '>')
        {
            return 0;
        }
        k++;
        return (k < line.Length && line[k] == ' ' ? k + 1 : k) - at;
    }

    private static readonly Regex Fence = new(@"^[ \t]*(`{3,}|~{3,})([\s\S]*)$", RegexOptions.CultureInvariant);
    private static readonly Regex Definition = new(@"^ {0,3}\[([^\]^][^\]]*)\]:[ \t]*[^ \t]+(?:[ \t]+(?:""[^""]*""|'[^']*'|\([^)]*\)))?[ \t]*$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ThematicBreak = new(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.CultureInvariant);
    private static readonly Regex SetextUnderline = new(@"^ {0,3}=+[ \t]*$", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^ {0,3}#{1,6}(?:[ \t]+|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Bullet = new(@"^[ \t]*[-*+](?:[ \t]+|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Ordered = new(@"^[ \t]*([0-9]{1,9})[.)](?:[ \t]+|$)", RegexOptions.CultureInvariant);
    private static readonly Regex TaskBox = new(@"^\[[ xX]\](?:[ \t]+|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new("[ \t]+", RegexOptions.CultureInvariant);
    private static readonly Regex Autolink = new(@"\G<([A-Za-z][A-Za-z0-9+.-]{1,31}:[^\x00-\x20<>]*)>", RegexOptions.CultureInvariant);
    private static readonly Regex EmailAutolink = new(
        @"\G<([A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*)>",
        RegexOptions.CultureInvariant);

    private const string AsciiPunctuation = "!\"#$%&'()*+,-./:;<=>?@[\\]^_`{|}~";

    private enum LineKind
    {
        Text,
        Code,
        Drop,
        Row,
    }

    /// <summary>What the line before was, for the rules that depend on it (an underline, an ordered list after a paragraph).</summary>
    private enum LineState
    {
        Start,
        Blank,
        Paragraph,
        List,
        Other,
    }

    /// <summary>A piece of the text: markup is read as HTML afterwards, a literal (code, an escaped character) stays as it is.</summary>
    private readonly record struct Segment(bool Literal, string Text);

    private static readonly Segment NewLine = new(false, "\n");
    private static readonly Segment Cell = new(false, "\t");

    /// <summary>The plain text of Markdown, as a renderer shows it.</summary>
    public static string FromMarkdown(string markdown)
    {
        if (markdown is null)
        {
            throw new ArgumentNullException(nameof(markdown));
        }
        var lines = LineBreak.Split(markdown.Length > 0 && markdown[0] == Bom ? markdown.Substring(1) : markdown).ToList();
        if (lines[0] == "---")
        {
            var close = -1;
            for (var k = 1; k < lines.Count && close < 0; k++)
            {
                if (lines[k] is "---" or "...")
                {
                    close = k;
                }
            }
            if (close > 0)
            {
                lines = lines.Skip(close + 1).ToList();
            }
        }
        var kinds = lines.Select(_ => LineKind.Text).ToArray();
        var bodies = new List<string>(lines.Count);
        var definitions = new HashSet<string>(StringComparer.Ordinal);

        // Quotes, fenced code and reference definitions.
        (char Char, int Length, int Depth)? fence = null;
        for (var k = 0; k < lines.Count; k++)
        {
            var line = lines[k];
            if (fence is { } open)
            {
                var d = 0;
                var inside = 0;
                for (var q = QuoteAt(line, 0); d < open.Depth && q > 0; d++, q = QuoteAt(line, inside))
                {
                    inside += q;
                }
                line = line.Substring(inside);
                var closing = Fence.Match(line);
                if (closing.Success && closing.Groups[1].Value[0] == open.Char && closing.Groups[1].Length >= open.Length && Blank.IsMatch(closing.Groups[2].Value))
                {
                    kinds[k] = LineKind.Drop;
                    fence = null;
                }
                else
                {
                    kinds[k] = LineKind.Code;
                }
                bodies.Add(line);
                continue;
            }
            var depth = 0;
            var at = 0;
            for (var q = QuoteAt(line, 0); q > 0; q = QuoteAt(line, at))
            {
                at += q;
                depth++;
            }
            line = line.Substring(at);
            bodies.Add(line);
            var opening = Fence.Match(line);
            if (opening.Success && !(opening.Groups[1].Value[0] == '`' && opening.Groups[2].Value.IndexOf('`') >= 0))
            {
                kinds[k] = LineKind.Drop;
                fence = (opening.Groups[1].Value[0], opening.Groups[1].Length, depth);
                continue;
            }
            var definition = Definition.Match(line);
            if (definition.Success)
            {
                kinds[k] = LineKind.Drop;
                definitions.Add(LabelOf(definition.Groups[1].Value));
            }
        }
        var defined = new Definitions(definitions);

        // Tables: a header row, a delimiter row, and the rows after it.
        for (var k = 1; k < lines.Count; k++)
        {
            if (kinds[k] != LineKind.Text || kinds[k - 1] != LineKind.Text)
            {
                continue;
            }
            if (!LinearScan.IsDelimiterRow(bodies[k]) || bodies[k].IndexOf('|') < 0 || !HasPipe(bodies[k - 1]))
            {
                continue;
            }
            kinds[k - 1] = LineKind.Row;
            kinds[k] = LineKind.Drop;
            for (var r = k + 1; r < lines.Count && kinds[r] == LineKind.Text && !Blank.IsMatch(bodies[r]) && HasPipe(bodies[r]); r++)
            {
                kinds[r] = LineKind.Row;
            }
        }

        var segments = new List<Segment>();
        var previous = LineState.Start;
        for (var k = 0; k < lines.Count; k++)
        {
            var body = bodies[k];
            switch (kinds[k])
            {
                case LineKind.Code:
                    segments.Add(new Segment(true, body));
                    segments.Add(NewLine);
                    previous = LineState.Other;
                    continue;
                case LineKind.Drop:
                    previous = LineState.Other;
                    continue;
                case LineKind.Row:
                    foreach (var cell in TableCells(body))
                    {
                        Inline(cell, defined, segments);
                        segments.Add(Cell);
                    }
                    segments.Add(NewLine);
                    previous = LineState.Other;
                    continue;
            }
            if (Blank.IsMatch(body))
            {
                segments.Add(NewLine);
                previous = LineState.Blank;
                continue;
            }
            if (ThematicBreak.IsMatch(body) || (SetextUnderline.IsMatch(body) && previous == LineState.Paragraph))
            {
                previous = LineState.Other;
                continue;
            }
            var now = previous == LineState.List && body.Length > 0 && body[0] is ' ' or '\t' ? LineState.List : LineState.Paragraph;
            var heading = Heading.Match(body);
            if (heading.Success)
            {
                body = LinearScan.StripHeadingClose(body.Substring(heading.Length));
                now = LineState.Other;
            }
            else
            {
                var bullet = Bullet.Match(body);
                var ordered = bullet.Success ? null : Ordered.Match(body);
                var marker = bullet.Success ? bullet
                    : ordered is { Success: true } && (int.Parse(ordered.Groups[1].Value, CultureInfo.InvariantCulture) == 1 || previous != LineState.Paragraph)
                        ? ordered : null;
                if (marker is not null)
                {
                    body = body.Substring(marker.Length);
                    var task = TaskBox.Match(body);
                    if (task.Success)
                    {
                        body = body.Substring(task.Length);
                    }
                    now = LineState.List;
                }
            }
            Inline(body, defined, segments);
            segments.Add(NewLine);
            previous = now;
        }

        var output = new StringBuilder();
        var markup = new StringBuilder();
        foreach (var segment in segments)
        {
            if (segment.Literal)
            {
                output.Append(TextOfHtml(markup.ToString())).Append(segment.Text);
                markup.Clear();
            }
            else
            {
                markup.Append(segment.Text);
            }
        }
        return output.Append(TextOfHtml(markup.ToString())).ToString();
    }

    /// <summary>A reference label as definitions and references are matched: white space runs one space, trimmed, in lower case.</summary>
    private static string LabelOf(string label) => Spaces.Replace(label, " ").Trim(' ').ToLowerInvariant();

    /// <summary>Whether a line has a <c>|</c> that is not escaped.</summary>
    private static bool HasPipe(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '|' && (i == 0 || line[i - 1] != '\\'))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// A table row's cells, as GFM splits them: the outer pipes go, every other <c>|</c> that is not escaped separates two
    /// cells (inside code too), and <c>\|</c> is a <c>|</c> in its cell.
    /// </summary>
    private static List<string> TableCells(string row)
    {
        var s = row.Trim(' ', '\t');
        if (s.StartsWith("|", StringComparison.Ordinal))
        {
            s = s.Substring(1);
        }
        if (s.EndsWith("|", StringComparison.Ordinal) && !s.EndsWith("\\|", StringComparison.Ordinal))
        {
            s = s.Substring(0, s.Length - 1);
        }
        var cells = new List<string>();
        var cell = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '|')
            {
                cell.Append('|');
                i++;
            }
            else if (s[i] == '|')
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else
            {
                cell.Append(s[i]);
            }
        }
        cells.Add(cell.ToString());
        return cells;
    }

    internal enum TokenKind
    {
        Text,
        Literal,
        Delimiter,
    }

    internal sealed class Token
    {
        public TokenKind Kind { get; init; }

        public string Text { get; init; } = "";

        public char Char { get; init; }

        public int Length { get; init; }

        public bool Open { get; init; }

        public bool Close { get; init; }

        public bool Matched { get; set; }

        /// <summary>An open run's place in the list of open runs (<see cref="PairEmphasis"/>).</summary>
        public int Place { get; set; }

        /// <summary>An open run that a closer before it took away (<see cref="PairEmphasis"/>).</summary>
        public bool Gone { get; set; }
    }

    private static bool IsPunctuation(char c) => AsciiPunctuation.IndexOf(c) >= 0 || char.IsPunctuation(c);

    /// <summary>White space as hashing counts it (<see cref="ContentHash.Normalize"/>).</summary>
    private static bool IsSpace(char c) => char.IsWhiteSpace(c) || c is >= (char)0x1C and <= (char)0x1F;

    /// <summary>One line's inline Markdown, as segments: emphasis that pairs goes, code and escapes stay as they are.</summary>
    private static void Inline(string line, Definitions definitions, List<Segment> segments)
    {
        var tokens = Tokenize(line, definitions, 0);
        PairEmphasis(tokens);
        foreach (var t in tokens)
        {
            switch (t.Kind)
            {
                case TokenKind.Literal:
                    segments.Add(new Segment(true, t.Text));
                    break;
                case TokenKind.Text:
                    segments.Add(new Segment(false, t.Text));
                    break;
                default:
                    if (!t.Matched)
                    {
                        segments.Add(new Segment(false, new string(t.Char, t.Length)));
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Emphasis: a closing run takes the nearest opening run of its character, and the openers after that one go; runs that pair go, the others
    /// stay text. Each character keeps its own stack of open runs, so a closer finds its opener without passing the other characters' runs
    /// (many "*" openers and then many "_" closers took time growing with the product of their numbers).
    /// </summary>
    internal static void PairEmphasis(IReadOnlyList<Token> tokens)
    {
        var openers = new List<Token>(); // the open runs, in order; Gone once a closer took one before them
        var byChar = new Dictionary<char, Stack<Token>>();
        foreach (var t in tokens)
        {
            if (t.Kind != TokenKind.Delimiter)
            {
                continue;
            }
            if (t.Close && byChar.TryGetValue(t.Char, out var stack))
            {
                while (stack.Count > 0 && stack.Peek().Gone)
                {
                    stack.Pop();
                }
                if (stack.Count > 0)
                {
                    var opener = stack.Pop();
                    opener.Matched = true;
                    t.Matched = true;
                    for (var m = openers.Count - 1; m >= opener.Place; m--)
                    {
                        openers[m].Gone = true;
                    }
                    openers.RemoveRange(opener.Place, openers.Count - opener.Place);
                    continue;
                }
            }
            if (t.Open)
            {
                t.Place = openers.Count;
                openers.Add(t);
                if (!byChar.TryGetValue(t.Char, out var own))
                {
                    byChar[t.Char] = own = new Stack<Token>();
                }
                own.Push(t);
            }
        }
    }

    /// <summary>How deep link text is read for links inside it; deeper link text is read as text (and the stack stays small).</summary>
    internal const int MaxLinkDepth = 32;

    private static List<Token> Tokenize(string s, Definitions definitions, int depth)
    {
        var tokens = new List<Token>();
        var reading = new Reading(s);
        var text = new StringBuilder();
        void Push()
        {
            if (text.Length > 0)
            {
                tokens.Add(new Token { Kind = TokenKind.Text, Text = text.ToString() });
            }
            text.Clear();
        }
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length && AsciiPunctuation.IndexOf(s[i + 1]) >= 0)
            {
                Push();
                tokens.Add(new Token { Kind = TokenKind.Literal, Text = s[i + 1].ToString() });
                i += 2;
                continue;
            }
            if (c == '`')
            {
                var run = RunOf(s, i, '`');
                var close = reading.Backticks(i + run, run);
                if (close < 0)
                {
                    text.Append(s, i, run);
                    i += run;
                    continue;
                }
                var code = s.Substring(i + run, close - i - run);
                if (code.Length >= 2 && code[0] == ' ' && code[code.Length - 1] == ' ' && code.Any(ch => ch != ' '))
                {
                    code = code.Substring(1, code.Length - 2);
                }
                Push();
                tokens.Add(new Token { Kind = TokenKind.Literal, Text = code });
                i = close + run;
                continue;
            }
            if (c == '<')
            {
                var link = Autolink.Match(s, i);
                if (!link.Success)
                {
                    link = EmailAutolink.Match(s, i);
                }
                if (link.Success)
                {
                    Push();
                    tokens.Add(new Token { Kind = TokenKind.Literal, Text = link.Groups[1].Value });
                    i += link.Length;
                    continue;
                }
            }
            var image = c == '!' && i + 1 < s.Length && s[i + 1] == '[';
            if (c == '[' || image)
            {
                if (LinkAt(reading, image ? i + 1 : i, definitions) is { } link)
                {
                    Push();
                    if (depth < MaxLinkDepth)
                    {
                        tokens.AddRange(Tokenize(link.Text, definitions, depth + 1));
                    }
                    else
                    {
                        tokens.Add(new Token { Kind = TokenKind.Text, Text = link.Text });
                    }
                    i = link.End;
                    continue;
                }
            }
            if (c is '*' or '_' or '~')
            {
                var run = RunOf(s, i, c);
                var before = i > 0 ? s[i - 1] : ' ';
                var after = i + run < s.Length ? s[i + run] : ' ';
                var left = !IsSpace(after) && (!IsPunctuation(after) || IsSpace(before) || IsPunctuation(before));
                var right = !IsSpace(before) && (!IsPunctuation(before) || IsSpace(after) || IsPunctuation(after));
                Push();
                tokens.Add(new Token
                {
                    Kind = TokenKind.Delimiter, Char = c, Length = run,
                    Open = c == '_' ? left && (!right || IsPunctuation(before)) : left,
                    Close = c == '_' ? right && (!left || IsPunctuation(after)) : right,
                });
                i += run;
                continue;
            }
            text.Append(c);
            i++;
        }
        Push();
        return tokens;
    }

    /// <summary>How many <paramref name="c"/> in a row from <paramref name="at"/>.</summary>
    private static int RunOf(string s, int at, char c)
    {
        var k = at;
        while (k < s.Length && s[k] == c)
        {
            k++;
        }
        return k - at;
    }

    /// <summary>
    /// One text as <see cref="Tokenize"/> reads it, with what one pass over it found, so that no search reads the text again and again
    /// (Compliance's blind review, 22 Dec): where each run of backticks starts, the bracket depths for matching pairs, and the characters
    /// other than spaces and tabs before each place.
    /// </summary>
    internal sealed class Reading
    {
        private Dictionary<int, List<int>>? _runs;
        private int[]? _squares;
        private int[]? _rounds;
        private int[]? _solid;

        public Reading(string text) => Text = text;

        public string Text { get; }

        /// <summary>
        /// Where the next run of exactly <paramref name="length"/> backticks from <paramref name="from"/> starts, or -1. <paramref name="from"/>
        /// is never inside a run (it is just after the opening run), so the runs a search from there reads are the text's runs, listed once.
        /// </summary>
        public int Backticks(int from, int length)
        {
            var s = Text;
            if (_runs is null)
            {
                _runs = new Dictionary<int, List<int>>();
                for (var k = s.IndexOf('`'); k >= 0; k = k < s.Length ? s.IndexOf('`', k) : -1)
                {
                    var run = RunOf(s, k, '`');
                    if (!_runs.TryGetValue(run, out var list))
                    {
                        _runs[run] = list = new List<int>();
                    }
                    list.Add(k);
                    k += run;
                }
            }
            if (!_runs.TryGetValue(length, out var starts))
            {
                return -1;
            }
            var at = starts.BinarySearch(from);
            at = at >= 0 ? at : ~at;
            return at < starts.Count ? starts[at] : -1;
        }

        /// <summary>How many characters other than spaces and tabs the text has from <paramref name="from"/> to <paramref name="to"/>.</summary>
        public int Solid(int from, int to)
        {
            if (_solid is null)
            {
                _solid = new int[Text.Length + 1];
                for (var k = 0; k < Text.Length; k++)
                {
                    _solid[k + 1] = _solid[k] + (Text[k] is ' ' or '\t' ? 0 : 1);
                }
            }
            return _solid[to] - _solid[from];
        }

        /// <summary>
        /// The <paramref name="closer"/> that closes the <paramref name="opener"/> at <paramref name="at"/> (<c>[</c> and <c>]</c>, or
        /// <c>(</c> and <c>)</c>), nested pairs and escaped characters skipped; -1 for none, as one search to the end finds it, from a table.
        /// </summary>
        public int Match(int at, char opener, char closer)
        {
            var lower = opener == '[' ? _squares ??= NextLower(Text, '[', ']') : _rounds ??= NextLower(Text, '(', ')');
            var j = at + 1 < lower.Length ? lower[at + 1] : -1;
            return j < 0 ? -1 : j - 1;
        }
    }

    /// <summary>
    /// For each place i: the first place j after it where the depth of <paramref name="opener"/> over <paramref name="closer"/> is lower than at
    /// i, or -1. The depth before place k counts the characters a scan reads before k (one after a backslash is skipped). A scan from an opener
    /// at <c>at</c> reads the same characters from <c>at + 1</c> on, so its closer is the place before the first one lower than
    /// <c>at + 1</c>: what one search finds, for every opener in one pass.
    /// </summary>
    internal static int[] NextLower(string s, char opener, char closer)
    {
        var n = s.Length;
        var depths = new int[n + 1];
        var depth = 0;
        var skip = false;
        for (var k = 0; k < n; k++)
        {
            depths[k] = depth;
            if (skip)
            {
                skip = false;
                continue;
            }
            var c = s[k];
            if (c == '\\')
            {
                skip = true;
            }
            else if (c == opener)
            {
                depth++;
            }
            else if (c == closer)
            {
                depth--;
            }
        }
        depths[n] = depth;
        var lower = new int[n + 1];
        var stack = new Stack<int>(); // places after i, their depths rising from the bottom
        for (var i = n; i >= 0; i--)
        {
            while (stack.Count > 0 && depths[stack.Peek()] >= depths[i])
            {
                stack.Pop();
            }
            lower[i] = stack.Count > 0 ? stack.Peek() : -1;
            stack.Push(i);
        }
        return lower;
    }

    /// <summary>A link at <paramref name="open"/> (its <c>[</c>): inline <c>[text](...)</c>, a reference <c>[text][ref]</c> or <c>[text][]</c>, or <c>[text]</c> that is defined.</summary>
    private static (string Text, int End)? LinkAt(Reading reading, int open, Definitions definitions)
    {
        var s = reading.Text;
        var close = reading.Match(open, '[', ']');
        if (close < 0)
        {
            return null;
        }
        // The text is cut out only for a link: brackets inside brackets would copy the rest of the line once per bracket.
        string Text() => s.Substring(open + 1, close - open - 1);
        var next = close + 1 < s.Length ? s[close + 1] : '\0';
        if (next == '(')
        {
            var end = reading.Match(close + 1, '(', ')');
            return end < 0 ? null : (Text(), end + 1);
        }
        if (next == '[')
        {
            var end = reading.Match(close + 1, '[', ']');
            if (end < 0)
            {
                return null;
            }
            var (from, to) = end == close + 2 ? (open + 1, close) : (close + 2, end);
            return Defined(reading, from, to, definitions) ? (Text(), end + 1) : null;
        }
        return Defined(reading, open + 1, close, definitions) ? (Text(), close + 1) : null;
    }

    /// <summary>The labels of a text's reference definitions, and the length of the longest.</summary>
    private sealed class Definitions
    {
        public Definitions(HashSet<string> labels)
        {
            Labels = labels;
            foreach (var label in labels)
            {
                Longest = Math.Max(Longest, label.Length);
            }
        }

        public HashSet<string> Labels { get; }

        public int Longest { get; }
    }

    /// <summary>
    /// The longest text that names a definition, in UTF-16 code units, as CommonMark's 999 characters of a link label: a longer one names
    /// none, so no label is read longer than that, however long a defined label is. Every SDK uses the same number.
    /// </summary>
    internal const int MaxLabelLength = 999;

    /// <summary>
    /// Whether the reading's text from <paramref name="from"/> to <paramref name="to"/> is a defined reference label. A label is never shorter
    /// than its characters other than spaces and tabs, so a text with more of them than the longest label is not compared: nested brackets
    /// would otherwise make each label copy the rest of the line; nor is a text longer than <see cref="MaxLabelLength"/>, nor one with a
    /// <c>]</c> (a definition's label has none, so only innermost brackets are compared, and they never overlap). The TypeScript SDK reads
    /// labels the same way.
    /// </summary>
    private static bool Defined(Reading reading, int from, int to, Definitions definitions) =>
        definitions.Labels.Count > 0 && to - from <= MaxLabelLength && reading.Text.IndexOf(']', from, to - from) < 0
        && reading.Solid(from, to) <= definitions.Longest
        && definitions.Labels.Contains(LabelOf(reading.Text.Substring(from, to - from)));
}
