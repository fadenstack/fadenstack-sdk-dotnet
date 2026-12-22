using System.Security.Cryptography;
using System.Text;
using Fadenstack.Storage;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// Person folders: one folder per exact id. A plain id keeps its name; any other id gets a name with a hash of the exact id; a folder two ids may
/// share is set aside unopened, and the person starts in a fresh one.
/// </summary>
[Collection(PathsCollection.Name)]
public class PersonFolderTests : IDisposable
{
    private const string MarkerText = "This folder may hold data of more than one identity. The Fadenstack SDK leaves it unopened.\n";
    private readonly string _temporary = Path.Combine(Path.GetTempPath(), "faden-person-folders-" + Guid.NewGuid().ToString("N"));

    public PersonFolderTests()
    {
        FadenstackPaths.RootForTests = _temporary;
        PersonFolderPreparer.ResetForTests();
    }

    public void Dispose()
    {
        FadenstackPaths.RootForTests = null;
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

    private static Dictionary<string, byte[]> Snapshot(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(f => f.Substring(folder.Length), File.ReadAllBytes);

    [Theory]
    [InlineData("0b6d3c1e-5a4f-4f0e-9c1a-2d3e4f5a6b7c")]
    [InlineData("standalone")]
    [InlineData("a_b-c")]
    [InlineData("a")]
    public void A_plain_id_keeps_its_own_folder_name(string id)
    {
        Assert.True(FadenstackPaths.IsPlainId(id));
        Assert.Equal(id, FadenstackPaths.UserSegment(id));
    }

    [Fact]
    public void A_plain_id_of_64_characters_keeps_its_name_and_one_of_65_does_not()
    {
        var sixtyFour = new string('a', 64);
        Assert.True(FadenstackPaths.IsPlainId(sixtyFour));
        Assert.Equal(sixtyFour, FadenstackPaths.UserSegment(sixtyFour));
        Assert.False(FadenstackPaths.IsPlainId(new string('a', 65)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ann")]
    [InlineData("aNn")]
    [InlineData("j.doe")]
    [InlineData("j:doe")]
    [InlineData("j|doe")]
    [InlineData("j doe")]
    [InlineData("j\u00f6rg")]
    [InlineData("con")]
    [InlineData("nul")]
    [InlineData("com1")]
    [InlineData("governed:abc")]
    public void Any_other_id_gets_a_name_with_a_hash_of_the_exact_id(string id)
    {
        Assert.False(FadenstackPaths.IsPlainId(id));
        var segment = FadenstackPaths.UserSegment(id);
        var rest = id.StartsWith("governed:", StringComparison.Ordinal) ? id.Substring("governed:".Length) : id;
        if (FadenstackPaths.IsPlainId(rest))
        {
            Assert.Equal("governed." + rest, segment);
        }
        else
        {
            Assert.Contains("h." + Sha(rest).Substring(0, 20) + ".", segment);
        }
    }

    [Fact]
    public void The_name_of_a_long_id_is_cut_and_never_ends_in_a_space()
    {
        var id = new string('A', 63) + " tail";
        var segment = FadenstackPaths.UserSegment(id);
        Assert.Equal("h." + Sha(id).Substring(0, 20) + "." + new string('A', 63) + "_", segment);
        Assert.Equal("h." + Sha("Ann").Substring(0, 20) + ".Ann", FadenstackPaths.UserSegment("Ann"));
        Assert.Equal("governed.h." + Sha("Std").Substring(0, 20) + ".Std", FadenstackPaths.UserSegment("governed:Std"));
        Assert.Equal("governed.standalone", FadenstackPaths.UserSegment("governed:standalone"));
    }

    [Fact]
    public void About_two_thousand_generated_ids_never_share_a_name_even_when_case_is_ignored()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { "standalone", "Standalone", "STANDALONE", "governed:standalone", "governed:Standalone" };
        for (var i = 0; i < 220; i++)
        {
            foreach (var form in new[]
            {
                "user{0}", "User{0}", "USER{0}", "uSeR{0}", "u.ser{0}", "u_ser{0}", "u:ser{0}", "u|ser{0}", "u ser{0}", "u-ser{0}",
                "governed:user{0}", "governed:User{0}", "governed:u.ser{0}", "governed:u_ser{0}",
            })
            {
                ids.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, form, i));
            }
            ids.Add(new string('x', 70) + i);
            ids.Add(new string('X', 70) + i);
            ids.Add(new string('x', 64) + i + ".");
        }
        Assert.True(ids.Count >= 2000);
        var segments = ids.Select(FadenstackPaths.UserSegment).ToList();
        Assert.Equal(ids.Count, segments.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(segments, s => Assert.True(s.Length <= 100 && s.Trim() == s && !s.EndsWith(".", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_log_folder_of_a_person_has_the_name_of_the_data_folder()
    {
        Assert.Equal(Path.Combine(_temporary, "logs", "u-1"), FadenstackPaths.Logs("u-1"));
        Assert.Equal(Path.Combine(_temporary, "logs", FadenstackPaths.UserSegment("J.Doe")), FadenstackPaths.Logs("J.Doe"));
        Assert.StartsWith("h.", Path.GetFileName(FadenstackPaths.Logs("J.Doe")));
    }

    [Fact]
    public void An_id_that_is_not_plain_with_an_older_folder_marks_that_folder_and_starts_fresh()
    {
        var legacy = Path.Combine(Users, FadenstackPaths.LegacyUserSegment("J.Doe"));
        Assert.Equal("J_Doe", Path.GetFileName(legacy));
        Put(legacy, "sessions/a/s1.jsonl", "chat one");
        Put(legacy, "keys/k.json", "key");
        var before = Snapshot(legacy);

        var sessions = FadenstackPaths.User("J.Doe", "sessions");

        var marker = Path.Combine(legacy, "shared-folder.marker");
        Assert.Equal(MarkerText, File.ReadAllText(marker));
        Assert.DoesNotContain("Doe", File.ReadAllText(marker));
        var after = Snapshot(legacy);
        Assert.Equal(before.Count + 1, after.Count);
        foreach (var file in before)
        {
            Assert.Equal(file.Value, after[file.Key]);
        }
        var fresh = Path.Combine(Users, FadenstackPaths.UserSegment("J.Doe"));
        Assert.Equal(Path.Combine(fresh, "sessions"), sessions);
        Assert.Empty(Directory.GetFiles(sessions));
        Assert.Equal(Sha("J.Doe"), File.ReadAllText(Path.Combine(fresh, "owner.sha256")));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(fresh)));
        Assert.Equal(0, new FileInfo(PersonFolderPreparer.NoticeFile(fresh)).Length);
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
    }

    [Fact]
    public void A_plain_ids_folder_that_holds_the_marker_is_set_aside_whole_and_unopened()
    {
        var folder = Path.Combine(Users, "u-1");
        Put(folder, "sessions/a/s1.jsonl", "chat one");
        Put(folder, "shared-folder.marker", MarkerText);
        var before = Snapshot(folder);

        FadenstackPaths.User("u-1", "sessions");

        var aside = Assert.Single(Directory.GetDirectories(Users, "aside.*"));
        Assert.Matches(@"^aside\.\d{8}T\d{6}Z\.u-1$", Path.GetFileName(aside));
        var moved = Snapshot(aside);
        Assert.Equal(before.Keys.OrderBy(k => k), moved.Keys.OrderBy(k => k));
        foreach (var file in before)
        {
            Assert.Equal(file.Value, moved[file.Key]);
        }
        Assert.False(File.Exists(Path.Combine(folder, "sessions", "a", "s1.jsonl")));
        Assert.False(File.Exists(Path.Combine(folder, "shared-folder.marker")));
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.Equal(Sha("u-1"), File.ReadAllText(Path.Combine(folder, "owner.sha256")));
    }

    [Fact]
    public void A_folder_whose_owner_record_names_another_id_is_set_aside_the_same_way()
    {
        var folder = Path.Combine(Users, "u-1");
        Put(folder, "sessions/s.jsonl", "mine or not");
        Put(folder, "owner.sha256", Sha("U-1"));
        var before = Snapshot(folder);

        FadenstackPaths.User("u-1");

        var aside = Assert.Single(Directory.GetDirectories(Users, "aside.*"));
        var moved = Snapshot(aside);
        Assert.Equal(before.Keys.OrderBy(k => k), moved.Keys.OrderBy(k => k));
        foreach (var file in before)
        {
            Assert.Equal(file.Value, moved[file.Key]);
        }
        Assert.True(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
        Assert.Equal(Sha("u-1"), File.ReadAllText(Path.Combine(folder, "owner.sha256")));
        Assert.False(File.Exists(Path.Combine(folder, "sessions", "s.jsonl")));
    }

    [Fact]
    public void A_plain_id_without_a_marker_stays_where_it_is_and_gets_its_owner_record()
    {
        var folder = Path.Combine(Users, "standalone");
        Put(folder, "sessions/s.jsonl", "own chats");

        FadenstackPaths.User("standalone", "sessions");

        Assert.Equal("own chats", File.ReadAllText(Path.Combine(folder, "sessions", "s.jsonl")));
        Assert.Equal(Sha("standalone"), File.ReadAllText(Path.Combine(folder, "owner.sha256")));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
        Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(folder)));
    }

    [Fact]
    public void A_folder_set_aside_a_second_time_gets_a_name_of_its_own()
    {
        var folder = Path.Combine(Users, "u-1");
        Put(folder, "one.txt", "1");
        Put(folder, "shared-folder.marker", MarkerText);
        FadenstackPaths.User("u-1");
        Put(folder, "two.txt", "2");
        Put(folder, "shared-folder.marker", MarkerText);
        PersonFolderPreparer.ResetForTests();

        FadenstackPaths.User("u-1");

        var asides = Directory.GetDirectories(Users, "aside.*");
        Assert.Equal(2, asides.Length);
        Assert.Contains(asides, a => File.Exists(Path.Combine(a, "one.txt")));
        Assert.Contains(asides, a => File.Exists(Path.Combine(a, "two.txt")));
    }

    [Fact]
    public void The_folder_is_prepared_once_per_process()
    {
        var folder = Path.Combine(Users, "u-1");
        FadenstackPaths.User("u-1");
        File.Delete(Path.Combine(folder, "owner.sha256"));
        Put(folder, "shared-folder.marker", MarkerText);

        FadenstackPaths.User("u-1");
        Assert.False(File.Exists(Path.Combine(folder, "owner.sha256")));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));

        PersonFolderPreparer.ResetForTests();
        FadenstackPaths.User("u-1");
        Assert.Single(Directory.GetDirectories(Users, "aside.*"));
        Assert.True(File.Exists(Path.Combine(folder, "owner.sha256")));
    }

    [Fact]
    public void A_failed_rename_leaves_the_folder_as_it_is_and_throws_nothing()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            return; // only Windows refuses to rename a folder with an open file in it
        }
        var folder = Path.Combine(Users, "u-1");
        Put(folder, "keep.txt", "kept");
        Put(folder, "shared-folder.marker", MarkerText);
        string path;
        using (new FileStream(Path.Combine(folder, "keep.txt"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            path = FadenstackPaths.User("u-1", "sessions");
        }

        Assert.Equal(Path.Combine(folder, "sessions"), path);
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(folder, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "shared-folder.marker")));
        Assert.False(File.Exists(Path.Combine(folder, "owner.sha256")));
    }

