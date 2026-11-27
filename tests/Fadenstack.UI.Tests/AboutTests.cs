using System.Globalization;
using Fadenstack.Agents;
using Fadenstack.Agents.Tests;
using Fadenstack.Models;
using Fadenstack.UI.Services;
using Fadenstack.UI.ViewModels;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>The links to fadenstack.com: <c>ref</c> and the SDK's major.minor, nothing else.</summary>
public class AboutLinksTests
{
    [Theory]
    [InlineData("office", "office")]
    [InlineData("chrome", "chrome")]
    [InlineData("nextcloud", "nextcloud")]
    [InlineData("my-app2", "my-app2")]
    [InlineData("a1-b2-c3", "a1-b2-c3")]
    [InlineData("abcdefghij0123456789", "abcdefghij0123456789")] // 20 characters
    [InlineData("abcdefghij0123456789x", "sdk")] // 21
    [InlineData(null, "sdk")]
    [InlineData("", "sdk")]
    [InlineData("Office", "sdk")]
    [InlineData("office app", "sdk")]
    [InlineData("office_app", "sdk")]
    [InlineData("-office", "sdk")]
    [InlineData("office-", "sdk")]
    [InlineData("office--app", "sdk")]
    [InlineData("office\n", "sdk")]
    [InlineData("büro", "sdk")]
    [InlineData("office&v=9", "sdk")]
    [InlineData("anna.example.com", "sdk")]
    public void The_hosts_app_name_is_kept_only_when_it_is_short_lower_case_words_joined_by_hyphens(string? refSource, string expected)
    {
        Assert.Equal(expected, AboutLinks.Source(refSource));
    }

    [Theory]
    [InlineData("0.4.5", "0.4")]
    [InlineData("0.2.0-rc.3", "0.2")]
    [InlineData("0.2.1+4ac729f", "0.2")]
    [InlineData("1.10", "1.10")]
    [InlineData("v2.3.1", "2.3")]
    [InlineData("02.05.1", "2.5")]
    [InlineData("1", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("next", null)]
    [InlineData("1.2x", null)]
    public void The_version_a_link_carries_is_its_first_two_numbers(string? version, string? expected)
    {
        Assert.Equal(expected, AboutLinks.MajorMinor(version));
    }

    [Fact]
    public void The_links_carry_where_they_were_opened_and_the_sdks_major_minor()
    {
        Assert.Equal("https://fadenstack.com/?ref=sdk-panel&v=0.2", AboutLinks.PanelWebsite(null, "0.2.0-rc.3").AbsoluteUri);
        Assert.Equal("https://fadenstack.com/?ref=office-panel&v=0.2", AboutLinks.PanelWebsite("office", "0.2.1").AbsoluteUri);
        Assert.Equal("https://fadenstack.com/?ref=office-about&v=0.2", AboutLinks.AboutWebsite("office", "0.2.1").AbsoluteUri);
        Assert.Equal("https://developers.fadenstack.com/?ref=chrome-about&v=1.4", AboutLinks.AboutDeveloperDocs("chrome", "1.4.0").AbsoluteUri);
        Assert.Equal("https://fadenstack.com/support/?ref=office-about&v=0.3", AboutLinks.AboutSupport("office", "0.3.0").AbsoluteUri);
        Assert.Equal("https://fadenstack.com/?ref=sdk-about&v=0.2", AboutLinks.AboutWebsite("Anna's Laptop", "0.2.1").AbsoluteUri);
    }

    [Fact]
    public void Without_a_version_the_link_leaves_v_out()
    {
        Assert.Equal("https://fadenstack.com/?ref=sdk-panel", AboutLinks.PanelWebsite("sdk", "").AbsoluteUri);
        Assert.Equal("https://developers.fadenstack.com/?ref=sdk-about", AboutLinks.AboutDeveloperDocs(null, null).AbsoluteUri);
        Assert.Equal("https://fadenstack.com/support/?ref=sdk-about", AboutLinks.AboutSupport(null, null).AbsoluteUri);
    }

    [Theory]
    [InlineData("https://ai.example.internal", "https://ai.example.internal/help/", "https://ai.example.internal")]
    [InlineData("https://ai.example.internal/", "https://ai.example.internal/help/", "https://ai.example.internal")]
    [InlineData("https://host.example:8443/faden", "https://host.example:8443/faden/help/", "https://host.example:8443/faden")]
    [InlineData("https://anna:secret@ai.example.internal/?token=x#top", "https://ai.example.internal/help/", "https://ai.example.internal")]
    [InlineData("http://192.0.2.10:8090", "http://192.0.2.10:8090/help/", "http://192.0.2.10:8090")]
    public void Help_is_the_organisations_own_server_without_a_ref(string server, string help, string shown)
    {
        Assert.Equal(help, AboutLinks.Help(new Uri(server))!.AbsoluteUri);
        Assert.Equal(shown, AboutLinks.ServerText(new Uri(server)));
    }

    [Fact]
    public void No_help_link_without_a_web_server()
    {
        Assert.Null(AboutLinks.Help(null));
        Assert.Null(AboutLinks.Help(new Uri("file:///C:/temp/")));
        Assert.Equal("", AboutLinks.ServerText(null));
    }
}

/// <summary>About in the chat: the agent, the app, the SDK, the server, the links, "Copy details", the footer's link.</summary>
public class AboutTests
{
    private static readonly string V = AboutLinks.MajorMinor(SdkInfo.Version) is { } v ? "&v=" + v : "";

