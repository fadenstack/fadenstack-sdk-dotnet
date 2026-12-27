using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Fadenstack.Auth;
using Xunit;

namespace Fadenstack.Client.Tests;

/// <summary>
/// The server check says why a certificate was refused and shows it (sdk 0.3.6, the wizard's "Trust this server"): an
/// unknown authority can be trusted for that server; a wrong name or a time problem cannot. A real HTTPS server on loopback.
/// </summary>
public class ServerCertificateCheckTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    [Fact]
    public async Task An_unknown_authority_is_named_shown_and_once_trusted_the_check_passes()
    {
        using var ca = TestCertificates.Authority();
        using var server = new HealthTlsServer(TestCertificates.Issue(ca, Now.AddDays(-1), Now.AddDays(1)));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));

        Assert.Equal(ServerCertificateProblem.UnknownAuthority, e.Problem);
        var shown = Assert.IsType<ServerCertificate>(e.Certificate);
        Assert.Contains("CN=127.0.0.1", shown.Subject);
        Assert.Contains("Faden test CA", shown.Issuer);
        Assert.Matches("^[0-9a-f]{8}( [0-9a-f]{8}){7}$", shown.Fingerprint);
        Assert.Matches("^[0-9a-f]{8}( [0-9a-f]{8}){7}$", shown.AuthorityFingerprint);
        Assert.True(shown.NotAfter > DateTimeOffset.UtcNow);

        await ServerCheck.CheckAsync(server.Address, trustedCaCertificate: shown.Authority);
    }

    [Fact]
    public async Task The_authoritys_certificate_trusts_every_certificate_it_issues()
    {
        using var ca = TestCertificates.Authority();
        using var server = new HealthTlsServer(TestCertificates.Issue(ca, Now.AddDays(-1), Now.AddDays(1)));

        await ServerCheck.CheckAsync(server.Address, trustedCaCertificate: ca.Export(X509ContentType.Cert));
    }

    [Fact]
    public async Task A_self_signed_certificate_is_an_unknown_authority_and_can_be_trusted()
    {
        using var server = new HealthTlsServer(TestCertificates.SelfSigned(Now.AddDays(-1), Now.AddDays(1)));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));

        Assert.Equal(ServerCertificateProblem.UnknownAuthority, e.Problem);
        await ServerCheck.CheckAsync(server.Address, trustedCaCertificate: e.Certificate!.Authority);
    }

    [Fact]
    public async Task A_certificate_for_another_name_is_a_name_mismatch_that_trusting_does_not_settle()
    {
        using var ca = TestCertificates.Authority();
        using var server = new HealthTlsServer(TestCertificates.Issue(ca, Now.AddDays(-1), Now.AddDays(1), dns: "elsewhere.test"));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));
        Assert.Equal(ServerCertificateProblem.NameMismatch, e.Problem);

        var again = await Assert.ThrowsAsync<ServerCertificateException>(
            () => ServerCheck.CheckAsync(server.Address, trustedCaCertificate: ca.Export(X509ContentType.Cert)));
        Assert.Equal(ServerCertificateProblem.NameMismatch, again.Problem);
    }

    [Fact]
    public async Task An_expired_certificate_is_a_time_problem_that_trusting_does_not_settle()
    {
        using var ca = TestCertificates.Authority();
        using var server = new HealthTlsServer(TestCertificates.Issue(ca, Now.AddDays(-3), Now.AddDays(-1)));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));
        Assert.Equal(ServerCertificateProblem.Expired, e.Problem);

        var pinned = await Assert.ThrowsAsync<ServerCertificateException>(
            () => ServerCheck.CheckAsync(server.Address, trustedCaCertificate: e.Certificate!.Authority));
        Assert.Equal(ServerCertificateProblem.Expired, pinned.Problem);
        var byCa = await Assert.ThrowsAsync<ServerCertificateException>(
            () => ServerCheck.CheckAsync(server.Address, trustedCaCertificate: ca.Export(X509ContentType.Cert)));
        Assert.Equal(ServerCertificateProblem.Expired, byCa.Problem);
    }

    [Fact]
    public async Task A_certificate_from_another_authority_than_the_trusted_one_is_unknown_again()
    {
        using var first = TestCertificates.Authority();
        using var second = TestCertificates.Authority();
        using var server = new HealthTlsServer(TestCertificates.Issue(second, Now.AddDays(-1), Now.AddDays(1)));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(
            () => ServerCheck.CheckAsync(server.Address, trustedCaCertificate: first.Export(X509ContentType.Cert)));

        Assert.Equal(ServerCertificateProblem.UnknownAuthority, e.Problem);
        Assert.Contains("Faden test CA", e.Certificate!.Issuer);
    }

    [Fact]
    public async Task A_trusted_certificate_made_for_clients_only_is_not_accepted_for_a_server()
    {
        using var server = new HealthTlsServer(TestCertificates.SelfSigned(Now.AddDays(-1), Now.AddDays(1), clientOnly: true));

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address));

        await Assert.ThrowsAsync<ServerCertificateException>(
            () => ServerCheck.CheckAsync(server.Address, trustedCaCertificate: e.Certificate!.Authority));
    }

    [Fact]
    public async Task A_client_the_caller_gave_is_not_looked_at()
    {
        using var server = new HealthTlsServer(TestCertificates.SelfSigned(Now.AddDays(-1), Now.AddDays(1)));
        using var http = new HttpClient();

        var e = await Assert.ThrowsAsync<ServerCertificateException>(() => ServerCheck.CheckAsync(server.Address, http));

        Assert.Equal(ServerCertificateProblem.Unexamined, e.Problem);
        Assert.Null(e.Certificate);
        Assert.Contains("Ask IT", e.Message);
    }
}