    public static IEnumerable<object[]> Lookalikes() =>
        new[] { "\u017ftandalone", "\ufb06andalone", "\ufb05andalone", "STANDA~1", "GOVERN~1", "Standalone", "STANDALONE" }.Select(i => new object[] { i });

    [Theory]
    [MemberData(nameof(Lookalikes))]
    public void An_id_that_looks_like_the_own_AI_gets_a_hashed_name_and_leaves_no_marker_in_its_folders(string id)
    {
        var own = Path.Combine(Users, "standalone");
        var governed = Path.Combine(Users, "governed.standalone");
        Put(own, "sessions/s.jsonl", "own chats");
        Put(governed, "sessions/s.jsonl", "governed chats");
        var before = (Snapshot(own), Snapshot(governed));

        foreach (var candidate in new[] { id, FadenstackPaths.GovernedUserId(id), "governed:" + id })
        {
            Assert.NotEqual("standalone", FadenstackPaths.UserSegment(candidate));
            Assert.NotEqual("governed.standalone", FadenstackPaths.UserSegment(candidate));
            FadenstackPaths.User(candidate, "sessions");
        }

        Assert.StartsWith("h.", FadenstackPaths.UserSegment(id));
        var after = (Snapshot(own), Snapshot(governed));
        Assert.Equal(before.Item1.Keys.OrderBy(k => k), after.Item1.Keys.OrderBy(k => k));
        Assert.Equal(before.Item2.Keys.OrderBy(k => k), after.Item2.Keys.OrderBy(k => k));
        foreach (var file in before.Item1)
        {
            Assert.Equal(file.Value, after.Item1[file.Key]);
        }
        foreach (var file in before.Item2)
        {
            Assert.Equal(file.Value, after.Item2[file.Key]);
        }
    }

