using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fadenstack.Agents;
using Fadenstack.Auth;
using Fadenstack.UI.Wizard;
using Xunit;

namespace Fadenstack.UI.Tests;

/// <summary>
/// The wizard's "Trust this server" (sdk 0.3.6): offered only for an unknown authority, where the policy allows it and the
/// app keeps and uses the authority; checked with the authority before the app keeps it; for that one server only; a wrong
/// name and a time problem get their own words; a changed certificate says so.
/// </summary>
public class TrustServerStepTests
{
    private const string Address = "https://ai.example.test";

    private static readonly Uri Server = new(Address);

    private static readonly ServerCertificate Shown = MakeShown();

    private static ServerCertificate MakeShown()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ai.example.test", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        return new ServerCertificate(certificate, certificate);
    }

    private static ServerCertificate MakeIssued()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var caRequest = new CertificateRequest("CN=Faden Install CA", caKey, HashAlgorithmName.SHA256);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(365));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ai.example.test", key, HashAlgorithmName.SHA256);
        using var server = request.Create(ca, now.AddDays(-1), now.AddDays(30), new byte[] { 1, 2, 3, 4 });
        return new ServerCertificate(server, ca);
    }

    private static ServerCertificateException Refused(ServerCertificateProblem problem, ServerCertificate? shown = null) =>
        new("refused", problem, shown ?? Shown);

    private static void Submit(WizardRig rig, ServerCertificateException refusal)
    {
        rig.Sign.Check.Throws(refusal);
        rig.Start();
        rig.Press(rig.Wizard.ChooseServerCommand);
        rig.Wizard.ServerAddressText = Address;
        rig.Press(rig.Wizard.SubmitServerCommand);
        Assert.Equal(WizardStep.CertificateNotTrusted, rig.Wizard.Step);
    }

    private static WizardRig AtCertificateStep(ServerCertificateException refusal, Func<WizardOptions, WizardOptions>? configure = null)
    {
        var rig = new WizardRig(configure);
        Submit(rig, refusal);
        return rig;
    }

    [Fact]
    public void An_unknown_authority_asks_and_trusting_checks_with_it_keeps_it_and_goes_on()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));

        Assert.True(rig.Wizard.CanTrustCertificate);
        Assert.False(rig.Wizard.CertificateChanged);
        Assert.Equal(rig.Strings.WizardCertificateAsk + "\n" + rig.Strings.WizardCertificateCompare, rig.Wizard.CertificateText);
        WizardRig.Unavailable(rig.Wizard.RetryCommand, "trusting is the way on, not trying again");
        Assert.True(rig.Wizard.ChangeServerCommand.CanExecute(null));

        rig.Press(rig.Wizard.TrustServerCommand);

        Assert.Equal(2, rig.Sign.CheckedWith.Count);
        Assert.Null(rig.Sign.CheckedWith[0]);
        Assert.Equal(Shown.Authority, rig.Sign.CheckedWith[1]); // checked again, with the authority
        var kept = Assert.Single(rig.Store.Certificates);
        Assert.Equal(Server, kept.Server);
        Assert.Equal(Shown.Authority, kept.Authority);
        Assert.Equal(Shown.Authority, rig.Sign.TrustedCertificateFor(Server));
        Assert.NotEqual(WizardStep.CertificateNotTrusted, rig.Wizard.Step);
        Assert.Contains(Server, rig.Store.Servers);
    }

    [Fact]
    public void A_stored_authority_with_the_issuers_name_adds_a_line_and_trusting_keeps_the_servers_own_certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = new CertificateRequest("CN=ai.example.test", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        var pinned = new ServerCertificate(certificate, certificate) { SharesNameWithStoredAuthority = true }; // as the SDK sorts it (T4)
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority, pinned));

        Assert.True(rig.Wizard.CanTrustCertificate);
        Assert.Equal(rig.Strings.WizardCertificateAsk + "\n" + rig.Strings.WizardCertificateNameClash + "\n" + rig.Strings.WizardCertificateCompare,
            rig.Wizard.CertificateText);
        rig.Press(rig.Wizard.TrustServerCommand);

        Assert.Equal(certificate.RawData, Assert.Single(rig.Store.Certificates).Authority); // the server's own certificate, a pin
    }

    [Fact]
    public void The_line_is_left_out_when_the_policy_does_not_let_the_person_trust_it()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var certificate = new CertificateRequest("CN=ai.example.test", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        var pinned = new ServerCertificate(certificate, certificate) { SharesNameWithStoredAuthority = true };
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority, pinned),
            o => o with { Policy = new MachinePolicy { AcceptCertificates = PolicyAccess.Forbidden } });

        Assert.False(rig.Wizard.CanTrustCertificate);
        Assert.DoesNotContain(rig.Strings.WizardCertificateNameClash, rig.Wizard.CertificateText);
    }

    [Fact]
    public void When_the_check_fails_with_the_authority_it_is_neither_kept_nor_used()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));
        rig.Sign.Check.Throws(Refused(ServerCertificateProblem.NameMismatch));

        rig.Press(rig.Wizard.TrustServerCommand);

        Assert.Equal(WizardStep.CertificateNotTrusted, rig.Wizard.Step);
        Assert.Equal(ServerCertificateProblem.NameMismatch, rig.Wizard.CertificateProblem);
        Assert.Equal(rig.Strings.WizardCertificateWrongName, rig.Wizard.CertificateText);
        Assert.Empty(rig.Store.Certificates);
        Assert.Null(rig.Sign.TrustedCertificateFor(Server));
    }

    [Fact]
    public void A_trust_that_fails_leaves_a_newer_one_alone()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));
        var check = rig.Sign.Check.Pending();
        rig.Press(rig.Wizard.TrustServerCommand);
        var newer = new byte[] { 0x30, 0x03 };
        rig.Sign.Trust(Server, newer); // the app handed back another one while the check ran

        check.Fail(Refused(ServerCertificateProblem.NameMismatch));

        Assert.Equal(newer, rig.Sign.TrustedCertificateFor(Server));
        Assert.Empty(rig.Store.Certificates);
    }

    [Fact]
    public void When_the_app_cannot_keep_it_the_step_stays_and_the_sign_in_forgets_it()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));
        rig.Store.Failure = new IOException("settings.json is read-only");

        rig.Press(rig.Wizard.TrustServerCommand);

        Assert.True(rig.Wizard.StoreFailed);
        Assert.Equal(WizardStep.CertificateNotTrusted, rig.Wizard.Step);
        Assert.True(rig.Wizard.CanTrustCertificate); // the person can try again
        Assert.Null(rig.Sign.TrustedCertificateFor(Server));
        Assert.Empty(rig.Store.Servers);
    }

    [Fact]
    public void The_details_show_the_server_whom_the_certificate_names_who_issued_it_its_dates_and_its_fingerprint()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));
        Assert.False(rig.Wizard.CertificateDetailsVisible);
        Assert.Equal(rig.Strings.WizardCertificateShowDetails, rig.Wizard.CertificateDetailsButtonText);

        rig.Press(rig.Wizard.ToggleCertificateDetailsCommand);

        Assert.True(rig.Wizard.CertificateDetailsVisible);
        Assert.Equal(rig.Strings.WizardCertificateHideDetails, rig.Wizard.CertificateDetailsButtonText);
        var details = rig.Wizard.CertificateDetailsText;
        Assert.StartsWith(rig.Strings.WizardCertificateServer("ai.example.test") + "\n", details);
        Assert.Contains(Shown.Fingerprint, details);
        Assert.Contains("CN=ai.example.test", details);
        Assert.Contains(rig.Strings.WizardCertificateIssuedBy(Shown.Issuer), details);
        Assert.DoesNotContain(rig.Strings.WizardCertificateTrusts(Shown.AuthoritySubject), details); // it trusts the certificate itself

        rig.Press(rig.Wizard.ChangeServerCommand);
        Assert.False(rig.Wizard.CertificateDetailsVisible); // only at the certificate step
    }

    [Fact]
    public void The_details_name_the_authority_a_click_trusts_when_it_is_not_the_certificate_itself()
    {
        var issued = MakeIssued();
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority, issued));

        var details = rig.Wizard.CertificateDetailsText;

        Assert.Contains(rig.Strings.WizardCertificateTrusts("CN=Faden Install CA"), details);
        Assert.Contains(rig.Strings.WizardCertificateFingerprint(issued.AuthorityFingerprint), details);
        Assert.Contains(rig.Strings.WizardCertificateFingerprint(issued.Fingerprint), details);
        Assert.NotEqual(issued.Fingerprint, issued.AuthorityFingerprint);
    }

    [Fact]
    public void Where_the_person_trusted_an_authority_for_this_server_before_the_step_says_the_certificate_changed()
    {
        var rig = new WizardRig();
        using (rig)
        {
            rig.Sign.Trust(Server, new byte[] { 0x30, 0x02 }); // kept by the app and handed back at the start
            Submit(rig, Refused(ServerCertificateProblem.UnknownAuthority));

            Assert.True(rig.Wizard.CertificateChanged);
            Assert.StartsWith(rig.Strings.WizardCertificateChanged + "\n", rig.Wizard.CertificateText);
            Assert.True(rig.Wizard.TrustServerCommand.CanExecute(null));
        }
    }

    [Fact]
    public void The_organisations_CA_or_another_servers_authority_is_no_change()
    {
        var rig = new WizardRig(o => o with { TrustedCaCertificate = new byte[] { 0x30, 0x01 } });
        using (rig)
        {
            rig.Sign.Trust(new Uri("https://other.example.test"), new byte[] { 0x30, 0x02 });
            Submit(rig, Refused(ServerCertificateProblem.UnknownAuthority));

            Assert.False(rig.Wizard.CertificateChanged);
            Assert.StartsWith(rig.Strings.WizardCertificateAsk + "\n", rig.Wizard.CertificateText);
        }
    }

    [Theory]
    [InlineData(ServerCertificateProblem.NameMismatch)]
    [InlineData(ServerCertificateProblem.Expired)]
    [InlineData(ServerCertificateProblem.Refused)]
    [InlineData(ServerCertificateProblem.Unexamined)]
    public void Only_an_unknown_authority_can_be_trusted(ServerCertificateProblem problem)
    {
        using var rig = AtCertificateStep(Refused(problem));

        Assert.False(rig.Wizard.CanTrustCertificate);
        WizardRig.Unavailable(rig.Wizard.TrustServerCommand);
        Assert.Equal(problem switch
        {
            ServerCertificateProblem.NameMismatch => rig.Strings.WizardCertificateWrongName,
            ServerCertificateProblem.Expired => rig.Strings.WizardCertificateExpired,
            _ => rig.Strings.WizardCertificateNotTrusted,
        }, rig.Wizard.CertificateText);
        Assert.Empty(rig.Store.Certificates);
        Assert.Empty(rig.Sign.Trusted);
    }

    [Fact]
    public void A_time_problem_can_be_tried_again_once_the_clock_is_right()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.Expired));
        rig.Sign.Check.Returns(true);

        rig.Press(rig.Wizard.RetryCommand);

        Assert.Equal(2, rig.Sign.Checked.Count);
        Assert.NotEqual(WizardStep.CertificateNotTrusted, rig.Wizard.Step);
    }

    [Fact]
    public void A_certificate_refused_without_details_is_never_offered()
    {
        using var rig = AtCertificateStep(new ServerCertificateException("refused", ServerCertificateProblem.UnknownAuthority, null));

        Assert.False(rig.Wizard.CanTrustCertificate);
        WizardRig.Unavailable(rig.Wizard.ToggleCertificateDetailsCommand);
        Assert.Equal("", rig.Wizard.CertificateDetailsText);
    }

    [Fact]
    public void The_machine_policy_can_forbid_it()
    {
        var policy = MachinePolicy.FromJson("{\"acceptCertificates\": \"forbidden\"}");
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority), o => o with { Policy = policy });

        Assert.False(rig.Wizard.CanTrustCertificate);
        WizardRig.Unavailable(rig.Wizard.TrustServerCommand);
        Assert.Equal(rig.Strings.WizardCertificateNotTrusted, rig.Wizard.CertificateText);
    }

    [Fact]
    public async Task An_app_whose_store_cannot_keep_an_authority_is_not_offered_the_step()
    {
        var sign = new FakeServerSignIn(() => DateTimeOffset.UtcNow);
        sign.Check.Throws(Refused(ServerCertificateProblem.UnknownAuthority));
        using var wizard = new ConnectionWizardViewModel(WizardRig.DefaultOptions, new PlainStore(), sign, new FakeKeyStore());
        SynchronizationContext.SetSynchronizationContext(null);
        await wizard.StartAsync();
        wizard.ChooseServerCommand.Execute(null);
        wizard.ServerAddressText = Address;
        await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)wizard.SubmitServerCommand).ExecuteAsync(null);

        Assert.Equal(WizardStep.CertificateNotTrusted, wizard.Step);
        Assert.False(wizard.CanTrustCertificate);
    }

    [Fact]
    public void The_texts_follow_the_language()
    {
        using var rig = AtCertificateStep(Refused(ServerCertificateProblem.UnknownAuthority));
        var english = UiStrings.For(CultureInfo.GetCultureInfo("en"));

        rig.Wizard.Retext(english);

        Assert.StartsWith(english.WizardCertificateAsk + "\n", rig.Wizard.CertificateText);
        Assert.Equal(english.WizardCertificateShowDetails, rig.Wizard.CertificateDetailsButtonText);
    }

    [Fact]
    public void The_sign_in_uses_a_trusted_authority_for_its_own_server_only_and_not_while_the_policy_forbids_it()
    {
        var other = new Uri("https://other.example.test/");
        var organisation = new byte[] { 0x30, 0x01 };
        var sign = new ServerSignIn(new MemoryTokenStore(), new[] { "main-agent" }, "test", new PairingClient("Test", "1.0", "Windows"),
            trustedCaCertificate: organisation);
        Assert.Null(sign.TrustedCertificateFor(Server));
        Assert.Equal(organisation, sign.CaFor(Server));

        var authority = Shown.Authority;
        sign.Trust(new Uri("https://AI.example.test/"), authority);
        authority[0] ^= 0xFF; // a copy is kept

        Assert.Equal(Shown.Authority, sign.TrustedCertificateFor(Server));
        Assert.Equal(Shown.Authority, sign.CaFor(Server));
        Assert.Null(sign.TrustedCertificateFor(other));
        Assert.Equal(organisation, sign.CaFor(other)); // another server keeps the organisation's CA

        sign.Trust(other, null); // forgetting another server's leaves this one
        Assert.Equal(Shown.Authority, sign.CaFor(Server));
        sign.Trust(Server, null);
        Assert.Equal(organisation, sign.CaFor(Server));

        var forbidding = new ServerSignIn(new MemoryTokenStore(), new[] { "main-agent" }, "test", new PairingClient("Test", "1.0", "Windows"),
            MachinePolicy.FromJson("{\"acceptCertificates\": \"forbidden\"}"), organisation);
        forbidding.Trust(Server, Shown.Authority);
        Assert.Equal(organisation, forbidding.CaFor(Server)); // an earlier click is not used while IT forbids it
    }

    /// <summary>A connection store that cannot keep an authority (an app on an older contract).</summary>
    private sealed class PlainStore : IConnectionStore
    {
        public Task SaveServerAsync(Uri server, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SaveAsync(ConnectionResult result, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SaveAcceptanceAsync(AcceptanceRecord record, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SignOutAsync(bool deleteLocalChats, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
