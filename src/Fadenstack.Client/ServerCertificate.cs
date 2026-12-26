using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Fadenstack;

/// <summary>Why the server's certificate was refused, as far as the SDK could tell (<see cref="ServerCertificateException.Problem"/>).</summary>
public enum ServerCertificateProblem
{
    /// <summary>Not looked at: a request after the server check, or a client the host gave the check.</summary>
    Unexamined,

    /// <summary>
    /// The certificate comes from an authority this computer does not know: a server's own CA, a self-signed certificate.
    /// The only problem the person may settle with a click (<see cref="ServerCertificateException.Certificate"/>).
    /// </summary>
    UnknownAuthority,

    /// <summary>The certificate is for another name than the address that was typed.</summary>
    NameMismatch,

    /// <summary>The certificate has expired or is not valid yet, or this computer's clock is wrong.</summary>
    Expired,

    /// <summary>Anything else: no certificate, a bad signature, a revoked one, one not made for servers.</summary>
    Refused,
}

/// <summary>
/// The certificate a server showed in the server check, and the authority the person would trust for that server (the
/// wizard's "Trust this server", sdk 0.3.6). The app keeps <see cref="Authority"/> as the connection's trusted CA
/// (<see cref="FadenstackClientOptions.TrustedCaCertificate"/>): never in the system's store, never for other servers.
/// </summary>
/// <remarks>
/// The owner's decision of 26 Dec 2026 replaces the earlier "a CA never comes from a click": a person may trust an unknown
/// authority for one server. ASVS 5.0 V12.3.2 still holds, as the name, the dates and the chain are checked against that one
/// authority (<see cref="Http.FadenstackTransport.ChainsTo"/>); V12.3.4 is met for that server, which trusts only that CA or
/// self-signed certificate. A wrong name, a time problem or anything else is never settled by a click.
/// </remarks>
public sealed class ServerCertificate
{
    private readonly byte[] _authority;

    /// <summary>What <paramref name="server"/> shows, with <paramref name="authority"/> as what would be trusted (hosts' fakes, tests).</summary>
    public ServerCertificate(X509Certificate2 server, X509Certificate2 authority)
    {
        if (server is null)
        {
            throw new ArgumentNullException(nameof(server));
        }
        if (authority is null)
        {
            throw new ArgumentNullException(nameof(authority));
        }
        Subject = server.Subject;
        Issuer = server.Issuer;
        NotBefore = new DateTimeOffset(server.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        NotAfter = new DateTimeOffset(server.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        Fingerprint = Sha256(server.RawData);
        AuthoritySubject = authority.Subject;
        AuthorityFingerprint = Sha256(authority.RawData);
        _authority = authority.RawData;
    }

    /// <summary>Whom the server's certificate names (its subject).</summary>
    public string Subject { get; }

    /// <summary>Who issued the server's certificate.</summary>
    public string Issuer { get; }

    /// <summary>From when the server's certificate is valid (UTC).</summary>
    public DateTimeOffset NotBefore { get; }

    /// <summary>Until when the server's certificate is valid (UTC).</summary>
    public DateTimeOffset NotAfter { get; }

    /// <summary>
    /// The SHA-256 of the server's certificate, in lower-case hex in groups of eight: the same digits as the server's own
    /// <c>faden tls status</c>, for a person who wants to compare.
    /// </summary>
    public string Fingerprint { get; }

    /// <summary>The authority's subject: the root of the chain the server showed (the certificate itself when self-signed).</summary>
    public string AuthoritySubject { get; }

    /// <summary>The SHA-256 of <see cref="Authority"/>, in the same form as <see cref="Fingerprint"/>.</summary>
    public string AuthorityFingerprint { get; }

    /// <summary>The authority's DER bytes, a copy: what the app keeps as the trusted CA for this server.</summary>
    public byte[] Authority => (byte[])_authority.Clone();

    private static string Sha256(byte[] data)
    {
        using var sha = SHA256.Create();
        var hex = string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
        return string.Join(" ", Enumerable.Range(0, hex.Length / 8).Select(i => hex.Substring(i * 8, 8)));
    }
}

/// <summary>What a refused TLS handshake showed: its problem and, where the SDK saw it, the certificate.</summary>
internal sealed class RefusedCertificate
{
    private RefusedCertificate(ServerCertificateProblem problem, ServerCertificate? certificate)
    {
        Problem = problem;
        Certificate = certificate;
    }

    public ServerCertificateProblem Problem { get; }

    public ServerCertificate? Certificate { get; }

    /// <summary>The chain flags that only mean "this computer does not know the authority".</summary>
    private const X509ChainStatusFlags UnknownAuthorityOnly = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;

    /// <summary>
    /// Sorts a refused handshake. A wrong name comes first (a click never settles it), then a time problem, then an unknown
    /// authority when that is all the chain says; anything else is <see cref="ServerCertificateProblem.Refused"/>.
    /// </summary>
    internal static RefusedCertificate Of(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.Refused, null);
        }
        var elements = chain?.ChainElements.Cast<X509ChainElement>().Select(e => new X509Certificate2(e.Certificate.RawData)).ToList()
            ?? new List<X509Certificate2>();
        var server = new X509Certificate2(certificate.RawData);
        var shown = new ServerCertificate(server, elements.Count > 0 ? elements[elements.Count - 1] : server);
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.NameMismatch, shown);
        }
        var flags = X509ChainStatusFlags.NoError;
        if (chain is not null)
        {
            foreach (var status in chain.ChainStatus)
            {
                flags |= status.Status;
            }
            foreach (X509ChainElement element in chain.ChainElements)
            {
                foreach (var status in element.ChainElementStatus)
                {
                    flags |= status.Status;
                }
            }
        }
        if ((flags & X509ChainStatusFlags.NotTimeValid) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.Expired, shown);
        }
        if (chain is not null && flags != X509ChainStatusFlags.NoError && (flags & ~UnknownAuthorityOnly) == 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.UnknownAuthority, shown);
        }
        return new RefusedCertificate(ServerCertificateProblem.Refused, shown);
    }
}
