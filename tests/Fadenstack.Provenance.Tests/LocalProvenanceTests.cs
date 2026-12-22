using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Agents;
using Fadenstack.Agents.Sessions;
using Fadenstack.Agents.Tests;
using Fadenstack.Auth;
using Fadenstack.Client.Tests;
using Fadenstack.Endpoints;
using Fadenstack.Models;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Xunit;

namespace Fadenstack.Provenance.Tests;

/// <summary>sdk/51 F10: the device's own provenance backend, records signed on the device, the time-stamp, the local log.</summary>
[Collection(PathsCollection.Name)]
public class LocalProvenanceTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "faden-local-prov-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private static RecordRequest Request() => new()
    {
        ContentSha256 = new string('a', 64), MediaType = "text/plain", EditKind = EditKind.Generated, Model = "qwen3:14b",
    };

    private LocalProvenanceBackend Backend(TsaFake? tsa = null, bool timestamping = true, DeviceSigner? signer = null) => new(new LocalProvenanceOptions
    {
        Folder = _folder, Signer = signer ?? DeviceSigner.Ephemeral(), Handler = tsa, Timestamping = timestamping,
        TimestampAuthority = new Uri("https://tsa.example.test/"), TimestampRoots = TestAuthority.Roots,
    });

    private static FadenstackAgent Agent() => FadenstackAgent.CreateBuilder()
        .UseChatClient(new NoModel())
        .UseLocalProfile(AgentDefinition.FromJson("""{"slug":"docs-assistant"}"""))
        .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
        .DescribeApp(new AppDescription { Name = "Word add-in", Version = "0.3.0" })
        .Build();

    // ---- signing ----

    [Fact]
    public void A_record_verifies_with_its_own_public_key_in_the_engines_format()
    {
        using var signer = DeviceSigner.Ephemeral();
        var payload = new JsonObject { ["id"] = "r-1", ["content_hash"] = "ab", ["b"] = 1, ["a"] = "Grüße" };

        var jws = signer.Sign(payload);

        var parts = jws.Split('.');
        Assert.Equal(3, parts.Length);
        var header = JsonDocument.Parse(FromBase64Url(parts[0])).RootElement;
        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        Assert.Equal(DeviceSigner.Typ, header.GetProperty("typ").GetString());
        Assert.StartsWith(DeviceSigner.KidPrefix, header.GetProperty("kid").GetString());
        // The payload is canonical: keys sorted, no spaces, characters as they are.
        Assert.Equal("{\"a\":\"Grüße\",\"b\":1,\"content_hash\":\"ab\",\"id\":\"r-1\"}", Encoding.UTF8.GetString(FromBase64Url(parts[1])));
        Assert.Equal(64, FromBase64Url(parts[2]).Length); // ES256: r || s
#if NET9_0_OR_GREATER
        using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(header.GetProperty("x5c")[0].GetString()!));
#else
        using var certificate = new X509Certificate2(Convert.FromBase64String(header.GetProperty("x5c")[0].GetString()!));
