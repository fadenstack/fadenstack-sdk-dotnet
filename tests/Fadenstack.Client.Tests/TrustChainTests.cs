using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Fadenstack.Auth;
using Fadenstack.Http;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// The trusted authority's chain (sdk 0.3.7). T1: a server behind an intermediate (root, intermediate, server) passes the check
/// against its trusted root when the handshake brought the intermediate. T4: a stored authority with the issuer's name and another
/// key is sorted as an unknown authority, and the server's own certificate is shown as what may be trusted (a pin).
/// </summary>
public class TrustChainTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private const SslPolicyErrors ChainErrors = SslPolicyErrors.RemoteCertificateChainErrors;

    private static CertificateRequest CaRequest(string name, RSA key, bool keyId = true)
    {
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        if (keyId)
        {
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        }
        return request;
    }

    private static byte[] Serial()
    {
        var serial = new byte[8];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(serial);
        }
        serial[0] &= 0x7F;
        return serial;
    }

    private static X509Certificate2 Root(string name, out RSA key)
    {
        key = RSA.Create(2048);
        return CaRequest(name, key).CreateSelfSigned(Now.AddDays(-10), Now.AddDays(10));
    }

    private static X509Certificate2 Intermediate(X509Certificate2 root, string name)
    {
        var key = RSA.Create(2048);
        using var issued = CaRequest(name, key).Create(root, Now.AddDays(-5), Now.AddDays(5), Serial());
        return issued.CopyWithPrivateKey(key);
    }

    // A server certificate for 127.0.0.1 from issuer; with authorityKeyId, it names that key as its issuer's (2.5.29.35).
    private static X509Certificate2 Leaf(X509Certificate2 issuer, byte[]? authorityKeyId = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        if (authorityKeyId is not null)
        {
            // SEQUENCE { [0] keyIdentifier }
            var value = new byte[] { 0x30, (byte)(authorityKeyId.Length + 2), 0x80, (byte)authorityKeyId.Length }.Concat(authorityKeyId).ToArray();
            request.CertificateExtensions.Add(new X509Extension("2.5.29.35", value, false));
        }
        using var issued = request.Create(issuer, Now.AddDays(-1), Now.AddDays(1), Serial());
        return Load(issued.RawData);
    }

    private static X509Certificate2 Public(X509Certificate2 certificate) => Load(certificate.RawData);

    private static X509Certificate2 Load(byte[] der) =>
#if NET9_0_OR_GREATER
        X509CertificateLoader.LoadCertificate(der);
#else
        new(der);
#endif

    private static byte[] KeyId(X509Certificate2 certificate)
    {
        var hex = certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Single().SubjectKeyIdentifier!;
        return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
    }

    // T1

    [Fact]
    public void A_server_behind_an_intermediate_chains_to_its_trusted_root_when_the_handshake_brought_the_intermediate()
    {
        using var root = Root("CN=Faden T1 root " + Guid.NewGuid().ToString("N"), out var rootKey);
        using var intermediate = Intermediate(root, "CN=Faden T1 intermediate " + Guid.NewGuid().ToString("N"));
        using var leaf = Leaf(intermediate);
        using var handshake = new X509Chain();
        handshake.ChainPolicy.ExtraStore.Add(Public(intermediate)); // what the server sent (.NET 8 and later fill the extra store)

        Assert.False(FadenstackTransport.ChainsTo(leaf, Public(root), ChainErrors)); // before 0.3.7: the intermediate was not known
        Assert.True(FadenstackTransport.ChainsTo(leaf, Public(root), ChainErrors, handshake));
        rootKey.Dispose();
    }

    [Fact]
    public void An_intermediate_in_the_handshakes_elements_counts_too_as_dotnet_framework_gives_only_those()
    {
        using var root = Root("CN=Faden T1 root " + Guid.NewGuid().ToString("N"), out var rootKey);
        using var intermediate = Intermediate(root, "CN=Faden T1 intermediate " + Guid.NewGuid().ToString("N"));
        using var leaf = Leaf(intermediate);
        using var handshake = new X509Chain();
        handshake.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        handshake.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        handshake.ChainPolicy.ExtraStore.Add(Public(intermediate));
        handshake.Build(leaf);
        handshake.ChainPolicy.ExtraStore.Clear(); // only the elements are left

        Assert.Contains(handshake.ChainElements.Cast<X509ChainElement>(), e => e.Certificate.Subject == intermediate.Subject);
        Assert.True(FadenstackTransport.ChainsTo(leaf, Public(root), ChainErrors, handshake));
        rootKey.Dispose();
    }

    [Fact]
    public void Another_roots_intermediate_and_root_in_the_handshake_do_not_make_the_server_trusted()
    {
        using var trusted = Root("CN=Faden T1 trusted " + Guid.NewGuid().ToString("N"), out var trustedKey);
        using var other = Root("CN=Faden T1 other " + Guid.NewGuid().ToString("N"), out var otherKey);
        using var intermediate = Intermediate(other, "CN=Faden T1 other intermediate " + Guid.NewGuid().ToString("N"));
        using var leaf = Leaf(intermediate);
        using var handshake = new X509Chain();
        handshake.ChainPolicy.ExtraStore.Add(Public(intermediate));
        handshake.ChainPolicy.ExtraStore.Add(Public(other));

        Assert.False(FadenstackTransport.ChainsTo(leaf, Public(trusted), ChainErrors, handshake));
        trustedKey.Dispose();
        otherKey.Dispose();
    }

    [Fact]
    public void A_wrong_name_is_never_excused_whatever_the_handshake_brought()
    {
        using var root = Root("CN=Faden T1 root " + Guid.NewGuid().ToString("N"), out var rootKey);
        using var intermediate = Intermediate(root, "CN=Faden T1 intermediate " + Guid.NewGuid().ToString("N"));
        using var leaf = Leaf(intermediate);
        using var handshake = new X509Chain();
        handshake.ChainPolicy.ExtraStore.Add(Public(intermediate));

        Assert.False(FadenstackTransport.ChainsTo(leaf, Public(root), ChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch, handshake));
        rootKey.Dispose();
    }