    [Fact]
    public void A_further_own_AI_person_has_no_earlier_folder_and_marks_none()
    {
        // An earlier SDK would have named the person standalone:alice's folder standalone_alice: a plain server id's own folder.
        var server = Path.Combine(Users, "standalone_alice");
        Put(server, "sessions/s.jsonl", "a server user's chats");
        var before = Snapshot(server);

        var sessions = FadenstackPaths.User("standalone:alice", "sessions");

        var person = Path.Combine(Users, "standalone.alice");
        Assert.Equal(Path.Combine(person, "sessions"), sessions);
        Assert.False(File.Exists(PersonFolderPreparer.NoticeFile(person)));
        Assert.Equal(before.Keys.OrderBy(k => k), Snapshot(server).Keys.OrderBy(k => k));
        FadenstackPaths.User("standalone_alice", "sessions");
        Assert.True(File.Exists(Path.Combine(server, "sessions", "s.jsonl")));
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
    }

    [Theory]
    [MemberData(nameof(Lookalikes))]
    public void An_id_that_looks_like_a_further_own_AI_person_never_reaches_that_persons_folder(string id)
    {
        var person = Path.Combine(Users, "standalone.alice");
        Put(person, "sessions/s.jsonl", "alice's chats");
        var before = Snapshot(person);

        foreach (var lookalike in new[] { id + ":alice", id + ".alice", id + "_alice", "STANDA~1.ALI", "STANDA~2.ALI" })
        {
            foreach (var candidate in new[] { lookalike, FadenstackPaths.GovernedUserId(lookalike), "governed:" + lookalike })
            {
                Assert.NotEqual("standalone.alice", FadenstackPaths.UserSegment(candidate).ToLowerInvariant());
                FadenstackPaths.User(candidate, "sessions");
            }
        }

        var after = Snapshot(person);
        Assert.Equal(before.Keys.OrderBy(k => k), after.Keys.OrderBy(k => k));
        foreach (var file in before)
        {
            Assert.Equal(file.Value, after[file.Key]);
        }
        Assert.Empty(Directory.GetDirectories(Users, "aside.*"));
    }