/// <summary>Certificates for the tests: an authority, a certificate it issues, a self-signed one.</summary>
internal static class TestCertificates
{
    public static X509Certificate2 Authority()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Faden test CA " + Guid.NewGuid().ToString("N"), key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddDays(-10), now.AddDays(10));
    }

    public static X509Certificate2 Issue(X509Certificate2 authority, DateTimeOffset from, DateTimeOffset to, string? dns = null)
    {
        using var key = RSA.Create(2048);
        var request = Server(key, dns);
        var serial = new byte[8];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(serial);
        }
        serial[0] &= 0x7F;
        using var issued = request.Create(authority, from, to, serial);
        return Usable(issued.CopyWithPrivateKey(key));
    }

    public static X509Certificate2 SelfSigned(DateTimeOffset from, DateTimeOffset to, bool clientOnly = false)
    {
        using var key = RSA.Create(2048);
        return Usable(Server(key, null, clientOnly).CreateSelfSigned(from, to));
    }

    private static CertificateRequest Server(RSA key, string? dns, bool clientOnly = false)
    {
        var request = new CertificateRequest(dns is null ? "CN=127.0.0.1" : "CN=" + dns, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(clientOnly ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        if (dns is null)
        {
            names.AddIpAddress(IPAddress.Loopback);
        }
        else
        {
            names.AddDnsName(dns);
        }
        request.CertificateExtensions.Add(names.Build());
        return request;
    }

    /// <summary>SChannel (Windows) needs a key it can use: export as PFX and load it back.</summary>
    private static X509Certificate2 Usable(X509Certificate2 withKey)
    {
        using (withKey)
        {
#if NET9_0_OR_GREATER
            return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx, "t"), "t", X509KeyStorageFlags.Exportable);
#else
            return new X509Certificate2(withKey.Export(X509ContentType.Pfx, "t"), "t", X509KeyStorageFlags.Exportable);
#endif
        }
    }
}

/// <summary>An HTTPS server on loopback that answers <c>/api/health</c> like the platform; one request per connection.</summary>
internal sealed class HealthTlsServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly X509Certificate2Collection? _sent;

    /// <param name="sent">Certificates the server sends with its own (an intermediate, a root): .NET 8 and later only.</param>
    public HealthTlsServer(X509Certificate2 certificate, X509Certificate2Collection? sent = null)
    {
        _certificate = certificate;
        _sent = sent;
        _listener.Start();
        _ = AcceptAsync();
    }

    public Uri Address => new($"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception e) when (e is ObjectDisposedException or SocketException or InvalidOperationException)
            {
                return;
            }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var tls = new SslStream(client.GetStream(), false);
#if NET
                if (_sent is not null)
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificateContext = SslStreamCertificateContext.Create(_certificate, _sent, offline: true),
                        EnabledSslProtocols = SslProtocols.Tls12,
                    });
                }
                else
#endif
                {
                    await tls.AuthenticateAsServerAsync(_certificate, false, SslProtocols.Tls12, false);
                }
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await tls.ReadAsync(one, 0, 1) == 0)
                    {
                        return;
                    }
                    head.Append((char)one[0]);
                }
                var body = Encoding.UTF8.GetBytes("{\"status\":\"ok\"}");
                var response = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await tls.WriteAsync(response, 0, response.Length);
                await tls.WriteAsync(body, 0, body.Length);
                await tls.FlushAsync();
            }
            catch (Exception e) when (e is IOException or AuthenticationException or SocketException or ObjectDisposedException)
            {
                // A client that does not trust the certificate ends the handshake: that is the test.
            }
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate.Dispose();
    }
}