#if NET
    [LinuxFact]
    public async Task A_server_that_sends_its_intermediate_is_unknown_first_and_passes_once_that_intermediate_is_trusted()
    {
        using var root = Root("CN=Faden T1 root " + Guid.NewGuid().ToString("N"), out var rootKey);
        using var intermediate = Intermediate(root, "CN=Faden T1 intermediate " + Guid.NewGuid().ToString("N"));
        using var key = RSA.Create(2048);
        // Given the root too, .NET's server context sends only the intermediate: it leaves a self-signed root out of the handshake
        // (seen on Linux, 27 Dec: one certificate sent). The chain the client sees ends there, so the intermediate is what the person trusts.
        using var server = new HealthTlsServer(ServerWithKey(intermediate, key), new X509Certificate2Collection { Public(intermediate), Public(root) });

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));

        Assert.Equal(ServerCertificateProblem.UnknownAuthority, e.Problem);
        Assert.Equal(intermediate.RawData, e.Certificate!.Authority);
        await ServerCheck.CheckAsync(server.Address, trustedCaCertificate: e.Certificate.Authority);
        rootKey.Dispose();
    }

    private static X509Certificate2 ServerWithKey(X509Certificate2 issuer, RSA key)
    {
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var issued = request.Create(issuer, Now.AddDays(-1), Now.AddDays(1), Serial());
        using var withKey = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx, "t"), "t", X509KeyStorageFlags.Exportable);
    }
