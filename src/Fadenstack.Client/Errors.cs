using System.Net;
using System.Text.Json;

namespace Fadenstack;

/// <summary>Something went wrong reaching Fadenstack, or the server refused the request.</summary>
public class FadenstackException : Exception
{
    public FadenstackException(string message, Exception? inner = null) : base(message, inner)
    {
    }

    /// <summary>
    /// The error came from the person's own AI endpoint (standalone mode), not from a Fadenstack server (sdk 0.3.1-rc.4). Its
    /// <see cref="Exception.Message"/> is then the SDK's own sentence with the status and a checked code only.
    /// </summary>
    public bool FromEndpoint { get; internal set; }

    /// <summary>
    /// What the endpoint itself said about the error (cut to 300 characters, control characters removed), or null. It can echo what
    /// was sent -- the model's raw arguments, what the person wrote (Ollama's <c>error parsing tool call: raw='…'</c>) -- so it is kept
    /// out of <see cref="Exception.Message"/>, the SDK never logs or shows it, and a host that logs it decides that itself (OWASP
    /// ASVS 5.0 V16.2, V16.5.1).
    /// </summary>
    public string? EndpointMessage { get; internal set; }
}

/// <summary>The server answered with an error: its status, and the OpenAI-shaped error's fields.</summary>
public class FadenstackApiException : FadenstackException
{
    public FadenstackApiException(HttpStatusCode status, string message, string? code = null, string? type = null,
        string? param = null) : base(message)
    {
        Status = status;
        Code = code;
        Type = type;
        Param = param;
    }

    public HttpStatusCode Status { get; }

    /// <summary>The error code, e.g. <c>agent_not_granted</c>, <c>bypass_step_up_required</c>.</summary>
    public string? Code { get; }

    public string? Type { get; }

    public string? Param { get; }

    /// <summary>
    /// The error's <c>faden</c> block, as the server sent it (decision id, governance, ...), or null: kept for every error,
    /// whatever its status, so a refusal's details are not lost.
    /// </summary>
    public JsonElement? Faden { get; internal set; }

    /// <summary>
    /// The server refused a picture because image generation is off in this version (core 0.7.1, EU AI Act Article 5): a 403 whose code is
    /// <see cref="ErrorCodes.ImagesDisabled"/>. Other 403s are not.
    /// </summary>
    public bool IsImagesDisabled => (int)Status == 403 && string.Equals(Code, ErrorCodes.ImagesDisabled, StringComparison.Ordinal);

    /// <summary>
    /// The organisation turned this agent off (core 0.7.1, the off-switch): a 403 whose code is <see cref="ErrorCodes.AgentDisabled"/>.
    /// It is not temporary and not worth a retry: the agent stays off until an administrator turns it on. Other 403s are not.
    /// TypeScript: <c>isAgentDisabled(error)</c>.
    /// </summary>
    public bool IsAgentDisabled => (int)Status == 403 && string.Equals(Code, ErrorCodes.AgentDisabled, StringComparison.Ordinal);

    /// <summary>
    /// The gateway refused a picture part (core 0.7.1 rc23): a 400 whose code is <see cref="ErrorCodes.PictureTypeNotAllowed"/>,
    /// <see cref="ErrorCodes.PictureMissing"/> or <see cref="ErrorCodes.EmbedsNotAllowed"/>; null for any other error. TypeScript: <c>pictureRefusalOf(error)</c>.
    /// </summary>
    public PictureRefusal? PictureRefusal =>
        (int)Status == 403 && string.Equals(Code, ErrorCodes.PiiPicturesRefused, StringComparison.Ordinal) ? Fadenstack.PictureRefusal.NotChecked
        : (int)Status != 400 ? null
        : string.Equals(Code, ErrorCodes.PictureTypeNotAllowed, StringComparison.Ordinal) ? Fadenstack.PictureRefusal.Type
        : string.Equals(Code, ErrorCodes.PictureMissing, StringComparison.Ordinal) ? Fadenstack.PictureRefusal.Missing
        : string.Equals(Code, ErrorCodes.EmbedsNotAllowed, StringComparison.Ordinal) ? Fadenstack.PictureRefusal.Embeds
        : null;

    /// <summary>The gateway's refusal of a picture that <paramref name="error"/> (or an error it was caused by) is, or null. TypeScript: <c>pictureRefusalOf</c>.</summary>
    public static PictureRefusal? PictureRefusalOf(Exception? error)
    {
        for (var depth = 0; error is not null && depth < 8; error = error.InnerException, depth++)
        {
            if (error is FadenstackApiException { PictureRefusal: { } refusal })
            {
                return refusal;
            }
        }
        return null;
    }
}