    [Fact]
    public void Only_the_exact_id_standalone_maps_to_the_plain_folder_standalone()
    {
        Assert.Equal("standalone", FadenstackPaths.UserSegment("standalone"));
        var others = new[] { "\u017ftandalone", "\ufb06andalone", "\ufb05andalone", "STANDA~1", "Standalone", "STANDALONE", "standalone ", "standalone.", " standalone" };
        Assert.All(others, i => Assert.NotEqual("standalone", FadenstackPaths.UserSegment(i).ToLowerInvariant()));
    }

    [Fact]
    public void On_Windows_a_short_name_id_never_reaches_the_own_AI_folder_through_its_8_3_alias()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            return; // 8.3 short names exist on Windows only
        }
        var own = Path.Combine(Users, "standalone");
        Put(own, "sessions/s.jsonl", "own chats");
        if (!Directory.Exists(Path.Combine(Users, "STANDA~1")))
        {
            return; // this volume makes no short names
        }
        var before = Snapshot(own);

        foreach (var id in new[] { "STANDA~1", "standa~1", "GOVERN~1" })
        {
            Assert.StartsWith("h.", Path.GetFileName(FadenstackPaths.UserFolder(id)));
            FadenstackPaths.User(id, "sessions");
        }

        var after = Snapshot(own);
        Assert.Equal(before.Keys.OrderBy(k => k), after.Keys.OrderBy(k => k));
        Assert.Equal(before["\\sessions\\s.jsonl"], after["\\sessions\\s.jsonl"]);
        Assert.False(File.Exists(Path.Combine(own, "shared-folder.marker")));
    }
}
