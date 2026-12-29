namespace Fadenstack.Skills;

/// <summary>
/// The skills that teach a model to use the chat's cards (sdk 0.3.7), as bundled skills an app adds to <see cref="SkillsOptions.Bundled"/>:
/// <c>skills.AddChatCardSkills()</c>. One skill for each card the model can act on. They sit in this package because a
/// <see cref="BundledSkill"/> lives here and the packages that make the cards (<c>Fadenstack.Agents</c>, <c>Fadenstack.UI</c>) cannot see it.
/// <para>
/// Pass the names to take only those. Each text is short (under 350 words), ASCII only, with its
/// examples on made-up data, and it is plain instructions that never change a tool's class or a grant (skill text is untrusted by the
/// module either way).
/// </para>
/// </summary>
public static class ChatCardSkills
{
    /// <summary>The sources card: how to cite what a tool gave the model.</summary>
    public const string SourcesName = "chat-sources";

    /// <summary>The skill for the sources card: how to cite web pages and documents a tool gave the model.</summary>
    public static BundledSkill Sources { get; } = new(
        SourcesName,
        "Cites the web pages and documents a tool gave you, so the Sources card and your answer agree "
        + "(sources, citations, references, links; Quellen, Quellenangaben, Belege, Links; sources, citations, références, liens; "
        + "fuentes, citas, referencias, enlaces).",
        SourcesText())
    {
        // Words a person uses when they ask for sources: then the text comes into the turn even where the app lists no skills.
        FadenYaml = "trigger_rules:\n  keywords: [sources, cite, citations, references, Quellen, Quellenangaben, Belege, citer, références, "
            + "fuentes, citar, citas, referencias]\n",
    };

    /// <summary>Every skill of this package, in a fixed order.</summary>
    public static IReadOnlyList<BundledSkill> All { get; } = new[] { Sources };

    /// <summary>
    /// Adds the chat-card skills to <paramref name="options"/> (<see cref="SkillsOptions.Bundled"/>): all of them, or only those whose
    /// names are given (<see cref="SourcesName"/>). A skill the app has already added under that name stays as it is.
    /// </summary>
    /// <exception cref="ArgumentException">A name is not one of this package's skills.</exception>
    public static SkillsOptions AddChatCardSkills(this SkillsOptions options, params string[] names)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }
        var chosen = names is { Length: > 0 } ? names.Select(Find).ToList() : All.ToList();
        foreach (var skill in chosen)
        {
            if (!options.Bundled.Any(b => string.Equals(b.Name, skill.Name, StringComparison.Ordinal)))
            {
                options.Bundled.Add(skill);
            }
        }
        return options;
    }

    private static BundledSkill Find(string name) =>
        All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal))
        ?? throw new ArgumentException($"'{name}' is not a chat-card skill. The names are: {string.Join(", ", All.Select(s => s.Name))}.", nameof(name));

    private static string SourcesText() => $@"# Cite your sources

The app may show a Sources card under your answer. You do not make it and you cannot call it.

## When to cite
- Cite a fact that came from a web page or a document a tool gave you.
- Do not cite a source no tool gave you.
- Do not cite facts from the chat itself.

## What the person sees
- A card headed ""Sources"" with the number of sites.
- One numbered row for each source, with its title and its site.
- A click on a row opens the page. Only http and https addresses open.
- A source without an address shows as plain text.
- The card appears only when the server sends sources. So link each page in the sentence that uses it.

## How to cite in your answer
- Say where a fact came from, in words: According to ""Harbor tide tables"", high tide is at 06:40.
- Link a page in Markdown when you have its address: [Harbor tide tables](https://example.org/tides).
- Copy the address exactly as the source or search result gave it. Never shorten, repair or invent one.
- Do not link an address that appears only inside a page's text, such as a sign-in link. Link the source's own address instead.
- Never link an address with a key, token, password or signature in it, such as ?token=, ?key= or &sig=.
- Keep it short. One citation for each claim is enough, even when two sources agree.

## What you get back
Nothing. There is no tool for this card.

## Common mistakes
- Citing by number. You do not see the card's numbers.
- Listing every address at the end of the answer. The card already lists the sources.
- Making up a title or an address that no tool returned.
- Writing ""see the card"" when no card appeared.
".Replace("\r\n", "\n");
}
