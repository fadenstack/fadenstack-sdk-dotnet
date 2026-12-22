using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// A server's person's folder is keyed by the server and the user id (<c>s.&lt;server key&gt;.&lt;name&gt;</c>), so two servers that give the same
/// user id never share one (OWASP ASVS 5.0 V8.2.2). The folder an earlier version kept is used in place only when every app record in it
/// names this server; one with no record, a record without a server, or records of this server and another is set aside unopened; one
/// whose records name only other servers stays untouched. The key vectors are the same in the TypeScript and Python SDKs.
/// </summary>
[Collection(PathsCollection.Name)]
public class ServerFolderTests : IDisposable
{
    private static readonly Uri A = new("https://a.example");
    private static readonly Uri B = new("https://b.example");
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-server-folders-" + Guid.NewGuid().ToString("N"));

    public ServerFolderTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        PersonFolderPreparer.ResetForTests();
    }

    public void Dispose()
    {
        FadenstackPaths.RootForTests = null;
        PersonFolderPreparer.ResetForTests();
        if (Directory.Exists(_temporary))
        {
            Directory.Delete(_temporary, true);
        }
    }

    private string Users => Path.Combine(_temporary, "data", "users");

    private static string Sha(string id) => string.Concat(SHA256.Create().ComputeHash(Encoding.UTF8.GetBytes(id)).Select(b => b.ToString("x2")));

    private static void Put(string folder, string relative, string text)
    {
        var path = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>An earlier folder of <paramref name="name"/> with a chat and the app records given (each a server address, or null for none).</summary>
    private string Earlier(string name, params string?[] servers)
    {
        var folder = Path.Combine(Users, name);
        Put(folder, Path.Combine("sessions", "docs", "chat-1.json"), "{\"a\":1}");
        for (var i = 0; i < servers.Length; i++)
        {
            Put(folder, Path.Combine("apps", "app-" + i + ".json"),
                servers[i] is { } server ? "{\"app\":\"app-" + i + "\",\"server\":\"" + server + "\"}" : "{\"app\":\"app-" + i + "\"}");
        }
        return folder;
    }

    private static Dictionary<string, byte[]> Snapshot(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => f.Substring(folder.Length), File.ReadAllBytes);

    /// <summary>A junction on Windows (mklink /J, no rights needed), a symbolic link elsewhere.</summary>
    private static void Link(string link, string target)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
#if NET
            Directory.CreateSymbolicLink(link, target);
            return;
#else
            throw new PlatformNotSupportedException("The net48 tests run on Windows.");
#endif
        }
        using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, mklink.StandardError.ReadToEnd());
    }

    private string[] Aside() => Directory.Exists(Users) ? Directory.GetDirectories(Users, "aside.*").Select(d => Path.GetFileName(d)!).ToArray() : Array.Empty<string>();

    // The shared vectors: the same normalised text and key in the TypeScript and Python SDKs (.local design of 22 Dec 2026).
    [Theory]
    [InlineData("https://Example.COM:443/", "https://example.com", "100680ad546ce6a577f42f52")]
    [InlineData("https://example.com", "https://example.com", "100680ad546ce6a577f42f52")]
    [InlineData("http://localhost:8080/api/", "http://localhost:8080/api", "82af95de8f8876e6c0b3e0f9")]
    [InlineData("http://localhost:8080/api", "http://localhost:8080/api", "82af95de8f8876e6c0b3e0f9")]
    [InlineData("https://example.com/a", "https://example.com/a", "2dce0a4c50441bfccfa9caf4")]
    [InlineData("https://example.com/b", "https://example.com/b", "d7fe568b31ae0fb9ee8a1311")]
    [InlineData("https://fadenstack.example:8443/gateway//", "https://fadenstack.example:8443/gateway", "fb027e1441de68b7dd2507e4")]
    public void The_server_key_matches_the_shared_vectors(string address, string normal, string key)
    {
        Assert.Equal(normal, FadenstackPaths.NormalServer(new Uri(address)));
        Assert.Equal(key, FadenstackPaths.ServerKey(new Uri(address)));
    }

    [Theory]
    [InlineData("https://user:secret@example.com/?q=1#f", "https://example.com")]
    [InlineData("http://example.com:80/", "http://example.com")]
    [InlineData("http://[::1]:8080/a/", "http://[::1]:8080/a")]
    [InlineData("https://Bücher.example/x/", "https://xn--bcher-kva.example/x")]
    public void The_key_drops_user_info_query_fragment_and_default_port(string address, string normal) =>
        Assert.Equal(normal, FadenstackPaths.NormalServer(new Uri(address)));

    [Theory]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///C:/x")]
    public void Only_an_http_or_https_address_has_a_key(string address) =>
        Assert.Throws<ArgumentException>(() => FadenstackPaths.ServerKey(new Uri(address)));

    [Fact]
    public void The_kept_id_carries_the_key_and_the_servers_own_id()
    {
        var kept = FadenstackPaths.ServerUserId(A, "u-1");
        Assert.Equal("s." + FadenstackPaths.ServerKey(A) + ".u-1", kept);
        Assert.True(FadenstackPaths.TryServerUser(kept, out var key, out var given));
        Assert.Equal((FadenstackPaths.ServerKey(A), "u-1"), (key, given));
        Assert.Equal("s." + FadenstackPaths.ServerKey(A) + ".u-1", FadenstackPaths.UserSegment(kept));
    }

    [Theory]
    [InlineData("s.")]
    [InlineData("s.x")]
    [InlineData("s.0123456789abcdef0123456.u")] // 23 hex characters
    [InlineData("s.0123456789ABCDEF01234567.u")] // upper case
    [InlineData("s.0123456789abcdef01234567.")] // no id
    [InlineData("S.0123456789abcdef01234567.u")]
    public void An_id_that_only_looks_like_a_kept_one_is_not_a_servers_person(string id) =>
        Assert.False(FadenstackPaths.TryServerUser(id, out _, out _));

    [Fact]
    public void A_server_id_that_starts_like_a_kept_id_is_marked_and_never_reaches_a_servers_folder()
    {
        // A server that gives "s.<another server's key>.u-1" gets that id inside its own key, never the other server's folder.
        var forged = "s." + FadenstackPaths.ServerKey(A) + ".u-1";
        Assert.Equal("governed:" + forged, FadenstackPaths.GovernedUserId(forged));
        Assert.NotEqual(FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(A, "u-1")), FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(B, forged)));
        Assert.NotEqual(FadenstackPaths.UserFolder(FadenstackPaths.ServerUserId(A, "u-1")), FadenstackPaths.UserFolder(FadenstackPaths.GovernedUserId(forged)));
    }

    [Fact]
    public void Two_servers_that_give_the_same_user_id_get_two_folders()
    {
        var a = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));
        var b = FadenstackPaths.User(FadenstackPaths.ServerUserId(B, "u-1"));
        Assert.NotEqual(a, b);
        Assert.StartsWith("s.", Path.GetFileName(a));
        Assert.StartsWith("s.", Path.GetFileName(b));
        Assert.Equal(Sha(FadenstackPaths.ServerUserId(A, "u-1")), File.ReadAllText(Path.Combine(a, "owner.sha256")));
    }

    [Fact]
    public void An_earlier_folder_whose_records_all_name_this_server_is_kept_in_place()
    {
        var earlier = Earlier("u-1", "https://a.example/", "https://A.example:443");
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        Assert.Equal(earlier, folder); // the same folder an app of an earlier version opens for "u-1"
        Assert.Equal(Path.Combine(Users, FadenstackPaths.SafeName("u-1")), folder);
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(earlier + f.Key)));
        Assert.Equal(Sha("u-1"), File.ReadAllText(Path.Combine(folder, "owner.sha256"))); // the id the folder was made for
        Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.Empty(Aside());
    }

    [Fact]
    public void A_record_of_the_api_address_counts_as_this_servers_once_the_client_said_so()
    {
        var api = new Uri("https://api.a.example/backend/");
        var earlier = Earlier("u-1", "https://api.a.example/backend", "https://a.example/");
        PersonFolderPreparer.AlsoThisServer(A, api);
        PersonFolderPreparer.AlsoThisServer(A, A); // the same address: nothing to add

        Assert.Equal(earlier, FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1")));
        Assert.Empty(Aside());
        // The API address never keys a folder of its own, and counts for this gateway only.
        Assert.Equal(PersonFolderPreparer.EarlierRecords.OtherServers, PersonFolderPreparer.RecordsOf(earlier, FadenstackPaths.ServerKey(B)));
    }

    [Theory]
    [InlineData("https://api.a.example/backend", "https://a.example/", "ThisServer")] // an unknown API address, this gateway
    [InlineData(null, "https://a.example", "ThisServer")]
    [InlineData("not an address", "https://a.example/", "ThisServer")]
    [InlineData("https://a.example/", "https://a.example/ ", "ThisServer")] // a padded gateway names none
    [InlineData("https://api.a.example/backend", "https://b.example/", "OtherServers")]
    [InlineData("https://api.a.example/backend", null, "OtherServers")] // 0.3.4: the API address only
    [InlineData(null, "ftp://a.example/", "Mixed")] // names no server at all
    public void A_record_of_this_gateway_counts_as_this_servers_whatever_API_address_it_names(string? server, string? gateway, string expected)
    {
        var folder = Path.Combine(Users, "u-1");
        var fields = new List<string> { "\"app\":\"Office\"" };
        if (server is not null)
        {
            fields.Add("\"server\":\"" + server + "\"");
        }
        if (gateway is not null)
        {
            fields.Add("\"gateway\":\"" + gateway + "\"");
        }
        Put(folder, Path.Combine("apps", "office.json"), "{" + string.Join(",", fields) + "}");

        Assert.Equal(expected, PersonFolderPreparer.RecordsOf(folder, FadenstackPaths.ServerKey(A)).ToString());
    }

    [Fact]
    public void Earlier_data_whose_records_name_only_another_server_flags_the_other_address_notice_and_stays_unopened()
    {
        var earlier = Earlier("u-1", "https://b.example");
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        Assert.True(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));
        Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(earlier).Keys.OrderBy(k => k));
    }

    [Fact]
    public void A_folder_of_the_same_id_under_another_address_flags_the_other_address_notice()
    {
        var other = FadenstackPaths.User(FadenstackPaths.ServerUserId(B, "u-1"));
        var otherId = FadenstackPaths.User(FadenstackPaths.ServerUserId(B, "u-10"));
        PersonFolderPreparer.ResetForTests();

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));
        var anotherId = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-2"));

        Assert.True(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));
        Assert.False(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(other))); // nothing was there when B's started
        Assert.False(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(anotherId))); // another id is another person
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(other), e => Path.GetFileName(e) != "owner.sha256"); // A wrote nothing into it
        Assert.True(Directory.Exists(otherId));
    }

    [Fact]
    public void No_other_address_notice_without_such_data_or_for_a_folder_that_was_there_already()
    {
        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));
        Assert.False(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));

        FadenstackPaths.User(FadenstackPaths.ServerUserId(B, "u-1"));
        PersonFolderPreparer.ResetForTests();

        Assert.Equal(folder, FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1")));
        Assert.False(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));
    }

    [Fact]
    public void Another_server_that_gives_the_same_id_never_opens_or_moves_that_folder()
    {
        var earlier = Earlier("u-1", "https://a.example");
        var before = Snapshot(earlier);

        var b = FadenstackPaths.User(FadenstackPaths.ServerUserId(B, "u-1"));

        Assert.NotEqual(earlier, b);
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(earlier).Keys.OrderBy(k => k)); // untouched: it is A's
        Assert.Empty(Aside());
        Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(b)));
        Assert.Equal(earlier, FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"))); // A still finds it
    }

    [Theory]
    [InlineData("")] // no record: which server wrote it is unknown
    [InlineData("-")] // a record without a server
    [InlineData("https://a.example -")]
    [InlineData("https://a.example https://b.example")] // this server's and another's
    [InlineData("https://b.example -")]
    public void An_earlier_folder_whose_server_is_not_this_one_alone_is_set_aside_unopened(string records)
    {
        var servers = records.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s == "-" ? null : s).ToArray();
        var earlier = Earlier("u-1", servers);
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        Assert.NotEqual(earlier, folder);
        Assert.False(Directory.Exists(earlier));
        var aside = Assert.Single(Aside());
        Assert.EndsWith(".u-1", aside);
        var moved = Path.Combine(Users, aside);
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(moved).Keys.OrderBy(k => k));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(moved + f.Key)));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
    }

    [Fact]
    public void A_record_that_cannot_be_read_counts_as_naming_no_server()
    {
        var earlier = Earlier("u-1", "https://a.example");
        Put(earlier, Path.Combine("apps", "broken.json"), "{not json");

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        Assert.NotEqual(earlier, folder);
        Assert.Single(Aside());
    }

    // Records that name no server (Compliance, 22 Dec 2026): the folder is set aside unopened and the person is told, as with a record
    // without a server. It is never kept in place, and never left as another server's.

    /// <summary>The earlier folder went aside whole and unopened, the person's new folder has the notice, and nothing calls it another server's.</summary>
    private void AssertSetAsideUnopened(string earlier, Dictionary<string, byte[]> before, string folder)
    {
        Assert.NotEqual(earlier, folder);
        Assert.False(Directory.Exists(earlier));
        var moved = Path.Combine(Users, Assert.Single(Aside()));
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(moved).Keys.OrderBy(k => k));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(moved + f.Key)));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.False(File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));
    }

    [Theory]
    [InlineData("{not json", "https://a.example")]
    [InlineData("{not json", "https://b.example")] // beside another server's record: no longer theirs alone
    [InlineData("", "https://a.example")]
    [InlineData("[]", "https://a.example")]
    [InlineData("null", "https://b.example")]
    [InlineData("\"https://a.example\"", "https://a.example")] // a string, not a record
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example\"", "https://a.example")] // cut short
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example\"}{}", "https://a.example")] // more after the record
    public void A_corrupt_record_names_no_server_and_the_folder_goes_aside_unopened(string corrupt, string beside)
    {
        var earlier = Earlier("u-1", beside);
        Put(earlier, Path.Combine("apps", "corrupt.json"), corrupt);
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        AssertSetAsideUnopened(earlier, before, folder);
    }

    [Fact]
    public void A_record_that_is_not_utf8_names_no_server()
    {
        var earlier = Earlier("u-1", "https://a.example");
        var bytes = Encoding.UTF8.GetBytes("{\"app\":\"x\",\"server\":\"https://a.example\"}");
        bytes[bytes.Length - 4] = 0xFF; // inside the address: not UTF-8
        File.WriteAllBytes(Path.Combine(earlier, "apps", "bytes.json"), bytes);
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        AssertSetAsideUnopened(earlier, before, folder);
    }

    [Theory]
    [InlineData("{\"app\":\"x\",\"server\":\"not a url\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"a.example\"}")] // no scheme
    [InlineData("{\"app\":\"x\",\"server\":\"/relative/path\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"https://\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example:99999\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"ftp://a.example\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"file:///C:/a.example\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"javascript:alert(1)\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\" https://a.example\"}")] // padded: no SDK writes that
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example \"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example\\n\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.ex\\tample\"}")]
    [InlineData("{\"app\":\"x\",\"server\":\"https://a.example\\\\x\"}")] // a backslash
    [InlineData("{\"app\":\"x\",\"server\":42}")]
    [InlineData("{\"app\":\"x\",\"server\":null}")]
    [InlineData("{\"app\":\"x\",\"server\":true}")]
    [InlineData("{\"app\":\"x\",\"server\":{\"url\":\"https://a.example\"}}")]
    [InlineData("{\"app\":\"x\",\"server\":[\"https://a.example\"]}")]
    [InlineData("{\"app\":\"x\",\"Server\":\"https://a.example\"}")] // the name is "server"
    public void A_server_value_that_is_no_plain_http_address_names_no_server_and_the_folder_goes_aside_unopened(string record)
    {
        var earlier = Earlier("u-1");
        Put(earlier, Path.Combine("apps", "app.json"), record);
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        AssertSetAsideUnopened(earlier, before, folder);
    }

    [Theory]
    [InlineData(true)] // one record over 64 KB
    [InlineData(false)] // 257 records
    public void Records_past_the_limits_are_not_read_and_the_folder_goes_aside_unopened(bool oneTooLarge)
    {
        var earlier = Earlier("u-1", "https://a.example");
        if (oneTooLarge)
        {
            Put(earlier, Path.Combine("apps", "large.json"), "{\"app\":\"large\",\"server\":\"https://a.example\"}" + new string(' ', 64 * 1024));
        }
        else
        {
            for (var i = 1; i <= 256; i++)
            {
                Put(earlier, Path.Combine("apps", "more-" + i + ".json"), "{\"app\":\"more\",\"server\":\"https://a.example\"}");
            }
        }
        var before = Snapshot(earlier);

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

        AssertSetAsideUnopened(earlier, before, folder);
    }

    [Fact]
    public void A_record_another_program_holds_open_names_no_server_and_the_person_is_told_even_when_the_folder_cannot_move()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return; // a lock that keeps others from reading is a Windows thing
        }
        var earlier = Earlier("u-1", "https://a.example");
        var before = Snapshot(earlier);
        string folder;
        using (new FileStream(Path.Combine(earlier, "apps", "app-0.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));
        }

        Assert.NotEqual(earlier, folder); // not kept: its record could not be read
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        var where = Directory.Exists(earlier) ? earlier : Path.Combine(Users, Assert.Single(Aside())); // aside, or in place if it could not move
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(where).Keys.OrderBy(k => k));
        Assert.All(before, f => Assert.Equal(f.Value, File.ReadAllBytes(where + f.Key)));
        PersonFolderPreparer.ResetForTests(); // the next start
        Assert.Equal(folder, FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1")));
    }

    // Folders of the same id under another address (Compliance, 22 Dec 2026): only s.<24 lower-case hex>.<the same name> counts, a folder
    // and not a link; another user, an id that only ends or starts the same, and a key that is no key do not.

    [Theory]
    [InlineData("the same id under another key", true)]
    [InlineData("another user", false)]
    [InlineData("an id that ends the same", false)]
    [InlineData("an id that starts the same", false)]
    [InlineData("a key in upper case", false)]
    [InlineData("a key that is no hex", false)]
    [InlineData("a short key and a dot", false)]
    [InlineData("an upper-case marker", false)]
    [InlineData("a file, not a folder", false)]
    [InlineData("a link", false)]
    public void Only_a_folder_of_the_same_id_under_a_real_key_counts_as_data_for_another_address(string kind, bool told)
    {
        var keyB = FadenstackPaths.ServerKey(B);
        var name = kind switch
        {
            "the same id under another key" or "a file, not a folder" or "a link" => "s." + keyB + ".u-1",
            "another user" => "s." + keyB + ".u-2",
            "an id that ends the same" => "s." + keyB + ".xu-1",
            "an id that starts the same" => "s." + keyB + ".u-10",
            "a key in upper case" => "s." + keyB.ToUpperInvariant() + ".u-1",
            "a key that is no hex" => "s." + new string('z', 24) + ".u-1",
            "a short key and a dot" => "s." + keyB.Substring(0, 23) + "..u-1", // as long as the real name, and it ends the same
            "an upper-case marker" => "S." + keyB + ".u-1",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var path = Path.Combine(Users, name);
        var outside = Path.Combine(_temporary, "outside");
        Directory.CreateDirectory(Users);
        if (kind == "a file, not a folder")
        {
            File.WriteAllText(path, "x");
        }
        else if (kind == "a link")
        {
            Directory.CreateDirectory(outside);
            Link(path, outside);
        }
        else
        {
            Put(path, Path.Combine("sessions", "docs", "chat-1.json"), "{\"a\":1}");
        }
        try
        {
            var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

            Assert.Equal(told, File.Exists(PersonFolderPreparer.OtherAddressNoticeFile(folder)));
            Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
            Assert.True(File.Exists(path) || Directory.Exists(path)); // neither opened nor moved
        }
        finally
        {
            if (kind == "a link")
            {
                Directory.Delete(path); // the link alone
            }
        }
    }

    [Fact]
    public void A_marked_folder_or_one_of_another_id_is_never_kept_and_goes_aside_unread_as_before()
    {
        var marked = Earlier("u-1", "https://a.example");
        Put(marked, "shared-folder.marker", "x");
        var owned = Earlier("u-2", "https://a.example");
        Put(owned, "owner.sha256", Sha("someone-else"));

        var one = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));
        var two = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-2"));

        Assert.NotEqual(marked, one);
        Assert.NotEqual(owned, two);
        Assert.False(Directory.Exists(marked));
        Assert.False(Directory.Exists(owned));
        Assert.Equal(2, Aside().Length);
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(one)));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(two)));
    }

    [Fact]
    public void A_link_in_place_of_the_earlier_folder_is_neither_kept_nor_followed()
    {
        var outside = Path.Combine(_temporary, "outside");
        Put(outside, Path.Combine("apps", "a.json"), "{\"server\":\"https://a.example\"}");
        Directory.CreateDirectory(Users);
        var link = Path.Combine(Users, "u-1");
        Link(link, outside);
        try
        {
            var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "u-1"));

            Assert.NotEqual(link, folder);
            Assert.True(File.Exists(Path.Combine(outside, "apps", "a.json")));
            Assert.Empty(Aside());
        }
        finally
        {
            Directory.Delete(link); // the link alone, not what it leads to
        }
    }

    [Fact]
    public void An_earlier_id_that_starts_like_a_kept_one_is_never_kept_in_place()
    {
        var given = "s." + FadenstackPaths.ServerKey(B) + ".u-1";
        var earlierName = FadenstackPaths.IdSegment(FadenstackPaths.EarlierGovernedUserId(given));
        var earlier = Earlier(earlierName, "https://a.example");

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, given));

        Assert.NotEqual(earlier, folder);
        Assert.StartsWith("s." + FadenstackPaths.ServerKey(A) + ".h.", Path.GetFileName(folder));
    }

    [Fact]
    public void The_folder_is_decided_once_per_process_and_again_after_a_removal()
    {
        var earlier = Earlier("u-1", "https://a.example");
        var kept = FadenstackPaths.ServerUserId(A, "u-1");
        Assert.Equal(earlier, FadenstackPaths.UserFolder(kept));

        // Another server's app of an earlier version writes its record in: this run keeps the folder it chose.
        Put(earlier, Path.Combine("apps", "other.json"), "{\"server\":\"https://b.example\"}");
        Assert.Equal(earlier, FadenstackPaths.UserFolder(kept));

        // Removed: the next use decides again, and the folder with records of two servers is no longer this person's.
        PersonFolderPreparer.Forget(Path.Combine(_temporary, "data"), kept);
        Assert.NotEqual(earlier, FadenstackPaths.UserFolder(kept));
    }

    [Fact]
    public void A_new_folder_once_made_wins_over_an_earlier_one()
    {
        var kept = FadenstackPaths.ServerUserId(A, "u-1");
        var made = FadenstackPaths.User(kept);
        PersonFolderPreparer.ResetForTests();
        Earlier("u-1", "https://a.example");

        Assert.Equal(made, FadenstackPaths.UserFolder(kept));
    }

    [Fact]
    public void An_earlier_folder_of_a_non_plain_id_is_marked_as_before()
    {
        // 0.3.4 named "a.b" by its safe name "a_b", which the plain id "a_b" has too: marked, left unopened.
        var legacy = Earlier("a_b", "https://a.example");

        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "a.b"));

        Assert.True(File.Exists(Path.Combine(legacy, "shared-folder.marker")));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.StartsWith("s." + FadenstackPaths.ServerKey(A) + ".h.", Path.GetFileName(folder));
    }

    [Fact]
    public void A_server_that_names_its_user_standalone_never_reaches_the_own_ais_folder()
    {
        Earlier("standalone", (string?)null);
        var folder = FadenstackPaths.User(FadenstackPaths.ServerUserId(A, "standalone"));

        Assert.True(Directory.Exists(Path.Combine(Users, "standalone")));
        Assert.Equal("s." + FadenstackPaths.ServerKey(A) + ".standalone", Path.GetFileName(folder));
        Assert.Empty(Aside());
    }
}