#endif
        Assert.Equal("CN=Fadenstack device signer", certificate.Subject);
        Assert.NotNull(certificate.GetECDsaPublicKey());
        var verified = DeviceSigner.Verify(jws);
        Assert.Equal("r-1", verified!.Value.GetProperty("id").GetString());
    }

    /// <summary>
    /// An ECDSA r or s, like a nonce, starts with a zero byte about once in 256: the certificate and the time-stamp request must
    /// encode it all the same (a redundant leading zero is no valid DER integer).
    /// </summary>
    [Fact]
    public async Task Thousands_of_keys_and_records_never_fail_on_a_leading_zero()
    {
        for (var i = 0; i < 2000; i++)
        {
            using var signer = DeviceSigner.Ephemeral();
            Assert.NotNull(DeviceSigner.Verify(signer.Sign(new JsonObject { ["i"] = i })));
        }
        var tsa = new TsaFake();
        using var backend = Backend(tsa);
        using var agent = Agent();
        for (var i = 0; i < 60; i++) // the nonce's first byte is never zero now; 60 records still stamp and keep
        {
            Assert.NotNull((await backend.SignRecordAsync(agent, Request(), default)).Timestamp);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void A_flipped_byte_anywhere_fails(int part)
    {
        using var signer = DeviceSigner.Ephemeral();
        var parts = signer.Sign(new JsonObject { ["id"] = "r-1" }).Split('.');
        var bytes = FromBase64Url(parts[part]);
        bytes[bytes.Length / 2] ^= 0x01;
        parts[part] = ToBase64Url(bytes);

        Assert.Null(DeviceSigner.Verify(string.Join(".", parts)));
    }

    [Fact]
    public void Another_keys_signature_does_not_verify_under_this_certificate()
    {
        using var one = DeviceSigner.Ephemeral();
        using var other = DeviceSigner.Ephemeral();
        var mine = one.Sign(new JsonObject { ["id"] = "r-1" }).Split('.');
        var theirs = other.Sign(new JsonObject { ["id"] = "r-1" }).Split('.');

        Assert.Null(DeviceSigner.Verify($"{mine[0]}.{mine[1]}.{theirs[2]}"));
        Assert.NotEqual(one.KeyId, other.KeyId);
    }

    [Fact]
    public void The_key_is_kept_only_encrypted_and_read_back_as_the_same_key()
    {
        var file = Path.Combine(_folder, "keys", "signing.key");
        var protector = new XorProtector();

        string keyId;
        byte[] d;
        using (var first = DeviceSigner.ForInstallation(file, protector))
        {
            keyId = first.KeyId;
            Assert.True(first.Persisted);
            d = PrivateKeyOf(first);
        }
        using var again = DeviceSigner.ForInstallation(file, protector);

        Assert.Equal(keyId, again.KeyId);
        var stored = File.ReadAllBytes(file);
        Assert.False(Contains(stored, d)); // the private key is never in the file as it is
        Assert.False(Contains(stored, Encoding.UTF8.GetBytes(Convert.ToBase64String(d))));
        using var kept = JsonDocument.Parse(protector.Unprotect(stored)); // what the OS key store decrypts
        Assert.Equal(Convert.ToBase64String(d), kept.RootElement.GetProperty("d").GetString());
    }

    [Fact]
    public void Without_a_protector_that_encrypts_the_key_lives_in_memory_and_nothing_is_written()
    {
        var file = Path.Combine(_folder, "keys", "signing.key");

        using var signer = DeviceSigner.ForInstallation(file, new PlainProtector());

        Assert.False(signer.Persisted);
        Assert.False(File.Exists(file));
        Assert.NotNull(DeviceSigner.Verify(signer.Sign(new JsonObject { ["id"] = "x" })));
    }

    [Fact]
    public void A_key_file_this_user_cannot_read_is_replaced()
    {
        var file = Path.Combine(_folder, "keys", "signing.key");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[] { 1, 2, 3 });

        using var signer = DeviceSigner.ForInstallation(file, new FailingProtector());

        Assert.True(signer.Persisted);
        Assert.NotEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(file));
        using var next = DeviceSigner.ForInstallation(file, new FailingProtector());
        Assert.Equal(signer.KeyId, next.KeyId);
    }

    // ---- the record ----

    [Fact]
    public async Task The_record_is_the_servers_format_signed_by_the_device()
    {
        using var backend = Backend(timestamping: false);
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        var r = signed.Record;
        Assert.True(Guid.TryParse(r.Id, out _));
        Assert.Equal("http://cv.iptc.org/newscodes/digitalsourcetype/trainedAlgorithmicMedia", r.DigitalSourceType);
        Assert.Equal(("Word add-in", "0.3.0"), (r.System.Name, r.System.Version));
        Assert.Equal("standalone", r.Provider);
        Assert.Equal(new string('a', 64), r.ContentHash);
        Assert.Equal(LocalProvenanceBackend.PlainHashKeyVersion, r.HashKeyVersion);
        Assert.Equal("qwen3:14b", r.Model!.Id);
        Assert.Null(signed.Timestamp); // the device's clock
        var payload = DeviceSigner.Verify(signed.Signature)!.Value;
        Assert.Equal(r.Id, payload.GetProperty("id").GetString());
        Assert.Equal(r.ContentHash, payload.GetProperty("content_hash").GetString());
        Assert.Equal(0, payload.GetProperty("hash_key_version").GetInt32());
    }

    [Fact]
    public async Task Online_the_signature_gets_a_time_stamp_and_only_its_hash_leaves()
    {
        var tsa = new TsaFake();
        using var backend = Backend(tsa);
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        Assert.NotNull(signed.Timestamp);
        var sent = Assert.Single(tsa.Requests);
        Assert.Equal("application/timestamp-query", sent.ContentType);
        using var sha = SHA256.Create();
        Assert.Equal(sha.ComputeHash(DeviceSigner.SignatureBytes(signed.Signature)), sent.Hash);
        Assert.Equal(32, sent.Hash.Length);
        Assert.False(Contains(sent.Body, Encoding.UTF8.GetBytes(signed.Record.ContentHash))); // no record field, just the hash
    }

    [Fact]
    public async Task Offline_or_with_a_wrong_answer_the_record_goes_without_a_token()
    {
        using var agent = Agent();
        using var offline = Backend(new TsaFake { Down = true });
        using var wrong = Backend(new TsaFake { WrongNonce = true });
        using var refused = Backend(new TsaFake { Status = 2 });

        Assert.Null((await offline.SignRecordAsync(agent, Request(), default)).Timestamp);
        Assert.Null((await wrong.SignRecordAsync(agent, Request(), default)).Timestamp);
        Assert.Null((await refused.SignRecordAsync(agent, Request(), default)).Timestamp);
    }

    [Fact]
    public async Task Time_stamping_switched_off_sends_nothing()
    {
        var tsa = new TsaFake();
        using var backend = Backend(tsa, timestamping: false);
        using var agent = Agent();

        await backend.SignRecordAsync(agent, Request(), default);

        Assert.Empty(tsa.Requests);
    }

    [Fact]
    public async Task The_machine_policy_can_switch_time_stamps_off()
    {
        var tsa = new TsaFake();
        using var backend = Backend(tsa);
        using var agent = FadenstackAgent.CreateBuilder()
            .UseChatClient(new NoModel())
            .UseLocalProfile(AgentDefinition.FromJson("""{"slug":"docs-assistant"}"""))
            .UseMachinePolicy(MachinePolicy.FromJson("""{"timestamping":"off"}"""))
            .Build();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        Assert.Null(signed.Timestamp);
        Assert.Empty(tsa.Requests);
        Assert.NotNull(DeviceSigner.Verify(signed.Signature)); // still signed
    }

    [Fact]
    public async Task The_policy_is_the_local_default()
    {
        using var backend = Backend();
        using var agent = Agent();

        var policy = await backend.GetPolicyAsync(agent, default);

        Assert.Equal(MissingLayerPolicy.Record, policy.OnMissing);
        Assert.Equal(200, policy.ShortTextTokens);
        Assert.Equal(EditKinds.ExemptByDefault.OrderBy(k => k), policy.ExemptEditKinds.OrderBy(k => k));
    }

    /// <summary>Opt-in: <c>FADEN_LIVE_TSA=http://timestamp.digicert.com</c> asks a real authority (only a hash is sent).</summary>
    [Fact]
    public async Task Live_a_public_authority_grants_a_token_the_device_accepts()
    {
        if (Environment.GetEnvironmentVariable("FADEN_LIVE_TSA") is not { Length: > 0 } url)
        {
            return;
        }
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = _folder, Signer = DeviceSigner.Ephemeral(), TimestampAuthority = new Uri(url), TimestampTimeout = TimeSpan.FromSeconds(15),
        });
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        Assert.NotNull(signed.Timestamp);
    }

    // ---- the authority's answer is input from outside (owner, 14 Nov) ----

    public static TheoryData<string> WrongTokens() => new() { "tampered", "untrusted", "no-usage", "wrong-hash", "wrong-nonce", "refused" };

    [Theory]
    [MemberData(nameof(WrongTokens))]
    public async Task A_token_counts_only_when_its_signature_certificate_and_nonce_check_out(string wrong)
    {
        var tsa = wrong switch
        {
            "tampered" => new TsaFake { Tampered = true },
            "untrusted" => new TsaFake { Authority = TestAuthority.Untrusted },
            "no-usage" => new TsaFake { Authority = TestAuthority.WithoutTimeStampingUsage },
            "wrong-hash" => new TsaFake { WrongHash = true },
            "wrong-nonce" => new TsaFake { WrongNonce = true },
            _ => new TsaFake { Status = 2 },
        };
        using var backend = Backend(tsa);
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        Assert.Null(signed.Timestamp);
        var kept = Assert.Single(backend.KeptRecords());
        Assert.True(kept.Queued); // waits for a token that checks out
        Assert.Equal(LocalProvenanceBackend.DeviceClockTime, kept.TimeSource);
    }

    [Fact]
    public async Task A_token_that_checks_out_is_kept_next_to_its_record()
    {
        using var backend = Backend(new TsaFake());
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        var kept = Assert.Single(backend.KeptRecords());
        Assert.Equal(signed.Record.Id, kept.Signed.Record.Id);
        Assert.Equal(signed.Timestamp, kept.Signed.Timestamp);
        Assert.Equal(LocalProvenanceBackend.AuthorityTime, kept.TimeSource);
        Assert.False(kept.Queued);
        Assert.True(File.Exists(Path.Combine(_folder, "records", signed.Record.Id + ".json")));
    }

    [Fact]
    public async Task Offline_the_record_keeps_the_labelled_clock_and_waits_and_after_a_restart_it_is_stamped()
    {
        var tsa = new TsaFake { Down = true };
        using var agent = Agent();
        string id;
        using (var before = Backend(tsa))
        {
            var signed = await before.SignRecordAsync(agent, Request(), default);
            id = signed.Record.Id;
            Assert.Null(signed.Timestamp);
            var waiting = Assert.Single(before.KeptRecords());
            Assert.Equal((LocalProvenanceBackend.DeviceClockTime, true), (waiting.TimeSource, waiting.Queued));
        }

        tsa.Down = false;
        using var after = Backend(tsa); // a restart: a new backend on the same folder
        var stamped = await after.FlushTimestampQueueAsync(agent);

        Assert.Equal(1, stamped);
        var kept = Assert.Single(after.KeptRecords());
        Assert.Equal(id, kept.Signed.Record.Id);
        Assert.NotNull(kept.Signed.Timestamp);
        Assert.False(kept.Queued);
        Assert.Equal(LocalProvenanceBackend.DeviceClockTime, kept.TimeSource); // still dated by the clock; the token proves "no later than"
        Assert.NotNull(kept.StampedLaterAt);
    }

    [Fact]
    public async Task A_kept_record_whose_id_is_no_guid_is_skipped_and_never_becomes_a_path()
    {
        // ASVS 5.0 V5 (file handling): an id read back from disk is not trusted. Plant "../x" beside a real, waiting record.
        var tsa = new TsaFake { Down = true };
        var logs = new CapturingLoggerFactory();
        using var agent = Agent();
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = _folder, Signer = DeviceSigner.Ephemeral(), Handler = tsa, Logger = logs.CreateLogger(Log.Category),
            TimestampAuthority = new Uri("https://tsa.example.test/"), TimestampRoots = TestAuthority.Roots,
        });
        var signed = await backend.SignRecordAsync(agent, Request(), default);
        var records = Path.Combine(_folder, "records");
        var real = Path.Combine(records, signed.Record.Id + ".json");
        foreach (var bad in new[] { "../x", "..\\x", "x", signed.Record.Id + "/../x", "" })
        {
            File.WriteAllText(Path.Combine(records, "planted-" + Guid.NewGuid().ToString("N") + ".json"),
                File.ReadAllText(real).Replace(signed.Record.Id, bad));
        }

        tsa.Down = false;
        var stamped = await backend.FlushTimestampQueueAsync(agent);

        Assert.Equal(1, stamped); // only the real one
        Assert.Equal(signed.Record.Id, Assert.Single(backend.KeptRecords()).Signed.Record.Id);
        Assert.Empty(Directory.GetFiles(_folder, "*.json")); // nothing written beside the records folder
        Assert.False(File.Exists(Path.Combine(_folder, "x.json")));
        var skipped = logs.Entries.Where(e => e.EventId == 4010).ToList();
        Assert.NotEmpty(skipped);
        Assert.All(skipped, e => Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, e.Level));
        Assert.DoesNotContain(logs.Texts, t => t.Contains("../x", StringComparison.Ordinal) || t.Contains("..\\x", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Signing_a_record_once_the_authority_answers_stamps_what_waited()
    {
        var tsa = new TsaFake { Down = true };
        using var backend = Backend(tsa);
        using var agent = Agent();
        await backend.SignRecordAsync(agent, Request(), default);
        await backend.SignRecordAsync(agent, Request(), default);

        tsa.Down = false;
        await backend.SignRecordAsync(agent, Request(), default);

        Assert.All(backend.KeptRecords(), r => Assert.NotNull(r.Signed.Timestamp));
        Assert.Equal(2, backend.KeptRecords().Count(r => r.StampedLaterAt is not null));
    }

    [Fact]
    public async Task The_policy_names_its_own_server_or_switches_stamping_off()
    {
        var own = new TsaFake();
        using var backend = Backend(own);
        using var ownServer = FadenstackAgent.CreateBuilder().UseChatClient(new NoModel())
            .UseLocalProfile(AgentDefinition.FromJson("""{"slug":"docs-assistant"}"""))
            .UseMachinePolicy(MachinePolicy.FromJson("""{"timestamping":"https://tsa.example.internal/stamp"}""")).Build();
        using var off = FadenstackAgent.CreateBuilder().UseChatClient(new NoModel())
            .UseLocalProfile(AgentDefinition.FromJson("""{"slug":"docs-assistant"}"""))
            .UseMachinePolicy(MachinePolicy.FromJson("""{"timestamping":"off"}""")).Build();

        var stamped = await backend.SignRecordAsync(ownServer, Request(), default);
        var unstamped = await backend.SignRecordAsync(off, Request(), default);

        Assert.NotNull(stamped.Timestamp);
        Assert.Equal("tsa.example.internal", Assert.Single(own.Requests).Url.Host);
        Assert.Null(unstamped.Timestamp);
        var notQueued = backend.KeptRecords().Single(r => r.Signed.Record.Id == unstamped.Record.Id);
        Assert.False(notQueued.Queued); // off sends nothing, now or later
        Assert.Equal(LocalProvenanceBackend.DeviceClockTime, notQueued.TimeSource);
    }

    [Fact]
    public void The_parser_never_throws_on_a_mangled_answer()
    {
        var hash = new byte[32];
        new Random(7).NextBytes(hash);
        var nonce = new byte[] { 0x41, 2, 3, 4, 5, 6, 7, 8 };
        var good = TestAuthority.Default.Answer(hash, new System.Numerics.BigInteger(Enumerable.Reverse(nonce).Concat(new byte[] { 0 }).ToArray()));
        Assert.True(Rfc3161.Grants(good, hash, nonce, TestAuthority.Roots));
        var random = new Random(1234);
        var accepted = 0;
        for (var i = 0; i < 1200; i++)
        {
            var bad = (byte[])good.Clone();
            switch (i % 4)
            {
                case 0: // flip a few bytes
                    for (var k = 0; k < 1 + random.Next(4); k++)
                    {
                        bad[random.Next(bad.Length)] ^= (byte)(1 + random.Next(255));
                    }
                    break;
                case 1: // cut it short
                    bad = bad.Take(random.Next(bad.Length)).ToArray();
                    break;
                case 2: // a stretch of noise
                    var at = random.Next(bad.Length);
                    for (var k = at; k < Math.Min(bad.Length, at + 16); k++)
                    {
                        bad[k] = (byte)random.Next(256);
                    }
                    break;
                default: // pure noise
                    bad = new byte[random.Next(1, 400)];
                    random.NextBytes(bad);
                    break;
            }
            if (Rfc3161.Grants(bad, hash, nonce, TestAuthority.Roots)) // must return, never throw
            {
                accepted++;
            }
        }
        // A byte flipped outside the signed parts (an unsigned attribute, padding) may still verify; nothing else can.
        Assert.True(accepted < 30, $"{accepted} mangled answers were accepted");
    }

    // ---- the log ----

    [Fact]
    public async Task Placements_go_to_a_local_log_that_rotates()
    {
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = _folder, Signer = DeviceSigner.Ephemeral(), Timestamping = false, MaxLogBytes = 400, KeepLogs = 2,
        });
        using var agent = Agent();

        for (var i = 0; i < 12; i++)
        {
            await backend.ReportPlacementAsync(agent, new PlacementReport { RecordId = $"rec-{i:00}" }, default);
        }

        var files = Directory.GetFiles(_folder).Select(Path.GetFileName).OrderBy(f => f).ToList();
        Assert.Equal(new[] { "placements.jsonl", "placements.jsonl.1", "placements.jsonl.2" }, files);
        Assert.All(Directory.GetFiles(_folder), f => Assert.True(new FileInfo(f).Length <= 400));
        Assert.Contains("rec-11", File.ReadAllText(Path.Combine(_folder, "placements.jsonl")));
        Assert.DoesNotContain(Directory.GetFiles(_folder).SelectMany(File.ReadAllLines), l => l.Contains("rec-00"));
    }

    // ---- which backend ----

    [Fact]
    public void The_backend_follows_the_agents_connection_unless_the_app_set_one()
    {
        var options = new ProvenanceOptions();
        using var standalone = Agent();
        var gateway = new Gateway();
        using var governed = gateway.Builder().Build();

        Assert.Same(options.LocalBackend, options.BackendFor(standalone));
        Assert.Same(ServerProvenanceBackend.Instance, options.BackendFor(governed));
        var own = new LocalProvenanceBackend();
        options.UseBackend(own);
        Assert.Same(own, options.BackendFor(standalone));
        Assert.Same(own, options.BackendFor(governed));
    }

    private static FadenstackAgent AgentOf(string? person, WritingTools? tools = null, OpenAiFake? fake = null, object? more = null)
    {
        var builder = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Handler = fake ?? new OpenAiFake() })
            .UseLocalProfile(AgentDefinition.FromJson("{\"slug\":\"docs-assistant\",\"version\":{\"host_tool_contract\":" + WritingTools.Contract + "}}"),
                options: new LocalProfileOptions { Person = person })
            .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()));
        if (tools is not null)
        {
            builder.AddTools(tools);
        }
        if (more is not null)
        {
            builder.AddTools(more);
        }
        return builder.Use(new ProvenanceModule(o => o.UseLocalBackend(new LocalProvenanceOptions { Timestamping = false }))).Build();
    }

    [Fact]
    public void Two_own_ai_persons_never_share_a_signing_key_also_with_the_same_options()
    {
        // ASVS 5.0 V8.2.2: a person's records and key are theirs alone. The agents have not started: the person is known without a profile.
        var options = new ProvenanceOptions();
        using var first = AgentOf(null);
        using var second = AgentOf("p-2");
        using var again = AgentOf("p-2");

        var a = options.LocalBackend.For(first);
        var b = options.LocalBackend.For(second);

        Assert.Same(options.LocalBackend, a);
        Assert.NotSame(a, b);
        Assert.Same(b, options.LocalBackend.For(again));
        Assert.Same(a, b.For(first)); // from any of them to any other
        Assert.Same(b, b.For(second));
        Assert.EndsWith(Path.Combine("users", "standalone", "keys", "provenance-signing.key"), a.SignerFile);
        Assert.EndsWith(Path.Combine("users", "standalone.p-2", "keys", "provenance-signing.key"), b.SignerFile);
        Assert.Same(a, options.LocalBackend.For(first)); // using the second one changed nothing for the first
        Assert.NotSame(a.Signer, b.Signer);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_backend_the_app_uses_itself_signs_reports_and_stamps_for_the_agents_own_person(bool ownFolder)
    {
        var person = "p-" + Guid.NewGuid().ToString("N");
        var tsa = new TsaFake { Down = true };
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = ownFolder ? _folder : null, Handler = tsa, TimestampAuthority = new Uri("https://tsa.example.test/"), TimestampRoots = TestAuthority.Roots,
        });
        using var second = AgentOf(person);

        var signed = await backend.SignRecordAsync(second, Request(), default);
        await backend.ReportPlacementAsync(second, new PlacementReport(), default);

        Assert.DoesNotContain(backend.KeptRecords(), r => r.Signed.Record.Id == signed.Record.Id);
        var kept = Assert.Single(backend.For(second).KeptRecords());
        Assert.True(kept.Queued);
        // Also with a folder the app chose for the first person: in the person's own, so "Remove my data" finds it, and nothing in the chosen one.
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "standalone." + person, "provenance");
        Assert.False(ownFolder && Directory.Exists(_folder));
        Assert.True(File.Exists(Path.Combine(folder, "placements.jsonl")));
        tsa.Down = false;
        Assert.Equal(1, await backend.FlushTimestampQueueAsync(second)); // the person's own queue, asked of the first one's backend
        Assert.False(Assert.Single(backend.For(second).KeptRecords()).Queued);
    }

    [Fact]
    public async Task A_server_agents_records_are_never_signed_with_an_own_ai_persons_key()
    {
        var backend = new LocalProvenanceBackend();
        using var second = AgentOf("p-2");
        using var unnamed = new Gateway().Builder().Build();
        var gateway = new Gateway { Principal = Gateway.HostPrincipal };
        using var governed = gateway.Builder().Build();
        await governed.StartAsync();

        // The person the server signed in has a backend of their own, whichever backend is asked (ASVS 5.0 V8.2.2).
        var own = backend.For(governed);
        Assert.NotSame(backend, own);
        Assert.NotSame(backend.For(second), own);
        Assert.Same(own, backend.For(second).For(governed));
        // A server that has named no person gets none: no own-AI person's key signs for it.
        Assert.Throws<InvalidOperationException>(() => backend.For(unnamed));
    }

    [Fact]
    public void Agents_that_start_together_get_one_backend_and_one_key()
    {
        // Many at the same time: a key made twice would leave records of one person under two keys, one of them kept nowhere.
        for (var round = 0; round < 20; round++)
        {
            var file = Path.Combine(_folder, "keys-" + round, "provenance-signing.key");
            var options = new ProvenanceOptions();
            var backends = new System.Collections.Concurrent.ConcurrentBag<LocalProvenanceBackend>();
            var keys = new System.Collections.Concurrent.ConcurrentBag<string>();
            using var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            {
                start.SignalAndWait();
                backends.Add(options.LocalBackend);
                using var signer = DeviceSigner.ForInstallation(file, new Encrypting());
                keys.Add(signer.KeyId);
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());

            Assert.Single(backends.Distinct());
            using var kept = DeviceSigner.ForInstallation(file, new Encrypting());
            Assert.Equal(kept.KeyId, Assert.Single(keys.Distinct()));
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("p-2", false)]
    [InlineData("p-2", true)] // by another app: only the files say so
    public async Task After_a_removal_the_next_record_is_signed_with_a_new_key(string? person, bool elsewhere)
    {
        // A key that outlives "Remove my data" would tie what the person makes afterwards to what was removed (GDPR Art. 17).
        using var root = FadenstackPaths.UseRootForTests(_folder);
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions { Timestamping = false, Protector = new Encrypting() });
        using var agent = AgentOf(person);
        static string Key(SignedRecord signed) => JsonDocument.Parse(Convert.FromBase64String(signed.Signature.Split('.')[0].Replace('-', '+').Replace('_', '/')
            .PadRight((signed.Signature.Split('.')[0].Length + 3) / 4 * 4, '='))).RootElement.GetProperty("kid").GetString()!;
        var before = Key(await backend.SignRecordAsync(agent, Request(), default));
        Assert.Equal(before, Key(await backend.SignRecordAsync(agent, Request(), default)));

        if (elsewhere)
        {
            Directory.Delete(Path.Combine(FadenstackPaths.DataRoot, "users", "standalone." + person), true);
        }
        else
        {
            await agent.DeleteMyDataAsync(DataScope.AllApps);
        }
        var after = Key(await backend.SignRecordAsync(agent, Request(), default));

        Assert.NotEqual(before, after);
        Assert.Equal(after, Key(await backend.SignRecordAsync(agent, Request(), default)));
        using var kept = DeviceSigner.ForInstallation(backend.For(agent).SignerFile, new Encrypting());
        Assert.Equal(after, kept.KeyId); // the key on disk is the one that signs
        using var theirs = DeviceSigner.ForInstallation(Path.Combine(_folder, "theirs.key"), new Encrypting());
        File.Copy(Path.Combine(_folder, "theirs.key"), backend.For(agent).SignerFile, true); // another app removed and made it anew
        File.SetLastWriteTimeUtc(backend.For(agent).SignerFile, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(theirs.KeyId, Key(await backend.SignRecordAsync(agent, Request(), default)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task After_a_removal_a_key_in_memory_is_not_used_any_more_either(bool locked)
    {
        using var root = FadenstackPaths.UseRootForTests(_folder);
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Timestamping = false, Clock = () => new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero), Protector = locked ? new Encrypting { Locked = true } : new PlainProtector(),
        });
        using var agent = AgentOf("p-2");
        using var other = AgentOf("p-3");
        await agent.StartAsync();
        await other.StartAsync();
        if (locked) // a key is kept already, and cannot be read just now
        {
            DeviceSigner.ForInstallation(backend.For(agent).SignerFile, new Encrypting()).Dispose();
        }
        var before = backend.For(agent).Signer;
        Assert.False(before.Persisted);
        await other.DeleteMyDataAsync(DataScope.AllApps);
        Assert.Same(before, backend.For(agent).Signer); // somebody else's removal changes nothing

        await agent.DeleteMyDataAsync(DataScope.AllApps);

        Assert.NotEqual(before.KeyId, backend.For(agent).Signer.KeyId);
        Assert.Same(backend.For(agent).Signer, backend.For(agent).Signer);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void A_key_in_memory_signs_only_while_the_key_store_is_locked(bool entirely, bool hasKey)
    {
        // The key store was locked when the first record was signed: the kept key signs again soon after it opens, without a restart.
        using var root = FadenstackPaths.UseRootForTests(_folder);
        var (now, store) = (new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new Encrypting());
        var logs = new CapturingLoggerFactory();
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions { Clock = () => now, Protector = store, Logger = logs.CreateLogger(Log.Category) });
        using var kept = hasKey ? DeviceSigner.ForInstallation(backend.SignerFile, store) : null;
        var stored = hasKey ? File.ReadAllBytes(backend.SignerFile) : null;
        (store.Locked, store.LockedEntirely) = (true, entirely);
        var meanwhile = backend.Signer;
        Assert.False(meanwhile.Persisted);
        var asked = store.Asked;

        now += LocalProvenanceBackend.KeyStoreRetry;
        Assert.Same(meanwhile, backend.Signer); // still locked: the same key in memory, not one per try
        Assert.True(store.Asked > asked);
        asked = store.Asked;
        (store.Locked, store.LockedEntirely) = (false, false);
        Assert.Same(meanwhile, backend.Signer);
        Assert.Equal(asked, store.Asked); // not asked again at once: a key store may ask the person each time
        Assert.Equal(stored, hasKey ? File.ReadAllBytes(backend.SignerFile) : null);
        Assert.Equal(hasKey, File.Exists(backend.SignerFile));
        now += LocalProvenanceBackend.KeyStoreRetry;

        Assert.True(backend.Signer.Persisted);
        Assert.NotEqual(meanwhile.KeyId, backend.Signer.KeyId);
        Assert.Equal(kept?.KeyId ?? backend.Signer.KeyId, backend.Signer.KeyId);
        Assert.Single(logs.Entries, e => e.EventId == 4011); // said once, not with every record
        Assert.NotNull(DeviceSigner.Verify(meanwhile.Sign(new JsonObject { ["id"] = "x" }))); // one that is signing with it at that moment is not cut off
    }

    /// <summary>Does something once, while the time-stamp is on its way.</summary>
    private sealed class Meanwhile : DelegatingHandler
    {
        public Meanwhile(HttpMessageHandler inner) : base(inner)
        {
        }

        public Func<Task>? Do { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Do is { } once)
            {
                Do = null;
                await once();
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    [Theory]
    [InlineData("the queue", "this app")]
    [InlineData("the queue", "another app")]
    [InlineData("the queue", "another person")]
    [InlineData("a new record", "this app")]
    [InlineData("a new record", "another person")]
    public async Task A_record_that_waits_for_its_time_stamp_does_not_come_back_after_a_removal(string waits, string remover)
    {
        // GDPR Art. 17: a record holds the content's hash, the model and the time.
        using var root = FadenstackPaths.UseRootForTests(_folder);
        var tsa = new TsaFake { Down = true };
        var stamping = new Meanwhile(tsa);
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Handler = stamping, TimestampAuthority = new Uri("https://tsa.example.test/"), TimestampRoots = TestAuthority.Roots,
        });
        using var agent = AgentOf("p-9");
        using var other = AgentOf("p-8");
        await agent.StartAsync();
        await other.StartAsync();
        await backend.SignRecordAsync(agent, Request(), default);
        await backend.SignRecordAsync(agent, Request(), default);
        await backend.SignRecordAsync(other, Request(), default);
        tsa.Down = false;
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "standalone.p-9");
        stamping.Do = async () =>
        {
            if (remover == "another app") // of another process: only the files say so
            {
                Directory.Delete(folder, true);
            }
            else
            {
                await (remover == "this app" ? agent : other).DeleteMyDataAsync(DataScope.AllApps);
            }
        };

        var stamped = waits == "the queue" ? await backend.FlushTimestampQueueAsync(agent) : (await backend.SignRecordAsync(agent, Request(), default)).Timestamp is null ? 0 : 1;

        var removed = remover != "another person";
        Assert.Equal(waits == "the queue" && removed ? 0 : waits == "the queue" ? 2 : 1, stamped);
        Assert.Equal(!removed, Directory.Exists(folder));
        Assert.Equal(removed ? 0 : waits == "the queue" ? 2 : 3, backend.For(agent).KeptRecords().Count);
        Assert.Equal(!removed, Directory.Exists(folder)); // looking at the records does not make the folder again
        await backend.SignRecordAsync(agent, Request(), default); // from here on they are kept again
        Assert.Equal(removed ? 1 : waits == "the queue" ? 3 : 4, backend.For(agent).KeptRecords().Count);
    }

    [Theory]
    [InlineData("this app")]
    [InlineData("another app")]
    [InlineData("another person")]
    [InlineData(null)]
    public async Task A_placement_reported_after_its_record_was_removed_is_not_in_the_log(string? remover)
    {
        using var root = FadenstackPaths.UseRootForTests(_folder);
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions { Timestamping = false });
        using var agent = AgentOf("p-9");
        using var other = AgentOf("p-8");
        await agent.StartAsync();
        await other.StartAsync();
        var signed = await backend.SignRecordAsync(agent, Request(), default);
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "standalone.p-9");
        if (remover == "another app")
        {
            Directory.Delete(folder, true);
        }
        else if (remover is not null)
        {
            await (remover == "this app" ? agent : other).DeleteMyDataAsync(DataScope.AllApps);
        }

        await backend.ReportPlacementAsync(agent, new PlacementReport { RecordId = signed.Record.Id }, default);

        var kept = remover is null or "another person";
        Assert.Equal(kept, Directory.Exists(folder));
        Assert.Equal(kept, File.Exists(Path.Combine(folder, "provenance", "placements.jsonl")));
    }

    [Theory]
    [InlineData("chat_message", "before", true)] // signed after the removal: a new record, and its line with it
    [InlineData("chat_message", "after", false)] // signed before it: gone with the rest
    [InlineData("forget_to_mark", "before", false)] // a line without a record belongs to the call, which began before the removal
    [InlineData("write_config", "before", false)]
    public async Task A_tool_that_runs_during_a_removal_leaves_only_what_it_marks_afterwards(string tool, string removed, bool kept)
    {
        using var root = FadenstackPaths.UseRootForTests(_folder);
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", tool, "{\"text\":\"We will call you on Monday.\"}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        FadenstackAgent agent = null!;
        var tools = new RemovedMeanwhile(removed, () => agent.DeleteMyDataAsync(DataScope.AllApps));
        agent = AgentOf("p-9", fake: fake, more: tools);
        using var _ = agent;

        await (await agent.StartSessionAsync()).SendAsync("Tell the customer.");

        Assert.True(tools.Ran);
        var folder = Path.Combine(FadenstackPaths.DataRoot, "users", "standalone.p-9", "provenance");
        Assert.Equal(kept, File.Exists(Path.Combine(folder, "placements.jsonl")));
        Assert.Equal(kept ? 1 : 0, Directory.Exists(Path.Combine(folder, "records")) ? Directory.GetFiles(Path.Combine(folder, "records")).Length : 0);
    }

    [Fact]
    public async Task On_the_own_AI_what_the_device_cannot_sign_is_placed_without_the_mark_and_the_next_placement_signs_again()
    {
        // ASVS 5.0 V16.5.3: the own AI places what its device cannot sign only with a note to the person; nothing is kept of the failure.
        using var root = FadenstackPaths.UseRootForTests(_folder);
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", "chat_message", "{\"text\":" + JsonSerializer.Serialize(TestAgents.LongText) + "}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-2", "chat_message", "{\"text\":" + JsonSerializer.Serialize(TestAgents.LongText) + "}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        var tools = new WritingTools();
        using var agent = AgentOf("p-u", tools, fake);
        var provenance = Path.Combine(FadenstackPaths.DataRoot, "users", "standalone.p-u", "provenance");
        Directory.CreateDirectory(provenance);
        var records = Path.Combine(provenance, "records");
        File.WriteAllText(records, "not a folder"); // the device cannot keep the record: as a full disk or a folder it may not write

        var session = await agent.StartSessionAsync();
        var first = await session.SendAsync("Tell the customer.");

        Assert.Equal(TestAgents.LongText, Assert.Single(tools.Plain));
        var unsigned = Assert.Single(tools.Placed);
        Assert.True(unsigned.Unsigned);
        Assert.False(unsigned.MarkingOff);
        Assert.Null(unsigned.Record);
        Assert.Contains(unsigned.Layers, l => l is { Layer: MarkLayer.Metadata, Applied: false, Detail: "this device could not sign the record" });
        var notice = Assert.Single(first.Notices);
        Assert.Equal(("provenance_unsigned", "tool", "provenance"), (notice.Outcome, notice.Stage, notice.Category));
        var placed = session.Transcript.Where(e => e.Type == ProvenanceEntries.Placed).Select(e => e.Data).Single();
        Assert.True(placed.GetProperty("unsigned").GetBoolean());
        Assert.False(placed.TryGetProperty("marking_off", out _));

        File.Delete(records);
        var second = await session.SendAsync("Tell the customer again.");

        Assert.Equal(2, tools.Plain.Count);
        Assert.False(tools.Placed[1].Unsigned);
        Assert.NotNull(tools.Placed[1].Record); // the device was tried again, and signed
        Assert.Empty(second.Notices);
    }

    [Fact]
    public async Task On_the_own_AI_an_apps_own_backend_that_cannot_sign_still_refuses()
    {
        // Only the device's own backend may place unsigned: an app's backend answers for its own rule.
        using var root = FadenstackPaths.UseRootForTests(_folder);
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", "chat_message", "{\"text\":" + JsonSerializer.Serialize(TestAgents.LongText) + "}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        var tools = new WritingTools();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Handler = fake })
            .UseLocalProfile(AgentDefinition.FromJson("{\"slug\":\"docs-assistant\",\"version\":{\"host_tool_contract\":" + WritingTools.Contract + "}}"))
            .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()))
            .AddTools(tools)
            .Use(new ProvenanceModule(o => o.UseBackend(new CannotSign()))).Build();

        var result = await (await agent.StartSessionAsync()).SendAsync("Tell the customer.");

        Assert.Empty(tools.Plain);
        Assert.Equal("provenance_refused", Assert.Single(result.Notices).Outcome);
    }

    /// <summary>An app's own backend that cannot sign.</summary>
    private sealed class CannotSign : IProvenanceBackend
    {
        public Task<ProvenancePolicy> GetPolicyAsync(FadenstackAgent agent, CancellationToken cancellationToken) => Task.FromResult(new ProvenancePolicy());

        public Task<SignedRecord> SignRecordAsync(FadenstackAgent agent, RecordRequest request, CancellationToken cancellationToken) =>
            throw new IOException("The disk is full.");

        public Task ReportPlacementAsync(FadenstackAgent agent, PlacementReport report, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Tools whose person removes everything while they run: before the text is placed, or once it is in its place.</summary>
    private sealed class RemovedMeanwhile
    {
        private readonly string _when;
        private readonly Func<Task> _remove;

        public RemovedMeanwhile(string when, Func<Task> remove) => (_when, _remove) = (when, remove);

        public bool Ran { get; private set; }

        [AgentTool(ToolClass.Write), Emits("text", "text/plain"), System.ComponentModel.Description("Posts a chat message.")]
        public Task<string> ChatMessageAsync(string text, IProvenance provenance, CancellationToken cancellationToken) =>
            PlaceAsync(text, "text/plain", provenance, cancellationToken);

        [AgentTool(ToolClass.Write), Emits("text", "application/json"), System.ComponentModel.Description("Writes a configuration.")]
        public Task<string> WriteConfigAsync(string text, IProvenance provenance, CancellationToken cancellationToken) =>
            PlaceAsync(text, "application/json", provenance, cancellationToken);

        [AgentTool(ToolClass.Write), Emits("text", "text/plain"), System.ComponentModel.Description("Writes text without placing it.")]
        public async Task<string> ForgetToMarkAsync(string text)
        {
            await _remove();
            Ran = true;
            return "Written.";
        }

        private async Task<string> PlaceAsync(string text, string mediaType, IProvenance provenance, CancellationToken cancellationToken)
        {
            if (_when == "before")
            {
                await _remove();
            }
            await provenance.PlaceAsync(new MarkableContent(text, mediaType, SinkInfo.Nothing("chat.message")),
                _ => _when == "after" ? _remove() : Task.CompletedTask, cancellationToken);
            Ran = true;
            return "Posted.";
        }
    }

    [Fact]
    public async Task Records_in_a_folder_the_app_chose_are_the_apps_to_remove_and_still_stamped()
    {
        using var root = FadenstackPaths.UseRootForTests(Path.Combine(_folder, "data"));
        var tsa = new TsaFake { Down = true };
        var stamping = new Meanwhile(tsa);
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = Path.Combine(_folder, "chosen"), Handler = stamping, TimestampAuthority = new Uri("https://tsa.example.test/"), TimestampRoots = TestAuthority.Roots,
        });
        using var agent = AgentOf(null);
        await backend.SignRecordAsync(agent, Request(), default);
        tsa.Down = false;
        stamping.Do = () => agent.DeleteMyDataAsync(DataScope.AllApps);

        Assert.Equal(1, await backend.FlushTimestampQueueAsync(agent));

        Assert.False(Assert.Single(backend.KeptRecords()).Queued);
    }

    [Fact]
    public void A_key_store_that_is_locked_for_a_moment_does_not_cost_the_signing_key()
    {
        var file = Path.Combine(_folder, "keys", "provenance-signing.key");
        var protector = new Encrypting();
        using var kept = DeviceSigner.ForInstallation(file, protector);
        var before = File.ReadAllBytes(file);

        protector.Locked = true;
        using var meanwhile = DeviceSigner.ForInstallation(file, protector);
        Assert.False(meanwhile.Persisted);
        Assert.NotEqual(kept.KeyId, meanwhile.KeyId);
        Assert.Equal(before, File.ReadAllBytes(file));

        protector.Locked = false;
        using var again = DeviceSigner.ForInstallation(file, protector);
        Assert.Equal(kept.KeyId, again.KeyId);
        File.WriteAllText(file, "damaged"); // unreadable while the key store works: a new key takes its place
        using var renewed = DeviceSigner.ForInstallation(file, protector);
        using var next = DeviceSigner.ForInstallation(file, protector);
        Assert.True(renewed.Persisted);
        Assert.Equal(renewed.KeyId, next.KeyId);
    }

    [Fact]
    public void A_backend_that_ends_ends_the_further_persons_backends_too()
    {
        using var agent = AgentOf("p-2");
        var backend = new LocalProvenanceBackend();
        var signer = backend.For(agent).Signer;

        backend.Dispose();

        Assert.Throws<ObjectDisposedException>(() => signer.Sign(new JsonObject()));
    }

    private sealed class Encrypting : ISecretProtector
    {
        public bool Encrypts => true;

        /// <summary>Encrypts, but decrypts nothing.</summary>
        public bool Locked { get; set; }

        /// <summary>Does neither, and says so with an exception of its own kind, as the Keychain or the Secret Service does when the person says no.</summary>
        public bool LockedEntirely { get; set; }

        /// <summary>How often it was used: the real ones may ask the person each time.</summary>
        public int Asked { get; private set; }

        public byte[] Protect(byte[] data)
        {
            Asked++;
            return LockedEntirely ? throw new KeyStoreException() : Enumerable.Reverse(data).ToArray();
        }

        public byte[] Unprotect(byte[] data)
        {
            Asked++;
            return LockedEntirely ? throw new KeyStoreException()
                : Locked ? throw new CryptographicException("locked") : Enumerable.Reverse(data).ToArray();
        }

        private sealed class KeyStoreException : Exception
        {
        }
    }

    [Fact]
    public async Task What_a_further_own_ai_person_places_is_marked_and_recorded_in_their_own_folder()
    {
        var person = "p-" + Guid.NewGuid().ToString("N");
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", "chat_message", "{\"text\":\"We will call you on Monday.\"}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        var tools = new WritingTools();
        using var agent = AgentOf(person, tools: tools, fake: fake);

        await (await agent.StartSessionAsync()).SendAsync("Tell the customer.");

        var placed = Assert.Single(tools.Placed);
        Assert.NotNull(DeviceSigner.Verify(placed.Record!.Signature)); // marked as for the first person: nothing weaker
        Assert.Contains(placed.Layers, l => l is { Method: "signed-record", Applied: true });
        var users = Path.Combine(FadenstackPaths.DataRoot, "users");
        var own = Path.Combine(users, "standalone." + person, "provenance");
        Assert.Contains(placed.Record.Record.Id, File.ReadAllText(Path.Combine(own, "placements.jsonl")));
        Assert.Single(Directory.GetFiles(Path.Combine(own, "records")));
        var firsts = Path.Combine(users, "standalone", "provenance");
        Assert.DoesNotContain(Directory.Exists(firsts) ? Directory.GetFiles(firsts, "*", SearchOption.AllDirectories) : Array.Empty<string>(),
            f => f.Contains(placed.Record.Record.Id));
    }

    [Fact]
    public async Task A_standalone_placement_is_signed_on_the_device_and_never_server_unavailable()
    {
        var fake = new OpenAiFake();
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", "chat_message", "{\"text\":\"We will call you on Monday.\"}")));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        var tools = new WritingTools();
        using var agent = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint { BaseUrl = new Uri("http://localhost:11434/v1"), Model = "qwen3:14b", Handler = fake })
            .UseLocalProfile(AgentDefinition.FromJson("{\"slug\":\"docs-assistant\",\"version\":{\"host_tool_contract\":" + WritingTools.Contract + "}}"))
            .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()))
            .AddTools(tools)
            .Use(new ProvenanceModule(o => o.UseLocalBackend(new LocalProvenanceOptions
            {
                Folder = _folder, Signer = DeviceSigner.Ephemeral(), Timestamping = false,
            })))
            .Build();

        var session = await agent.StartSessionAsync();
        await session.SendAsync("Tell the customer.");

        var placed = Assert.Single(tools.Placed);
        Assert.NotNull(placed.Record);
        Assert.NotNull(DeviceSigner.Verify(placed.Record!.Signature));
        Assert.DoesNotContain(placed.Layers, l => l.Reason == ProvenanceReasons.ServerUnavailable);
        Assert.Contains(placed.Layers, l => l is { Method: "signed-record", Applied: true });
        Assert.True(File.Exists(Path.Combine(_folder, "placements.jsonl")));
        Assert.All(fake.Requests, r => Assert.EndsWith("/chat/completions", r.Url.AbsolutePath)); // nothing else left the device
    }

    [Theory]
    [InlineData("http://localhost:11434/v1", "ollama", null, false, "endpoint-ollama", false, ProvenanceReasons.RuntimeWithoutWatermark)]
    [InlineData("https://api.anthropic.com/v1", "openai-compatible", null, false, "endpoint-anthropic", true, null)]
    [InlineData("https://api.x.ai/v1", "openai-compatible", "true", false, "endpoint-xai", true, null)]
    [InlineData("https://api.x.ai/v1", "openai-compatible", "false", false, "endpoint-xai", false, ProvenanceReasons.NoWatermarkRemoteModel)]
    [InlineData("https://api.openai.com/v1", "openai", null, false, "endpoint-openai", false, null)]
    [InlineData("http://localhost:8000/v1", "vllm", null, false, "endpoint-vllm", false, null)]
    [InlineData("https://api.anthropic.com/v1", "openai-compatible", null, true, "endpoint-anthropic", false, ProvenanceReasons.NoWatermarkGreedy)]
    public async Task The_watermark_layer_relies_on_the_endpoint_and_never_claims_more(string baseUrl, string dialect, string? header,
        bool greedy, string method, bool applied, string? reason)
    {
        var fake = new OpenAiFake();
        if (header is not null)
        {
            fake.ChatHeaders["x-watermark"] = header;
        }
        fake.Answers.Enqueue(OpenAiFake.Calls(("call-1", "chat_message", JsonSerializer.Serialize(new { text = TestAgents.LongText }))));
        fake.Answers.Enqueue(OpenAiFake.Text("Done."));
        var tools = new WritingTools();
        var builder = FadenstackAgent.CreateBuilder()
            .UseEndpoint(new ModelEndpoint
            {
                BaseUrl = new Uri(baseUrl), Model = "m", Dialect = EndpointDialect.Named(dialect), Handler = fake,
                Key = baseUrl.StartsWith("https", StringComparison.Ordinal) ? new StaticTokenProvider("k") : null,
            })
            .UseLocalProfile(AgentDefinition.FromJson("{\"slug\":\"docs-assistant\",\"version\":{\"host_tool_contract\":" + WritingTools.Contract + "}}"))
            .UseSessionStore(new MemorySessionStore()).UseApprovalStore(new MemoryApprovalStore())
            .UseApprovals((_, _) => Task.FromResult(ApprovalDecision.Approve()))
            .AddTools(tools)
            .Use(new ProvenanceModule(o => o.UseLocalBackend(new LocalProvenanceOptions
            {
                Folder = _folder, Signer = DeviceSigner.Ephemeral(), Timestamping = false,
            })));
        if (greedy)
        {
            builder.AddChatStage(StageOrder.Custom, inner => new GreedyStage(inner));
        }
        using var agent = builder.Build();

        var session = await agent.StartSessionAsync();
        await session.SendAsync("Tell the customer.");

        var layer = Assert.Single(Assert.Single(tools.Placed).Layers, l => l.Layer == MarkLayer.Watermark);
        Assert.Equal((method, applied, reason), (layer.Method, layer.Applied, layer.Reason));
    }

    /// <summary>An app that sets temperature 0: the endpoint's watermark may not apply.</summary>
    private sealed class GreedyStage : Microsoft.Extensions.AI.DelegatingChatClient
    {
        public GreedyStage(Microsoft.Extensions.AI.IChatClient inner) : base(inner)
        {
        }

        public override IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            options ??= new Microsoft.Extensions.AI.ChatOptions();
            options.Temperature = 0;
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    // ---- helpers ----

    private static byte[] PrivateKeyOf(DeviceSigner signer)
    {
        var field = typeof(DeviceSigner).GetField("_key", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((ECDsa)field.GetValue(signer)!).ExportParameters(true).D!;
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle))
            {
                return true;
            }
        }
        return false;
    }

    private static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    private static string ToBase64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class XorProtector : ISecretProtector
    {
        public bool Encrypts => true;
        public byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).ToArray();
        public byte[] Unprotect(byte[] data) => Protect(data);
    }

    private sealed class PlainProtector : ISecretProtector
    {
        public bool Encrypts => false;
        public byte[] Protect(byte[] data) => data;
        public byte[] Unprotect(byte[] data) => data;
    }

    /// <summary>Decrypts what it encrypted itself, and refuses any other file.</summary>
    private sealed class FailingProtector : ISecretProtector
    {
        public bool Encrypts => true;
        public byte[] Protect(byte[] data) => Enumerable.Reverse(data).Append((byte)0x7E).ToArray();
        public byte[] Unprotect(byte[] data) => data.Length > 0 && data[data.Length - 1] == 0x7E
            ? Enumerable.Reverse(data.Take(data.Length - 1)).ToArray() : throw new CryptographicException("not this user's");
    }

    private sealed class NoModel : Microsoft.Extensions.AI.IChatClient
    {
        public Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages,
            Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A time-stamp authority for the tests: a root and a certificate made for time-stamping, which sign real CMS tokens over
    /// the request's hash and nonce; each way a token can be wrong is a switch.
    /// </summary>
    internal sealed class TestAuthority
    {
        private static readonly Lazy<TestAuthority> Instance = new(() => new TestAuthority("Fadenstack test TSA", timeStamping: true));
        private static readonly Lazy<TestAuthority> Stranger = new(() => new TestAuthority("Someone else's TSA", timeStamping: true));
        private static readonly Lazy<TestAuthority> NoUsage = new(() => new TestAuthority("Not a TSA", timeStamping: false));

        public static TestAuthority Default => Instance.Value;
        public static TestAuthority Untrusted => Stranger.Value;
        public static TestAuthority WithoutTimeStampingUsage => NoUsage.Value;
        public static X509Certificate2Collection Roots => new() { Default.Root, NoUsage.Value.Root };

        public X509Certificate2 Root { get; }
        public X509Certificate2 Signer { get; }

        private TestAuthority(string name, bool timeStamping)
        {
            var now = DateTimeOffset.UtcNow;
            using var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest($"CN={name} root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            Root = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
            var signerKey = RSA.Create(2048);
            var request = new CertificateRequest($"CN={name}", signerKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            if (timeStamping)
            {
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.8") }, true));
            }
            using var issued = request.Create(Root, now.AddHours(-1), now.AddYears(1), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            Signer = issued.CopyWithPrivateKey(signerKey);
        }

        /// <summary>A <c>TimeStampResp</c> over <paramref name="hash"/> with <paramref name="nonce"/>.</summary>
        public byte[] Answer(byte[] hash, System.Numerics.BigInteger nonce, int status = 0, bool tamper = false)
        {
            var info = new AsnWriter(AsnEncodingRules.DER);
            info.PushSequence();
            info.WriteInteger(1);
            info.WriteObjectIdentifier("1.2.3.4");
            info.PushSequence();
            info.PushSequence();
            info.WriteObjectIdentifier("2.16.840.1.101.3.4.2.1");
            info.PopSequence();
            info.WriteOctetString(hash);
            info.PopSequence();
            info.WriteInteger(42);
            info.WriteGeneralizedTime(DateTimeOffset.UtcNow);
            info.WriteInteger(nonce);
            info.PopSequence();
            var cms = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()), detached: false);
            cms.ComputeSignature(new CmsSigner(Signer) { IncludeOption = X509IncludeOption.EndCertOnly });
            var token = cms.Encode();
            if (tamper)
            {
                token[token.Length - 10] ^= 0x01; // inside the signature value
            }
            var w = new AsnWriter(AsnEncodingRules.DER);
            w.PushSequence();
            w.PushSequence();
            w.WriteInteger(status);
            w.PopSequence();
            if (status is 0 or 1)
            {
                w.WriteEncodedValue(token);
            }
            w.PopSequence();
            return w.Encode();
        }
    }

    [Fact]
    public async Task The_time_stamp_answer_is_read_up_to_1_MiB_and_no_further()
    {
        Assert.Equal(1024 * 1024, LocalProvenanceBackend.MaxTimestampAnswer);

        var declared = new ByteArrayContent(new byte[10]) { Headers = { ContentLength = 1000 } };
        Assert.Null(await LocalProvenanceBackend.ReadAnswerAsync(declared, 999, default));

        var over = new StreamContent(new MemoryStream(new byte[100]));
        Assert.Null(await LocalProvenanceBackend.ReadAnswerAsync(over, 99, default));

        var under = await LocalProvenanceBackend.ReadAnswerAsync(new StreamContent(new MemoryStream(new byte[99])), 100, default);
        Assert.Equal(99, under!.Length);
        var exact = await LocalProvenanceBackend.ReadAnswerAsync(new StreamContent(new MemoryStream(new byte[100])), 100, default);
        Assert.Equal(100, exact!.Length);
    }

    [Fact]
    public async Task An_authority_answer_over_1_MiB_gives_no_time_stamp()
    {
        using var backend = new LocalProvenanceBackend(new LocalProvenanceOptions
        {
            Folder = _folder, Signer = DeviceSigner.Ephemeral(), Handler = new Big(),
        });
        using var agent = Agent();

        var signed = await backend.SignRecordAsync(agent, Request(), default);

        Assert.Null(signed.Timestamp);
    }

    private sealed class Big : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[2 * 1024 * 1024])) });
    }

    /// <summary>Plays a time-stamp authority over HTTP: reads the request, answers as the switches say.</summary>
    private sealed class TsaFake : HttpMessageHandler
    {
        public List<(string? ContentType, byte[] Body, byte[] Hash, Uri Url)> Requests { get; } = new();

        public bool Down { get; set; }

        public bool WrongNonce { get; init; }

        public bool WrongHash { get; init; }

        public bool Tampered { get; init; }

        public int Status { get; init; }

        public TestAuthority Authority { get; init; } = TestAuthority.Default;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                throw new HttpRequestException("offline");
            }
            var body = await request.Content!.ReadAsByteArrayAsync();
            var req = new AsnReader(body, AsnEncodingRules.DER).ReadSequence();
            req.ReadInteger();
            var imprint = req.ReadSequence();
            imprint.ReadSequence();
            var hash = imprint.ReadOctetString();
            var nonce = req.ReadInteger();
            lock (Requests)
            {
                Requests.Add((request.Content.Headers.ContentType?.MediaType, body, hash, request.RequestUri!));
            }
            var answer = Authority.Answer(WrongHash ? hash.Select(b => (byte)(b ^ 0xFF)).ToArray() : hash, WrongNonce ? nonce + 1 : nonce,
                Status, Tampered);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) };
        }
    }
}