    private static AgentChatViewModel Chat(Gateway gateway, Action<AgentChatOptions>? configure = null, Action<AgentBuilder>? build = null,
        IClipboard? clipboard = null)
    {
        var broker = new ApprovalBroker();
        var builder = gateway.Builder().UseApprovals(broker);
        build?.Invoke(builder);
        var options = new AgentChatOptions
        {
            RenderInterval = TimeSpan.Zero,
            Preferences = new MemoryPreferenceStore(),
            AutomaticLanguage = CultureInfo.GetCultureInfo("en-GB"),
            Clipboard = clipboard ?? new NoClipboard(),
        };
        configure?.Invoke(options);
        return new AgentChatViewModel(builder.Build(), broker, InlineDispatcher.Instance, options);
    }

    [Fact]
    public async Task About_shows_the_agent_the_app_the_sdk_and_the_server()
    {
        var chat = Chat(new Gateway(), build: b => b.DescribeApp(new AppDescription { Name = "Viewer add-in", Version = "2.1.0" }));
        await chat.InitializeAsync();
        var about = chat.About;
        Assert.Equal(("Docs", "Version 3", "qwen3-32b", "Version 3 · Model: qwen3-32b"), (about.AgentName, about.VersionText, about.Model, about.AgentDetail));
        Assert.False(about.IsDraft);
        Assert.Equal("Runs in the app \"Viewer add-in\" 2.1.0", about.AppText);
        Assert.Equal($"Fadenstack SDK {SdkInfo.Version} (.NET)", about.SdkText);
        Assert.Equal(("https://faden.test", "Server: https://faden.test"), (about.Server, about.ServerText));
        Assert.Equal(new[] { "Help", "Fadenstack", "Help and contact", "Developer docs", "Impressum" }, about.Links.Select(l => l.Label));
        Assert.Equal(new[]
            {
                "https://faden.test/help/", "https://fadenstack.com/?ref=sdk-about" + V, "https://fadenstack.com/support/?ref=sdk-about" + V,
                "https://developers.fadenstack.com/?ref=sdk-about" + V, "https://fadenstack.com/impressum/?ref=sdk-about" + V,
            },
            about.Links.Select(l => l.Url.AbsoluteUri));
        Assert.Equal("Help (opens in your browser)", about.Links[0].Name);
        Assert.Equal("Fadenstack is a product of Emagin8 UG (haftungsbeschränkt)", about.PublisherText);
    }

