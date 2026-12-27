using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Fadenstack.Auth;
using Fadenstack.Endpoints;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Http;

/// <summary>
/// Authenticated requests to a Fadenstack server, with the client's tokens, TLS settings and typed errors.
/// Public, so extensions add resources without copying the plumbing.
/// </summary>
public sealed class FadenstackTransport : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly ITokenProvider? _tokens;
    private readonly ILogger _log;

    public FadenstackTransport(FadenstackClientOptions options)
    {
        _log = options.LoggerFactory.CreateLogger(Log.Category);
        ServerUrl = WithSlash(options.RequireServerUrl());
        ApiUrl = WithSlash(options.ApiUrl ?? ServerUrl);
        if (ApiUrl.Scheme == Uri.UriSchemeHttp && !options.AllowInsecureHttp)
        {
            throw new FadenstackHttpsRequiredException("The API URL must be https unless AllowInsecureHttp is set.");
        }
        _tokens = options.Credentials;
        if (options.HttpClient is not null)
        {
            _http = options.HttpClient;
        }
        else
        {
            _http = new HttpClient(CreateHandler(options)) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
        Timeout = options.Timeout;
    }

    /// <summary>The gateway side: <c>/v1</c> routes are relative to it.</summary>
    public Uri ServerUrl { get; }

    /// <summary>The backend side: <c>/api</c> routes are relative to it.</summary>
    public Uri ApiUrl { get; }

    public TimeSpan Timeout { get; }

    public HttpClient HttpClient => _http;

    /// <summary>Sends a request with the bearer token; a 401 gets one retry with a fresh token.</summary>
    public async Task<HttpResponseMessage> SendAsync(
        Func<HttpRequestMessage> build, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var request = build();
            string? token = null;
            if (_tokens is not null && request.Headers.Authorization is null)
            {
                token = await _tokens.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            // The whole request, or for a stream the wait for its headers; a stream's body has its own idle timeout.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            var (method, route) = (request.Method.Method, RouteTemplate.Of(request.RequestUri!));
            using var activity = FadenstackTelemetry.Client.StartActivity("HTTP " + method, ActivityKind.Client);
            activity?.SetTag("http.request.method", method);
            activity?.SetTag("http.route", route);
            activity?.SetTag("fadenstack.http.attempt", attempt);
            var watch = Stopwatch.StartNew();
            HttpResponseMessage response;
            try
            {
                // A whole answer is read here, under the same timeout and within the size limit: never more than that in memory.
                var whole = completion == HttpCompletionOption.ResponseContentRead;
                response = await _http.SendAsync(request, whole ? HttpCompletionOption.ResponseHeadersRead : completion, timeout.Token).ConfigureAwait(false);
                if (whole)
                {
                    try
                    {
                        await BoundedBody.BufferAsync(response, BoundedBody.MaxBytes, timeout.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        response.Dispose();
                        throw;
                    }
                }
                timeout.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan); // the headers are in: a stream reads on
            }
            catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                Failed(activity, method, route, e, attempt, watch);
                throw new FadenstackUnreachableException($"Fadenstack did not answer within {Timeout.TotalSeconds:0} s.", e);
            }
            catch (HttpRequestException e) when (cancellationToken.IsCancellationRequested)
            {
                // The caller cancelled (Stop): a transport error that arrives after that is the cancel, not "unreachable".
                throw new OperationCanceledException(e.Message, e, cancellationToken);
            }
            catch (HttpRequestException e)
            {
                Failed(activity, method, route, e, attempt, watch);
                throw FadenstackUnreachableException.Of(e, $"Fadenstack could not be reached: {e.Message}");
            }
            activity?.SetTag("http.response.status_code", (int)response.StatusCode);
            Log.Request(_log, method, route, (int)response.StatusCode, watch.ElapsedMilliseconds, attempt);
            // A step-up challenge (RFC 9470) says the sign-in is too old for this operation, not that the token is bad:
            // a fresh token would not change it.
            if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null && attempt == 0
                && !IsStepUpChallenge(response))
            {
                response.Dispose();
                await _tokens!.InvalidateAsync(token, cancellationToken).ConfigureAwait(false);
                continue;
            }
            if (Redirected(response, request.RequestUri!) is { } redirected)
            {
                response.Dispose();
                throw redirected;
            }
            return response;
        }
    }

    /// <summary>
    /// A redirect is refused, never followed (<see cref="CreateHandler"/> follows none): an API or token request carries a
    /// bearer token or a body -- chat text, a refresh token, a pairing code -- that a 307 or 308 would send again to
    /// wherever it points, and a Fadenstack server does not redirect them. The error names where it pointed (without
    /// user info or query), so the address can be corrected: https, or the right path. Null when it is no redirect.
    /// OWASP ASVS 5.0 V12 (secure communication).
    /// </summary>
    internal static FadenstackApiException? Redirected(HttpResponseMessage response, Uri requested)
    {
        var status = (int)response.StatusCode;
        if (status < 300 || status > 399)
        {
            return null;
        }
        var location = EndpointUrl.ResolveLocation(requested, response.Headers.Location) is { } to
            ? $"{to.Scheme}://{to.Authority}{to.AbsolutePath}"
            : "another address";
        return new FadenstackApiException(response.StatusCode,
            $"The server redirected the request to {location}. Fadenstack does not follow redirects: check the server address (https, the right path).",
            code: "redirect");
    }

    /// <summary>A request that got no answer: the span and the log say what kind of failure, never its message.</summary>
    private void Failed(Activity? activity, string method, string route, Exception error, int attempt, Stopwatch watch)
    {
        var type = error.GetType().Name;
        activity?.SetStatus(ActivityStatusCode.Error);
        activity?.SetTag("error.type", type);
        Log.RequestFailed(_log, method, route, type, watch.ElapsedMilliseconds, attempt);
    }

    /// <summary>
    /// JSON in, JSON out; errors as typed exceptions. The answer is required: an empty one or JSON <c>null</c> is a
    /// <see cref="FadenstackException"/> naming the route. With <c>bool</c> as <typeparamref name="T"/> the body is not read.
    /// </summary>
    public async Task<T> SendJsonAsync<T>(HttpMethod method, Uri url, object? body, CancellationToken cancellationToken) =>
        (await SendJsonAsync<T>(method, url, body, null, cancellationToken).ConfigureAwait(false)).Value;

    /// <summary>
    /// JSON in, JSON out, and the answer's header <paramref name="header"/> (its values joined by commas; null when it has
    /// none), e.g. the receipts in <c>X-Faden-Provenance</c>.
    /// </summary>
    public async Task<(T Value, string? Header)> SendJsonAsync<T>(HttpMethod method, Uri url, object? body, string? header,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(() => JsonRequest(method, url, body),
            HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        var text = await TextOf(response).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw ErrorReader.ToException(response, text);
        }
        var value = header is null ? null : HeaderValue(response, header);
        return (Answer<T>(text, method, url), value);
    }

    /// <summary>
    /// The answer as <typeparamref name="T"/>: a value, or a <see cref="FadenstackException"/> naming the route when the
    /// server sent nothing or JSON <c>null</c> -- never a null behind a non-null type. <c>bool</c> means "no body expected".
    /// </summary>
    private static T Answer<T>(string text, HttpMethod method, Uri url)
    {
        if (typeof(T) == typeof(bool))
        {
            return default!;
        }
        var answer = string.IsNullOrWhiteSpace(text) ? default : JsonSerializer.Deserialize<T>(text, FadenstackJson.Options);
        if (answer is null || answer is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined })
        {
            throw new FadenstackException($"The server sent no answer to {method.Method} {RouteTemplate.Of(url)}.");
        }
        return answer;
    }

    /// <summary>
    /// A response's body as text; empty when it has none. On .NET Framework a response without content (a 204 from a
    /// host's own handler) has <see cref="HttpResponseMessage.Content"/> null, which .NET 5+ never has.
    /// </summary>
    internal static Task<string> TextOf(HttpResponseMessage response) =>
        response.Content is null ? Task.FromResult("") : response.Content.ReadAsStringAsync();

    /// <summary>A response header's values, joined by commas, from the headers or the content's headers; null when absent.</summary>
    internal static string? HeaderValue(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) || response.Content?.Headers.TryGetValues(name, out values) == true
            ? string.Join(",", values)
            : null;

    public Task<T> GetAsync<T>(Uri url, CancellationToken cancellationToken = default) =>
        SendJsonAsync<T>(HttpMethod.Get, url, null, cancellationToken);

    public Task<T> PostAsync<T>(Uri url, object? body, CancellationToken cancellationToken = default) =>
        SendJsonAsync<T>(HttpMethod.Post, url, body, cancellationToken);

    /// <summary>A POST with request headers of its own (e.g. <c>X-Faden-Conversation-Id</c>).</summary>
    public async Task<T> PostAsync<T>(Uri url, object? body, IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(() =>
        {
            var request = JsonRequest(HttpMethod.Post, url, body);
            foreach (var header in headers)
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            return request;
        }, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        var text = await TextOf(response).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw ErrorReader.ToException(response, text);
        }
        return Answer<T>(text, HttpMethod.Post, url);
    }

    public Task<T> PutAsync<T>(Uri url, object? body, CancellationToken cancellationToken = default) =>
        SendJsonAsync<T>(HttpMethod.Put, url, body, cancellationToken);

    public Task<T> PatchAsync<T>(Uri url, object? body, CancellationToken cancellationToken = default) =>
        SendJsonAsync<T>(new HttpMethod("PATCH"), url, body, cancellationToken);

    public Task DeleteAsync(Uri url, CancellationToken cancellationToken = default) =>
        SendJsonAsync<bool>(HttpMethod.Delete, url, null, cancellationToken);

    /// <summary>A gateway route: <c>Gateway("v1/sessions")</c>.</summary>
    public Uri Gateway(string relative) => new(ServerUrl, relative.TrimStart('/'));

    /// <summary>A backend route: <c>Api("api/agent-tokens")</c>.</summary>
    public Uri Api(string relative) => new(ApiUrl, relative.TrimStart('/'));

    /// <summary>
    /// What this SDK announces it can do beyond the agent API it was written for (sdk/40 §3 rule 5): the server offers
    /// new levels and fields only to clients that name them.
    /// </summary>
    public const string SupportsHeader = "X-Faden-Client-Supports";

    /// <summary>
    /// Bypass: its confirmation, its grant, its marker and the report at the end of each turn (sdk/40 A3); and the second
    /// sign-in in the browser before it is switched on (sdk/41), without which the server offers no Bypass.
    /// </summary>
    public const string Supports = "tool_mode.bypass, bypass.step_up";

    /// <summary>
    /// Whether a 401 is a step-up challenge (RFC 9470 <c>insufficient_user_authentication</c>): a fresh sign-in is needed
    /// for this operation, which a new access token does not give.
    /// </summary>
    internal static bool IsStepUpChallenge(HttpResponseMessage response) =>
        response.Headers.WwwAuthenticate.Any(h =>
            h.Parameter?.IndexOf("insufficient_user_authentication", StringComparison.Ordinal) >= 0);

    internal static HttpRequestMessage JsonRequest(HttpMethod method, Uri url, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation(SupportsHeader, Supports);
        if (body is not null)
        {
            var json = body is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(body, FadenstackJson.Options);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        else if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
            // A write gets content even with no body: an empty one (Content-Length: 0, no Content-Type). Without any,
            // SocketsHttpHandler sends a DELETE or POST again when the server closes a reused connection before it
            // answers: a write without a body went out up to four times on .NET 10.
            request.Content = new ByteArrayContent(Array.Empty<byte>());
        }
        return request;
    }

    /// <summary>
    /// A handler with the client's TLS settings (the trusted CA, <see cref="FadenstackClientOptions.AllowInsecureHttp"/>),
    /// for a host's own requests to the same server (e.g. its sign-in). It follows no redirect: the SDK reports one as a
    /// <see cref="FadenstackApiException"/> with the code <c>redirect</c>. A host that passes its own
    /// <see cref="FadenstackClientOptions.HttpClient"/> decides that for itself.
    /// </summary>
    public static HttpMessageHandler CreateHandler(FadenstackClientOptions options) => CreateHandlerSeeing(options, null);

    /// <summary>
    /// <see cref="CreateHandler"/>, and <paramref name="refused"/> hears what a refused handshake
    /// showed (the server check, for the wizard's "Trust this server"). The decision is the same with or without it.
    /// </summary>
    internal static HttpClientHandler CreateHandlerSeeing(FadenstackClientOptions options, Action<RefusedCertificate>? refused)
    {
        // No redirect is followed: a 307 or 308 would send the request's body again, to wherever it points (see Redirected).
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (IsNetFramework)
        {
            // A native host (Word, any native application) gives .NET Framework no target framework, so it keeps the
            // legacy defaults -- SSL 3 and TLS 1.0 -- and servers refuse the handshake ("Could not create SSL/TLS
            // secure channel"). TLS 1.2 and 1.3 on this handler, not ServicePointManager: that is the host's,
            // shared with every other add-in in the process.
            handler.SslProtocols = ModernTls();
            // .NET Framework allows a client process 2 connections per server, and a streamed answer holds one
            // the whole time: in an Office application with four agent panes, two waited for the other two
            // (measured). Raised on this handler, for this server: the process default stays the host's.
            handler.MaxConnectionsPerServer = NetFrameworkConnectionsPerServer;
        }
        var authority = options.TrustedCaCertificate is { } ca ? new X509Certificate2(ca) : null;
        if (authority is not null || refused is not null)
        {
            // Per connection, never process-wide: the SDK runs inside other people's processes.
            handler.ServerCertificateCustomValidationCallback = (_, certificate, chain, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None || (authority is not null && ChainsTo(certificate, authority, errors, chain)))
                {
                    return true;
                }
                refused?.Invoke(RefusedCertificate.Of(certificate, chain, errors));
                return false;
            };
        }
        return handler;
    }

    /// <summary>Connections to the server one process may hold on .NET Framework (its default is 2; .NET 8+ has no limit).</summary>
    internal const int NetFrameworkConnectionsPerServer = 32;

    private static readonly bool IsNetFramework =
        System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription.StartsWith(".NET Framework", StringComparison.Ordinal);

    /// <summary>TLS 1.2 and 1.3 (1.3 is unknown to .NET Framework before 4.8, which then gets 1.2).</summary>
    internal static System.Security.Authentication.SslProtocols ModernTls()
    {
        const System.Security.Authentication.SslProtocols tls13 = (System.Security.Authentication.SslProtocols)12288;
        return Enum.IsDefined(typeof(System.Security.Authentication.SslProtocols), tls13)
            ? System.Security.Authentication.SslProtocols.Tls12 | tls13
            : System.Security.Authentication.SslProtocols.Tls12;
    }

    /// <summary>
    /// Whether <paramref name="certificate"/> is the trusted <paramref name="authority"/> itself (pinned, while in date) or chains to it.
    /// <paramref name="shown"/> is the handshake's chain: the certificates the server sent and the intermediates in it help the chain
    /// reach the authority (a root, an intermediate, the server: T1, sdk 0.3.7). They never make a certificate trusted: the chain's root
    /// must still be the authority, byte for byte, and a wrong name or a certificate not made for servers is never excused
    /// (ASVS 5.0 V12.3.2).
    /// </summary>
    internal static bool ChainsTo(X509Certificate2? certificate, X509Certificate2 authority,
        System.Net.Security.SslPolicyErrors errors, X509Chain? shown = null)
    {
        if (certificate is null || (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            return false; // a name mismatch is never excused
        }
        if (!ForServers(certificate))
        {
            return false; // a certificate made for something else than a TLS server, as the system's own check refuses it
        }
        if (SameBytes(certificate, authority))
        {
            // The very certificate that was trusted (a server that sends only its own certificate): pinned, while in date.
            var now = DateTime.Now;
            return now >= certificate.NotBefore && now <= certificate.NotAfter;
        }
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        chain.ChainPolicy.ExtraStore.Add(authority);
        foreach (var between in Intermediates(certificate, shown))
        {
            chain.ChainPolicy.ExtraStore.Add(between);
        }
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")); // every certificate on the way may serve a TLS server
        if (!chain.Build(certificate))
        {
            return false;
        }
        var root = chain.ChainElements[chain.ChainElements.Count - 1].Certificate;
        return SameBytes(root, authority);
    }

    // What the server sent (the handshake chain's extra store, on .NET 8 and later) and the intermediates the system put in that chain
    // (.NET Framework fills only the elements): never the server's own certificate, never a self-issued one (a root comes only as the
    // authority).
    private static IEnumerable<X509Certificate2> Intermediates(X509Certificate2 certificate, X509Chain? shown)
    {
        if (shown is null)
        {
            yield break;
        }
        foreach (var sent in shown.ChainPolicy.ExtraStore)
        {
            if (!SameBytes(sent, certificate) && !SelfIssued(sent))
            {
                yield return sent;
            }
        }
        foreach (X509ChainElement element in shown.ChainElements)
        {
            if (!SameBytes(element.Certificate, certificate) && !SelfIssued(element.Certificate))
            {
                yield return element.Certificate;
            }
        }
    }

    internal static bool SelfIssued(X509Certificate2 certificate) => SameBytes(certificate.SubjectName.RawData, certificate.IssuerName.RawData);

    private static bool SameBytes(X509Certificate2 a, X509Certificate2 b) => SameBytes(a.RawData, b.RawData);

    internal static bool SameBytes(byte[] x, byte[] y)
    {
        if (x.Length != y.Length)
        {
            return false;
        }
        for (var i = 0; i < x.Length; i++)
        {
            if (x[i] != y[i])
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>The certificate may serve TLS: no extended key usage at all, or one that names server authentication or any use.</summary>
    internal static bool ForServers(X509Certificate2 certificate)
    {
        foreach (var extension in certificate.Extensions)
        {
            if (extension is X509EnhancedKeyUsageExtension usage)
            {
                foreach (var oid in usage.EnhancedKeyUsages)
                {
                    if (oid.Value is "1.3.6.1.5.5.7.3.1" or "2.5.29.37.0")
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        return true;
    }

    private static Uri WithSlash(Uri url) =>
        url.AbsoluteUri.EndsWith("/", StringComparison.Ordinal) ? url : new Uri(url.AbsoluteUri + "/");

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