#endif

    // T4

    [Fact]
    public void A_stored_authority_with_the_issuers_name_and_another_key_is_an_unknown_authority_and_the_servers_own_certificate_is_shown()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var stale = Root(name, out var staleKey); // the server's earlier installation, still in this computer's store
        using var leaf = Leaf(current);
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)> { (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(stale), X509ChainStatusFlags.NoError) };

        var sorted = RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid, ChainErrors);

        Assert.Equal(ServerCertificateProblem.UnknownAuthority, sorted.Problem);
        Assert.True(sorted.Certificate!.SharesNameWithStoredAuthority);
        Assert.Equal(leaf.RawData, sorted.Certificate.Authority); // a pin, never the stored authority
        Assert.Equal(sorted.Certificate.Fingerprint, sorted.Certificate.AuthorityFingerprint);
        Assert.True(FadenstackTransport.ChainsTo(leaf, Load(sorted.Certificate.Authority), ChainErrors)); // trusted, it passes as a pin
        currentKey.Dispose();
        staleKey.Dispose();
    }

    [Fact]
    public void The_same_holds_when_the_stored_authority_is_also_unknown_here()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var stale = Root(name, out var staleKey);
        using var leaf = Leaf(current, KeyId(current)); // names the current key, not the stored one
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)>
        {
            (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(stale), X509ChainStatusFlags.UntrustedRoot),
        };

        var sorted = RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid | X509ChainStatusFlags.UntrustedRoot, ChainErrors);

        Assert.Equal((ServerCertificateProblem.UnknownAuthority, true), (sorted.Problem, sorted.Certificate!.SharesNameWithStoredAuthority));
        currentKey.Dispose();
        staleKey.Dispose();
    }

    [Fact]
    public void A_certificate_that_names_the_stored_authoritys_key_and_fails_its_signature_stays_refused()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var stored = Root(name, out var storedKey);
        using var forger = Root(name, out var forgerKey);
        using var leaf = Leaf(forger, KeyId(stored)); // claims the stored authority's key: forged, or broken
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)> { (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(stored), X509ChainStatusFlags.NoError) };

        var sorted = RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid, ChainErrors);

        Assert.Equal(ServerCertificateProblem.Refused, sorted.Problem);
        Assert.False(sorted.Certificate!.SharesNameWithStoredAuthority);
        storedKey.Dispose();
        forgerKey.Dispose();
    }

    [Fact]
    public void A_same_name_authority_the_server_sent_itself_is_no_stored_one_and_the_certificate_stays_refused()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var other = Root(name, out var otherKey);
        using var leaf = Leaf(current);
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)> { (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(other), X509ChainStatusFlags.NoError) };

        var sorted = RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid, ChainErrors, new[] { Public(other) });

        Assert.Equal((ServerCertificateProblem.Refused, false), (sorted.Problem, sorted.Certificate!.SharesNameWithStoredAuthority));
        currentKey.Dispose();
        otherKey.Dispose();
    }

    [Theory]
    [InlineData(X509ChainStatusFlags.Revoked)]
    [InlineData(X509ChainStatusFlags.NotValidForUsage)]
    [InlineData(X509ChainStatusFlags.InvalidBasicConstraints)]
    public void Any_other_problem_beside_the_bad_signature_stays_refused(X509ChainStatusFlags other)
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var stale = Root(name, out var staleKey);
        using var leaf = Leaf(current);
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)>
        {
            (leaf, X509ChainStatusFlags.NotSignatureValid | other), (Public(stale), X509ChainStatusFlags.NoError),
        };

        Assert.Equal(ServerCertificateProblem.Refused, RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid | other, ChainErrors).Problem);
        currentKey.Dispose();
        staleKey.Dispose();
    }

    [Fact]
    public void A_bad_signature_further_up_or_a_stored_authority_with_another_name_stays_refused()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var stale = Root(name, out var staleKey);
        using var unrelated = Root("CN=Faden unrelated " + Guid.NewGuid().ToString("N"), out var unrelatedKey);
        using var leaf = Leaf(current);

        var further = new List<(X509Certificate2, X509ChainStatusFlags)>
        {
            (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(stale), X509ChainStatusFlags.NotSignatureValid),
        };
        var otherName = new List<(X509Certificate2, X509ChainStatusFlags)>
        {
            (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(unrelated), X509ChainStatusFlags.NoError),
        };

        Assert.Equal(ServerCertificateProblem.Refused, RefusedCertificate.Of(leaf, further, X509ChainStatusFlags.NotSignatureValid, ChainErrors).Problem);
        Assert.Equal(ServerCertificateProblem.Refused, RefusedCertificate.Of(leaf, otherName, X509ChainStatusFlags.NotSignatureValid, ChainErrors).Problem);
        currentKey.Dispose();
        staleKey.Dispose();
        unrelatedKey.Dispose();
    }

    [Fact]
    public void A_wrong_name_or_a_time_problem_comes_first_as_before()
    {
        var name = "CN=Faden install CA " + Guid.NewGuid().ToString("N");
        using var current = Root(name, out var currentKey);
        using var stale = Root(name, out var staleKey);
        using var leaf = Leaf(current);
        var elements = new List<(X509Certificate2, X509ChainStatusFlags)> { (leaf, X509ChainStatusFlags.NotSignatureValid), (Public(stale), X509ChainStatusFlags.NoError) };

        Assert.Equal(ServerCertificateProblem.NameMismatch,
            RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid, ChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch).Problem);
        Assert.Equal(ServerCertificateProblem.Expired,
            RefusedCertificate.Of(leaf, elements, X509ChainStatusFlags.NotSignatureValid | X509ChainStatusFlags.NotTimeValid, ChainErrors).Problem);
        currentKey.Dispose();
        staleKey.Dispose();
    }

    [Fact]
    public void The_authority_key_identifier_is_read_and_a_certificate_without_one_gives_none()
    {
        using var root = Root("CN=Faden AKI " + Guid.NewGuid().ToString("N"), out var rootKey);
        using var withId = Leaf(root, new byte[] { 0xAB, 0x01, 0xFF });
        using var without = Leaf(root);

        Assert.Equal("AB01FF", RefusedCertificate.AuthorityKeyId(withId));
        Assert.Null(RefusedCertificate.AuthorityKeyId(without));
        rootKey.Dispose();
    }
}

/// <summary>
/// A test whose server sends extra certificates (SslStreamCertificateContext): Linux only. On Windows .NET puts them into the user's
/// intermediate store, where they stay and let the chain find them without the handshake (seen 27 Dec); macOS is not checked for that.
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Linux))
        {
            Skip = "Linux only: the server's extra certificates would go into this computer's certificate store.";
        }
    }
}