    [Fact]
    public void About_is_there_before_the_agent_starts_without_its_lines()
    {
        var chat = Chat(new Gateway());
        Assert.False(chat.About.HasAgent);
        Assert.Equal(("", "", ""), (chat.About.VersionText, chat.About.ModelText, chat.About.AppText));
        Assert.Equal(new[] { $"Fadenstack SDK {SdkInfo.Version} (.NET)", "Server: https://faden.test" },
            chat.About.Details.Split(new[] { Environment.NewLine }, StringSplitOptions.None));
        Assert.Equal(5, chat.About.Links.Count);
        Assert.Equal("Fadenstack is a product of Emagin8 UG (haftungsbeschränkt)", chat.About.PublisherText);
    }

    [Fact]
    public void A_draft_says_so_instead_of_a_version_and_an_unknown_model_is_left_out()
    {
        var strings = UiStrings.For(CultureInfo.GetCultureInfo("en"));
        var draft = AboutInfo.Create(new AgentProfile { Name = "Docs", Version = 4, Draft = true }, null, "0.2.0-rc.3", null, null, strings);
        Assert.Equal(("Draft", "", "Draft", true), (draft.VersionText, draft.ModelText, draft.AgentDetail, draft.IsDraft));
        Assert.Equal("Fadenstack SDK 0.2.0-rc.3 (.NET)", draft.SdkText);
        Assert.Equal("", draft.ServerText);
        Assert.Equal(new[] { "Fadenstack", "Help and contact", "Developer docs", "Impressum" }, draft.Links.Select(l => l.Label)); // no server: no Help
        Assert.Equal("https://fadenstack.com/?ref=sdk-about&v=0.2", draft.Links[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task Copy_details_copies_the_agent_its_version_and_model_the_app_the_sdk_and_the_server_one_per_line()
    {
        var clipboard = new NoClipboard();
        var chat = Chat(new Gateway(), build: b => b.DescribeApp(new AppDescription { Name = "Viewer add-in", Version = "2.1.0" }), clipboard: clipboard);
        await chat.InitializeAsync();
        chat.CopyDetailsCommand.Execute(null);
        Assert.Equal(new[]
        {
            "Agent: Docs",
            "Version 3",
            "Model: qwen3-32b",
            "Runs in the app \"Viewer add-in\" 2.1.0",
            $"Fadenstack SDK {SdkInfo.Version} (.NET)",
            "Server: https://faden.test",
        }, clipboard.LastText!.Split(new[] { Environment.NewLine }, StringSplitOptions.None));
    }

    [Fact]
    public async Task About_opens_from_the_settings_closes_them_and_closes_again()
    {
        var chat = Chat(new Gateway());
        await chat.InitializeAsync();
        chat.IsSettingsOpen = true;
        chat.OpenAboutCommand.Execute(null);
        Assert.Equal((true, false), (chat.IsAboutOpen, chat.IsSettingsOpen));
        chat.CloseAboutCommand.Execute(null);
        Assert.False(chat.IsAboutOpen);
    }

    [Fact]
    public async Task A_link_opens_through_the_skins_hook_and_the_view_model_opens_nothing_itself()
    {
        var chat = Chat(new Gateway());
        await chat.InitializeAsync();
        var opened = new List<Uri>();
        chat.LinkRequested += (_, url) => opened.Add(url);
        chat.OpenLinkCommand.Execute(chat.About.Links[1]);
        chat.OpenLinkCommand.Execute(chat.BrandingLink);
        Assert.False(chat.OpenLinkCommand.CanExecute(null));
        Assert.Equal(new[] { "https://fadenstack.com/?ref=sdk-about" + V, "https://fadenstack.com/?ref=sdk-panel" + V }, opened.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public async Task The_footer_link_goes_to_the_website_with_the_panels_ref_and_branding_off_hides_only_it()
    {
        var chat = Chat(new Gateway());
        await chat.InitializeAsync();
        Assert.True(chat.Branding);
        Assert.Equal(("Fadenstack", "https://fadenstack.com/?ref=sdk-panel" + V), (chat.BrandingLink!.Label, chat.BrandingLink.Url.AbsoluteUri));
        Assert.Equal("Fadenstack (opens in your browser)", chat.BrandingLink.Name);

        var plain = Chat(new Gateway(), o => o.Branding = false);
        await plain.InitializeAsync();
        Assert.False(plain.Branding);
        Assert.Null(plain.BrandingLink);
        plain.OpenAboutCommand.Execute(null);
        Assert.True(plain.IsAboutOpen); // About stays
        Assert.Contains(plain.About.Links, l => l.Label == "Fadenstack");
    }

    [Fact]
    public async Task The_host_names_its_app_for_the_ref_and_a_name_that_is_not_allowed_is_sdk()
    {
        var office = Chat(new Gateway(), o => o.RefSource = "office");
        await office.InitializeAsync();
        Assert.Equal("https://fadenstack.com/?ref=office-panel" + V, office.BrandingLink!.Url.AbsoluteUri);
        Assert.Equal(
            new[]
            {
                "https://fadenstack.com/?ref=office-about" + V, "https://fadenstack.com/support/?ref=office-about" + V,
                "https://developers.fadenstack.com/?ref=office-about" + V, "https://fadenstack.com/impressum/?ref=office-about" + V,
            },
            office.About.Links.Skip(1).Select(l => l.Url.AbsoluteUri));

        var named = Chat(new Gateway(), o => o.RefSource = "Contoso Word");
        Assert.Equal("https://fadenstack.com/?ref=sdk-panel" + V, named.BrandingLink!.Url.AbsoluteUri);
    }

    [Fact]
    public async Task No_link_to_fadenstack_com_carries_the_server_the_agent_the_app_or_the_user()
    {
        var gateway = new Gateway(userLanguage: "de");
        var chat = Chat(gateway, o => o.RefSource = "office", b => b.DescribeApp(new AppDescription { Name = "Viewer add-in", Version = "2.1.0" }));
        await chat.InitializeAsync();
        var outside = chat.About.Links.Concat(new[] { chat.BrandingLink! }).Where(l => l.Url.Host.EndsWith("fadenstack.com")).ToList();
        Assert.Equal(
            new[] { "?ref=office-about" + V, "?ref=office-about" + V, "?ref=office-about" + V, "?ref=office-about" + V, "?ref=office-panel" + V },
            outside.Select(l => l.Url.Query));
        Assert.Equal(new[] { "/", "/support/", "/", "/impressum/", "/" }, outside.Select(l => l.Url.AbsolutePath));
        Assert.All(outside, l => Assert.Equal("", l.Url.Fragment));
    }

    private static readonly Dictionary<string, string> ChromeNames = new() { ["de"] = "Chrome-Erweiterung", ["zh-Hans"] = "Chrome 扩展" };
    private static readonly Dictionary<string, string> WordNames = new() { ["de"] = "Word-Add-in", ["zh-Hans"] = "Word 加载项" };

    [Theory]
    [InlineData("en", "Chrome extension", "Runs in the app \"Chrome extension\" 1.3.0", "Runs in the app \"Chrome extension\"")]
    [InlineData("de", "Chrome-Erweiterung", "Läuft in der App „Chrome-Erweiterung“ 1.3.0", "Läuft in der App „Chrome-Erweiterung“")]
    [InlineData("de-AT", "Chrome-Erweiterung", "Läuft in der App „Chrome-Erweiterung“ 1.3.0", "Läuft in der App „Chrome-Erweiterung“")]
    [InlineData("zh-Hans", "Chrome 扩展", "运行于应用“Chrome 扩展” 1.3.0", "运行于应用“Chrome 扩展”")]
    [InlineData("fr", "Chrome extension", "Fonctionne dans l'application «\u00a0Chrome extension\u00a0» 1.3.0", "Fonctionne dans l'application «\u00a0Chrome extension\u00a0»")]
    [InlineData("es", "Chrome extension", "Funciona en la aplicación «Chrome extension» 1.3.0", "Funciona en la aplicación «Chrome extension»")]
    public void About_quotes_only_the_name_in_the_display_name_of_the_language_and_the_version_follows(string language, string shown, string withVersion, string withoutVersion)
    {
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var chrome = new AppDescription { Name = "Chrome extension", Version = "1.3.0", DisplayNames = ChromeNames };

        Assert.Equal(withVersion, AboutInfo.Create(null, chrome, "1", null, null, strings).AppText);
        Assert.Equal(withoutVersion, AboutInfo.Create(null, chrome with { Version = "" }, "1", null, null, strings).AppText);
        Assert.Contains(shown, withVersion);
    }

    [Fact]
    public void About_says_the_name_when_there_is_no_display_name_for_the_language_or_none_at_all()
    {
        var de = UiStrings.For(CultureInfo.GetCultureInfo("de"));
        var zh = UiStrings.For(CultureInfo.GetCultureInfo("zh-Hans"));
        var word = new AppDescription { Name = "Word add-in", Version = "2.1" };

        Assert.Equal("Läuft in der App „Word add-in“ 2.1", AboutInfo.Create(null, word, "1", null, null, de).AppText);
        Assert.Equal("运行于应用“Word add-in” 2.1", AboutInfo.Create(null, word, "1", null, null, zh).AppText);
        Assert.Equal("Läuft in der App „Word-Add-in“ 2.1", AboutInfo.Create(null, word with { DisplayNames = WordNames }, "1", null, null, de).AppText);
        Assert.Equal("运行于应用“Word 加载项” 2.1", AboutInfo.Create(null, word with { DisplayNames = WordNames }, "1", null, null, zh).AppText);
        Assert.Equal("Läuft in der App „Word add-in“ 2.1", AboutInfo.Create(null, word with { DisplayNames = new Dictionary<string, string> { ["fr"] = "Complément Word" } }, "1", null, null, de).AppText);
        Assert.Equal("", AboutInfo.Create(null, new AppDescription { Version = "1" }, "1", null, null, de).AppText); // a version alone says nothing
    }

    [Fact]
    public async Task The_chat_says_the_display_name_in_the_panels_language_and_the_manifest_app_stays_named()
    {
        var chat = Chat(new Gateway(), build: b => b.DescribeApp(new AppDescription { Name = "Chrome extension", Version = "1.3.0", DisplayNames = ChromeNames }));
        await chat.InitializeAsync();
        Assert.Equal("Runs in the app \"Chrome extension\" 1.3.0", chat.About.AppText);
        await chat.SetLanguageAsync("de");
        Assert.Equal("Läuft in der App „Chrome-Erweiterung“ 1.3.0", chat.About.AppText);
        await chat.SetLanguageAsync("zh-Hans");
        Assert.Equal("运行于应用“Chrome 扩展” 1.3.0", chat.About.AppText);
    }

    [Fact]
    public async Task About_and_the_footer_link_follow_the_panels_language()
    {
        var chat = Chat(new Gateway(), build: b => b.DescribeApp(new AppDescription { Name = "Viewer add-in", Version = "2.1.0" }));
        await chat.InitializeAsync();
        await chat.SetLanguageAsync("de");
        Assert.Equal(("Version 3 · Modell: qwen3-32b", "Läuft in der App „Viewer add-in“ 2.1.0", "Server: https://faden.test"),
            (chat.About.AgentDetail, chat.About.AppText, chat.About.ServerText));
        Assert.Equal(new[] { "Hilfe", "Fadenstack", "Hilfe und Kontakt", "Entwicklerdokumentation", "Impressum" }, chat.About.Links.Select(l => l.Label));
        Assert.Equal("Fadenstack ist ein Produkt der Emagin8 UG (haftungsbeschränkt)", chat.About.PublisherText);
        Assert.Equal("Hilfe (öffnet sich im Browser)", chat.About.Links[0].Name);
        Assert.Equal("Fadenstack (öffnet sich im Browser)", chat.BrandingLink!.Name);
        Assert.Equal(("Info", "Details kopieren"), (chat.Strings.About, chat.Strings.CopyDetails));

        await chat.SetLanguageAsync("zh-Hans");
        Assert.Equal("版本 3 · 模型：qwen3-32b", chat.About.AgentDetail);
        await chat.SetLanguageAsync("fr");
        Assert.Equal("Version 3 · Modèle\u00a0: qwen3-32b", chat.About.AgentDetail);
        await chat.SetLanguageAsync("es");
        Assert.Equal("Borrador", AboutInfo.Create(new AgentProfile { Name = "Docs", Draft = true }, null, "", null, null, chat.Strings).VersionText);
    }

    [Theory]
    [InlineData("en", "Help and contact")]
    [InlineData("de", "Hilfe und Kontakt")]
    [InlineData("fr", "Aide et contact")]
    [InlineData("es", "Ayuda y contacto")]
    [InlineData("zh-Hans", "帮助与联系")]
    public void Help_and_contact_is_in_the_five_languages(string language, string label)
    {
        var about = AboutInfo.Create(null, null, "0.3.0", null, null, UiStrings.For(CultureInfo.GetCultureInfo(language)));
        var link = Assert.Single(about.Links, l => l.Url.AbsoluteUri == "https://fadenstack.com/support/?ref=sdk-about&v=0.3");
        Assert.Equal(label, link.Label);
    }

    [Theory]
    [InlineData("en", "Fadenstack is a product of Emagin8 UG (haftungsbeschränkt)", "Impressum", "note")]
    [InlineData("de", "Fadenstack ist ein Produkt der Emagin8 UG (haftungsbeschränkt)", "Impressum", "Hinweis")]
    [InlineData("fr", "Fadenstack est un produit de la société Emagin8 UG (haftungsbeschränkt)", "Mentions légales", "note")]
    [InlineData("es", "Fadenstack es un producto de Emagin8 UG (haftungsbeschränkt)", "Aviso legal", "nota")]
    [InlineData("zh-Hans", "Fadenstack 是 Emagin8 UG (haftungsbeschränkt) 的产品", "法律声明", "提示")]
    public void About_names_who_makes_Fadenstack_and_links_its_Impressum_last_in_the_five_languages(string language, string publisher, string label,
        string noticeRole)
    {
        // DDG § 5: the company and its Impressum, two clicks at most from the panel; the labels are the website footer's.
        var strings = UiStrings.For(CultureInfo.GetCultureInfo(language));
        var about = AboutInfo.Create(new AgentProfile { Name = "Docs", Version = 4 }, null, "0.3.1", new Uri("https://ai.example.internal"), "office", strings);
        Assert.Equal(publisher, about.PublisherText);
        Assert.Equal((label, "https://fadenstack.com/impressum/?ref=office-about&v=0.3"), (about.Links[^1].Label, about.Links[^1].Url.AbsoluteUri));
        Assert.Equal(noticeRole, strings.NoticeRole);
        Assert.DoesNotContain("Emagin8", about.Details); // "Copy details" is for a support request: the agent, the app, the SDK, the server
    }

    [Fact]
    public void About_names_a_server_and_links_its_Help_or_names_the_persons_own_model_endpoint_and_links_no_Help()
    {
        var strings = UiStrings.For(CultureInfo.GetCultureInfo("en"));
        var profile = new AgentProfile { Name = "Docs", Version = 4 };

        var governed = AboutInfo.Create(profile, null, "0.3.0", new Uri("https://ai.example.internal"), AgentConnection.Governed, null, strings);
        var standalone = AboutInfo.Create(profile, null, "0.3.0", new Uri("http://localhost:11434/v1"), AgentConnection.Standalone, null, strings);

        Assert.Equal((AgentConnection.Governed, "Server: https://ai.example.internal"), (governed.Connection, governed.ServerText));
        Assert.Contains(governed.Links, l => l.Label == "Help");
        Assert.Equal(AgentConnection.Standalone, standalone.Connection);
        Assert.StartsWith("Model endpoint: http://localhost:11434", standalone.ServerText);
        Assert.DoesNotContain(standalone.Links, l => l.Label == "Help");
        Assert.Contains(governed.Links, l => l.Label == "Help and contact");
        Assert.Contains(standalone.Links, l => l.Label == "Help and contact");
        Assert.Equal("Modell-Endpunkt: x", UiStrings.For(CultureInfo.GetCultureInfo("de")).AboutEndpoint("x"));
    }
}
