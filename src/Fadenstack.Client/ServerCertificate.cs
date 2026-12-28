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
    /// The certificate comes from an authority this computer does not know: a server's own CA, a self-signed certificate. Also when
    /// an authority stored here only has the issuer's name, with another key (sdk 0.3.7): then only the server's own certificate may
    /// be trusted (<see cref="ServerCertificate.SharesNameWithStoredAuthority"/>). The only problem the person may settle with a click
    /// (<see cref="ServerCertificateException.Certificate"/>).
    /// </summary>
    UnknownAuthority,

    /// <summary>The certificate is for another name than the address that was typed.</summary>
    NameMismatch,

    /// <summary>The certificate has expired or is not valid yet, or this computer's clock is wrong.</summary>
    Expired,

    /// <summary>
    /// Anything else: no certificate, a bad signature (apart from the stored authority that only has the issuer's name, see
    /// <see cref="UnknownAuthority"/>), a revoked one, one not made for servers.
    /// </summary>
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
/// authority (<see cref="Http.FadenstackTransport.ChainsTo"/>). That CA or self-signed certificate is trusted for that server
/// in addition to the authorities the system trusts: a chain the system accepts is still accepted. A wrong name, a time problem
/// or anything else is never settled by a click.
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

    /// <summary>
    /// This computer has another authority under the name of the one that issued the server's certificate, with another key (an
    /// older CA, for example from the server's earlier installation): the system's check ended at it with a bad signature (T4,
    /// sdk 0.3.7). <see cref="Authority"/> is then the server's own certificate, kept as a pin, never the stored authority; the
    /// step says why the name it shows is known here.
    /// </summary>
    public bool SharesNameWithStoredAuthority { get; init; }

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
    /// authority when that is all the chain says, or when a stored authority only shares the issuer's name (T4, the server's own
    /// certificate is then shown as what may be trusted); anything else is <see cref="ServerCertificateProblem.Refused"/>.
    /// </summary>
    internal static RefusedCertificate Of(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (chain is null)
        {
            return Of(certificate, null, X509ChainStatusFlags.NoError, errors);
        }
        var flags = X509ChainStatusFlags.NoError;
        foreach (var status in chain.ChainStatus)
        {
            flags |= status.Status;
        }
        return Of(certificate, Statuses(chain), flags, errors, chain.ChainPolicy.ExtraStore.Cast<X509Certificate2>().ToList());
    }

    /// <summary>
    /// <see cref="Of(X509Certificate2?, X509Chain?, SslPolicyErrors)"/> on the chain's elements, each with its own flags, and the chain's
    /// flags (null elements: no chain was seen), and the certificates the server sent with its own.
    /// </summary>
    internal static RefusedCertificate Of(X509Certificate2? certificate, IReadOnlyList<(X509Certificate2 Certificate, X509ChainStatusFlags Status)>? elements,
        X509ChainStatusFlags chainStatus, SslPolicyErrors errors, IReadOnlyCollection<X509Certificate2>? sent = null)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.Refused, null);
        }
        var server = new X509Certificate2(certificate.RawData);
        var last = elements is { Count: > 0 } ? new X509Certificate2(elements[elements.Count - 1].Certificate.RawData) : server;
        var shown = new ServerCertificate(server, last);
        if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.NameMismatch, shown);
        }
        var flags = chainStatus;
        foreach (var element in elements ?? Array.Empty<(X509Certificate2, X509ChainStatusFlags)>())
        {
            flags |= element.Status;
        }
        if ((flags & X509ChainStatusFlags.NotTimeValid) != 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.Expired, shown);
        }
        if (elements is not null && flags != X509ChainStatusFlags.NoError && (flags & ~UnknownAuthorityOnly) == 0)
        {
            return new RefusedCertificate(ServerCertificateProblem.UnknownAuthority, shown);
        }
        if (elements is not null && StoredNameClash(elements, server, flags, sent))
        {
            // The authority that signed it is unknown here, as above; only its name is taken by a stored one. The server's own
            // certificate is what may be trusted (a pin, FadenstackTransport.ChainsTo), never the stored authority. A server whose
            // authority was replaced and someone posing as the server look the same here: the step says so (WizardCertificateNameClash).
            return new RefusedCertificate(ServerCertificateProblem.UnknownAuthority, new ServerCertificate(server, server) { SharesNameWithStoredAuthority = true });
        }
        return new RefusedCertificate(ServerCertificateProblem.Refused, shown);
    }

    /// <summary>
    /// The system's check ended at a stored authority that has the name of the server's issuer but another key (T4, sdk 0.3.7): the bad
    /// signature sits on the server's certificate only, the chain says nothing else than that and an unknown authority, and the
    /// server's certificate does not name that stored authority's key as its issuer's (its authority key identifier). A certificate that
    /// names the stored authority's key and still fails its signature stays refused. That check does not stop a forgery: a certificate
    /// that leaves the key identifier out gets the same offer as one from an unknown authority, and only the person's click pins it
    /// (ASVS 5.0 V12.3.2: the name is still checked). A chain that ends at a certificate the server sent itself stays refused too: that
    /// authority is not stored here, the server's own chain is broken.
    /// </summary>
    internal static bool StoredNameClash(IReadOnlyList<(X509Certificate2 Certificate, X509ChainStatusFlags Status)> elements, X509Certificate2 server,
        X509ChainStatusFlags flags, IReadOnlyCollection<X509Certificate2>? sent = null)
    {
        if ((flags & X509ChainStatusFlags.NotSignatureValid) == 0
            || (flags & ~(X509ChainStatusFlags.NotSignatureValid | UnknownAuthorityOnly)) != 0
            || elements.Count < 2
            || !Http.FadenstackTransport.SameBytes(elements[0].Certificate.RawData, server.RawData)
            || (elements[0].Status & X509ChainStatusFlags.NotSignatureValid) == 0
            || elements.Skip(1).Any(e => (e.Status & X509ChainStatusFlags.NotSignatureValid) != 0))
        {
            return false;
        }
        var stored = elements[1].Certificate;
        if (!Http.FadenstackTransport.SameBytes(stored.SubjectName.RawData, server.IssuerName.RawData)
            || (sent ?? Array.Empty<X509Certificate2>()).Any(c => Http.FadenstackTransport.SameBytes(c.RawData, stored.RawData)))
        {
            return false;
        }
        var claimed = AuthorityKeyId(server);
        var storedKey = stored.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()?.SubjectKeyIdentifier;
        return claimed is null || storedKey is null || !string.Equals(claimed, storedKey, StringComparison.OrdinalIgnoreCase);
    }

    private static List<(X509Certificate2 Certificate, X509ChainStatusFlags Status)> Statuses(X509Chain chain) =>
        chain.ChainElements.Cast<X509ChainElement>()
            .Select(e => (e.Certificate, e.ChainElementStatus.Aggregate(X509ChainStatusFlags.NoError, (all, one) => all | one.Status)))
            .ToList();

    /// <summary>The key identifier in the certificate's authority key identifier (2.5.29.35), in hex; null when it has none.</summary>
    internal static string? AuthorityKeyId(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions.Cast<X509Extension>().FirstOrDefault(e => e.Oid?.Value == "2.5.29.35");
        if (extension is null)
        {
            return null;
        }
        // AuthorityKeyIdentifier ::= SEQUENCE { keyIdentifier [0] IMPLICIT OCTET STRING OPTIONAL, ... }
        var der = extension.RawData;
        var at = 0;
        if (!Header(der, ref at, 0x30, out _) || at >= der.Length || der[at] != 0x80 || !Header(der, ref at, 0x80, out var length))
        {
            return null;
        }
        return at + length <= der.Length ? string.Concat(der.Skip(at).Take(length).Select(b => b.ToString("X2"))) : null;
    }

    // One DER tag and length (short or long form, up to four length bytes); at moves to the content.
    private static bool Header(byte[] der, ref int at, byte tag, out int length)
    {
        length = 0;
        if (at + 2 > der.Length || der[at] != tag)
        {
            return false;
        }
        at++;
        var first = der[at++];
        if (first < 0x80)
        {
            length = first;
            return true;
        }
        var count = first & 0x7F;
        if (count is 0 or > 4 || at + count > der.Length)
        {
            return false;
        }
        for (var i = 0; i < count; i++)
        {
            length = (length << 8) | der[at++];
        }
        return length >= 0;
    }
}