/// <summary>Why the gateway refused a picture part (<see cref="FadenstackApiException.PictureRefusal"/>).</summary>
public enum PictureRefusal
{
    /// <summary><c>picture_type_not_allowed</c>: the first bytes are not a PNG, JPEG, WebP or GIF.</summary>
    Type,

    /// <summary><c>picture_missing</c>: a picture part without data.</summary>
    Missing,

    /// <summary><c>embeds_not_allowed</c>: an <c>image_embeds</c> or <c>audio_embeds</c> part.</summary>
    Embeds,

    /// <summary>
    /// <c>pii_pictures_refused</c> (403, core 0.7.2): pictures are not checked for personal data, and the organisation does not send them
    /// unchecked. The message goes without the picture (sdk 0.3.1-rc.4).
    /// </summary>
    NotChecked,
}

/// <summary>Error codes the server sends that an app may act on (<see cref="FadenstackApiException.Code"/>).</summary>
public static class ErrorCodes
{
    /// <summary>
    /// 403, error type <c>invalid_request_error</c>: image generation (<c>/v1/images/generations</c>, <see cref="Resources.AgentResource.GenerateImagesAsync"/>)
    /// is turned off in this version, and <see cref="Models.AgentProfile.Images"/> is false. It is not temporary: do not retry.
    /// </summary>
    public const string ImagesDisabled = "images_disabled";

    /// <summary>
    /// 403, error type <c>permission_error</c>: the organisation turned this agent off (core 0.7.1). Every agent route but the profile, the
    /// events and the manifest answers it until the agent is turned on again; do not retry (<see cref="FadenstackApiException.IsAgentDisabled"/>).
    /// TypeScript: <c>errorCodes.agentDisabled</c>.
    /// </summary>
    public const string AgentDisabled = "agent_disabled";

    /// <summary>
    /// 400 (core 0.7.1 rc23): a picture part whose first bytes are not a PNG, JPEG, WebP or GIF; <see cref="FadenstackApiException.Param"/> is the
    /// part's place in the messages. TypeScript: <c>ErrorCodes.pictureTypeNotAllowed</c>.
    /// </summary>
    public const string PictureTypeNotAllowed = "picture_type_not_allowed";

    /// <summary>400 (core 0.7.1 rc23): a picture part without data. TypeScript: <c>ErrorCodes.pictureMissing</c>.</summary>
    public const string PictureMissing = "picture_missing";

    /// <summary>400 (core 0.7.1 rc23): an <c>image_embeds</c> or <c>audio_embeds</c> part. TypeScript: <c>ErrorCodes.embedsNotAllowed</c>.</summary>
    public const string EmbedsNotAllowed = "embeds_not_allowed";

    /// <summary>
    /// 403 (core 0.7.2): with personal-data checks on, the organisation refuses pictures, which are not checked (an administrator's
    /// setting); nothing was sent. TypeScript: <c>ErrorCodes.piiPicturesRefused</c>.
    /// </summary>
    public const string PiiPicturesRefused = "pii_pictures_refused";

    /// <summary>
    /// 400 (core 0.7.2, and OpenAI's own code): the request is longer than the model's context. The SDK builds the request again
    /// smaller once. TypeScript: <c>ErrorCodes.contextLengthExceeded</c>.
    /// </summary>
    public const string ContextLengthExceeded = "context_length_exceeded";
}

/// <summary>401: no or a bad token. For an agent: sign in again.</summary>
public sealed class FadenstackAuthenticationException : FadenstackApiException
{
    public FadenstackAuthenticationException(HttpStatusCode status, string message, string? code = null)
        : base(status, message, code, "authentication_error")
    {
    }
}

/// <summary>403: the user may not do this (no grant, the agent is retired, ...).</summary>
public sealed class FadenstackPermissionException : FadenstackApiException
{
    public FadenstackPermissionException(HttpStatusCode status, string message, string? code = null, string? type = null)
        : base(status, message, code, type)
    {
    }
}

/// <summary>429: a limit applied. <see cref="FadenstackApiException.Code"/> says which; <see cref="RetryAfter"/> says when to try again, if the server said.</summary>
public sealed class FadenstackRateLimitedException : FadenstackApiException
{
    public FadenstackRateLimitedException(HttpStatusCode status, string message, string? code, TimeSpan? retryAfter)
        : base(status, message, code, "rate_limit_error")
    {
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }
}

