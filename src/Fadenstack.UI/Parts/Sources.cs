using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fadenstack.UI.ViewModels;

namespace Fadenstack.UI.Parts;

/// <summary>
/// One reference an answer used. <see cref="Address"/> is the page it came from when the source has one: an <c>http</c> or <c>https</c>
/// address only, never one with a user name in it. <see cref="Site"/> is its host name without <c>www.</c>. <see cref="Chunk"/> is the
/// part of a document the source is, when the gateway says: the card writes "Part 3" in the panel's language from it, so a language
/// switch reaches it. <see cref="Detail"/> is the same text as it was written when the source came in.
/// </summary>
public sealed record Citation(string Title, string? Detail, double? Score, Uri? Address = null, int? Chunk = null)
{
    public Citation(string title, string? detail, double? score)
        : this(title, detail, score, null)
    {
    }

    /// <summary>The three parts a <see cref="Citation"/> had before 0.3.7, so a host's <c>var (title, detail, score) = citation;</c> still builds.</summary>
    public void Deconstruct(out string title, out string? detail, out double? score)
    {
        title = Title;
        detail = Detail;
        score = Score;
    }

    /// <summary>The address's host name without <c>www.</c> ("github.com"); null without an address. An international name is shown as it is sent (<c>xn--...</c>), so a look-alike cannot pass for another site.</summary>
    public string? Site => Address is { IsAbsoluteUri: true } address ? SiteOf(address) : null;

    internal static string? SiteOf(Uri address)
    {
        var host = address.IdnHost;
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Length > 4)
        {
            host = host.Substring(4);
        }
        return host.Length == 0 ? null : host;
    }
}

/// <summary>
/// A source's line in the sources card: its number, its title and its site. A row with an address opens it in one click
/// (<see cref="OpenCommand"/>); a row without one shows the same, without a link.
/// </summary>
public sealed class SourceRow : ObservableObject
{
    private readonly Action<Uri> _open;
    private UiStrings _strings;

    internal SourceRow(int number, Citation citation, UiStrings strings, Action<Uri> open)
    {
        Number = number;
        Citation = citation;
        _strings = strings;
        _open = open;
        OpenCommand = new RelayCommand(() =>
        {
            if (Citation.Address is { } address)
            {
                _open(address);
            }
        }, () => HasAddress);
    }

    public int Number { get; }

    public Citation Citation { get; }

    public string Title => Citation.Title;

    /// <summary>"Part 3" in the panel's language when the source says its part; else what the source says about the place.</summary>
    public string? Detail => Citation.Chunk is { } chunk ? _strings.Part(chunk) : Citation.Detail;

    public Uri? Address => Citation.Address;

    public bool HasAddress => Citation.Address is not null;

    /// <summary>"github.com"; empty when the source has no address.</summary>
    public string Site => Citation.Site ?? "";

    /// <summary>The line under the title: the site, then what the source says about the place ("Part 3"); empty when it has neither.</summary>
    public string Secondary => Site.Length > 0 && !string.IsNullOrEmpty(Detail) ? Site + " \u00b7 " + Detail : Site.Length > 0 ? Site : Detail ?? "";

    public bool HasSecondary => Secondary.Length > 0;

    /// <summary>What a screen reader says: "Open Search results on github.com" for a row with an address, else the title and what follows it.</summary>
    public string AccessibleName => HasAddress && Site.Length > 0 ? _strings.SourceOpenName(Title, Site) : HasSecondary ? Title + ", " + Secondary : Title;

    /// <summary>Opens the address through the panel's link hook, the one links in answers use; only <c>http</c> and <c>https</c> ever open.</summary>
    public IRelayCommand OpenCommand { get; }

    internal void Retext(UiStrings strings)
    {
        _strings = strings;
        OnPropertyChanged(string.Empty);
    }
}

/// <summary>
/// "Sources &#183; 3 sites": the pages and documents an answer used, each with its number, title and site. A source with an address opens
/// in one click. Without any address (a knowledge source of documents) it is "Used 3 references", as it always was.
/// </summary>
public sealed class CitationsPart : ResponsePart
{
    /// <summary>The most rows one card shows.</summary>
    public const int MaxRows = 100;

    /// <summary>Up to this many sites the card opens by itself; a longer list starts folded, so the answer stays in view.</summary>
    public const int OpenRows = 5;

    private UiStrings _strings;
    private Action<Uri>? _open;
    private bool _isExpanded;
    private bool _openedByPerson; // the person opened or closed it: a growing list no longer folds it on its own

    /// <param name="citations">The references, in order.</param>
    /// <param name="strings">The texts (the turn's, <see cref="ViewModels.TurnViewModel.Strings"/>); the current UI language's by default.</param>
    public CitationsPart(IEnumerable<Citation> citations, UiStrings? strings = null)
    {
        _strings = strings ?? UiStrings.Current;
        Citations = new ObservableCollection<Citation>();
        Rows = new ObservableCollection<SourceRow>();
        ToggleCommand = new RelayCommand(() =>
        {
            _openedByPerson = true;
            IsExpanded = !IsExpanded;
        });
        AddRows(citations);
        _isExpanded = HasSites && Citations.Count <= OpenRows;
    }

    public ObservableCollection<Citation> Citations { get; }

    /// <summary>The same references as lines of the card, numbered from 1.</summary>
    public ObservableCollection<SourceRow> Rows { get; }

    /// <summary>At least one source has an address: the card is "Sources · 3 sites", open, with the sites. Otherwise it is "Used 3 references", folded.</summary>
    public bool HasSites => Citations.Any(c => c.Address is not null);

    /// <summary>How many different sites the sources are from.</summary>
    public int SiteCount => Citations.Select(c => c.Site).Where(s => s is not null).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public string Title => HasSites ? _strings.SourcesTitle(SiteCount) : _strings.UsedReferences(Citations.Count);

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ShowsRows));
                OnPropertyChanged(nameof(ShowsReferences));
            }
        }
    }

    /// <summary>The numbered rows with their sites show: the card is open and the sources have addresses.</summary>
    public bool ShowsRows => _isExpanded && HasSites;

    /// <summary>The plain list of titles shows (sources without an address, as before).</summary>
    public bool ShowsReferences => _isExpanded && !HasSites;

    public IRelayCommand ToggleCommand { get; }

    internal override void Attach(TurnViewModel turn) => _open = turn.OpenAnswerLink;

    internal override void Retext(UiStrings strings)
    {
        _strings = strings;
        foreach (var row in Rows)
        {
            row.Retext(strings);
        }
        base.Retext(strings);
    }

    internal void Add(IEnumerable<Citation> more)
    {
        var hadSites = HasSites;
        AddRows(more);
        if (!hadSites && HasSites && Citations.Count <= OpenRows)
        {
            IsExpanded = true;
        }
        else if (IsExpanded && Citations.Count > OpenRows && !_openedByPerson)
        {
            IsExpanded = false;
        }
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(HasSites));
        OnPropertyChanged(nameof(SiteCount));
        OnPropertyChanged(nameof(ShowsRows));
        OnPropertyChanged(nameof(ShowsReferences));
    }

    private void AddRows(IEnumerable<Citation> citations)
    {
        foreach (var citation in citations)
        {
            if (Citations.Count >= MaxRows)
            {
                break;
            }
            Citations.Add(citation);
            Rows.Add(new SourceRow(Citations.Count, citation, _strings, OpenAddress));
        }
    }

    private void OpenAddress(Uri address) => _open?.Invoke(address);
}