/// <summary>An answer that had started broke off; the server said so before it ended.</summary>
public sealed class FadenstackStreamException : FadenstackException
{
    public FadenstackStreamException(string message, string? code) : base(message)
    {
        Code = code;
    }

    public string? Code { get; }
}

/// <summary>Nothing answered at the server's address: refused, not found, no answer in time (sdk/51 I15).</summary>
public class FadenstackUnreachableException : FadenstackException
{
    public FadenstackUnreachableException(string message, Exception? inner = null) : base(message, inner)
    {
    }

    /// <summary>
    /// The typed error for a request that got no answer: <see cref="ServerCertificateException"/> when TLS refused the
    /// server's certificate (with what the handshake showed, when <paramref name="seen"/> has it), else unreachable with
    /// <paramref name="message"/>.
    /// </summary>
    internal static FadenstackException Of(Exception error, string message, RefusedCertificate? seen = null)
    {
        for (var inner = error; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.Security.Authentication.AuthenticationException)
            {
                return ServerCertificateException.Of(seen, error);
            }
        }
        return new FadenstackUnreachableException(message, error);
    }
}

/// <summary>
/// The server's certificate is not trusted (an unknown CA, a name that does not match, expired). A CA of one's own is
/// trusted through the connection's settings or the machine policy. Since sdk 0.3.6 the person may also trust an unknown
/// authority for one server in the wizard (<see cref="Problem"/> <see cref="ServerCertificateProblem.UnknownAuthority"/>, the
/// machine policy's <c>acceptCertificates</c>); a wrong name, a time problem or anything else is never settled by a click.
/// </summary>
public sealed class ServerCertificateException : FadenstackException
{
    private const string Generic =
        "The server's certificate is not trusted (an unknown CA, a name that does not match, or expired). Ask IT: a CA of your own comes from the machine policy or the app's settings.";

    public ServerCertificateException(string message, Exception? inner = null) : base(message, inner)
    {
    }

    public ServerCertificateException(string message, ServerCertificateProblem problem, ServerCertificate? certificate,
        Exception? inner = null) : base(message, inner)
    {
        Problem = problem;
        Certificate = certificate;
    }

    /// <summary>Why the certificate was refused; <see cref="ServerCertificateProblem.Unexamined"/> where the SDK did not look.</summary>
    public ServerCertificateProblem Problem { get; }

    /// <summary>The certificate the server showed, where the SDK saw it (the server check with its own client).</summary>
    public ServerCertificate? Certificate { get; }

    internal static ServerCertificateException Of(RefusedCertificate? seen, Exception inner) => seen?.Problem switch
    {
        ServerCertificateProblem.UnknownAuthority => new ServerCertificateException(
            "The server's certificate comes from an authority this computer does not know. A connection wizard may offer to trust it for this server where the machine policy allows it; otherwise IT gives the organisation's CA.",
            seen.Problem, seen.Certificate, inner),
        ServerCertificateProblem.NameMismatch => new ServerCertificateException(
            "The server's certificate is for another name than this address.", seen.Problem, seen.Certificate, inner),
        ServerCertificateProblem.Expired => new ServerCertificateException(
            "The server's certificate has expired or is not valid yet, or this computer's clock is wrong.", seen.Problem, seen.Certificate, inner),
        ServerCertificateProblem.Refused => new ServerCertificateException(Generic, seen.Problem, seen.Certificate, inner),
        _ => new ServerCertificateException(Generic, inner),
    };
}

/// <summary>
/// The server named a sign-in page on another address than its own, and the SDK did not use it. A server builds the page
/// from the request's <c>Host</c> and <c>X-Forwarded-Proto</c>: use the address the console uses (https, the public name).
/// </summary>
public sealed class FadenstackPairingPageElsewhereException : FadenstackException
{
    public FadenstackPairingPageElsewhereException(string message) : base(message)
    {
    }
}

/// <summary>An address that must be https is not (plain http only to this machine, or where a setting allows it).</summary>
public sealed class FadenstackHttpsRequiredException : ArgumentException
{
    public FadenstackHttpsRequiredException(string message, string? paramName = null) : base(message, paramName)
    {
    }
}

/// <summary>The e-mail or password is not right (the password sign-in of a server without pairing).</summary>
public sealed class FadenstackBadCredentialsException : FadenstackApiException
{
    public FadenstackBadCredentialsException(HttpStatusCode status, string message) : base(status, message, "LOGIN_BAD_CREDENTIALS")
    {
    }
}

/// <summary>The agent's sign-in is gone (never made, expired, or revoked): sign in again.</summary>
public sealed class FadenstackSignInRequiredException : FadenstackException
{
    public FadenstackSignInRequiredException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}
