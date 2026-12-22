using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Agents;
using Fadenstack.Auth;
using Fadenstack.Http;
using Fadenstack.Models;
using Fadenstack.Storage;
using Fadenstack.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fadenstack.Provenance;

/// <summary>What the device's own provenance backend does beyond its defaults.</summary>
public sealed record LocalProvenanceOptions
{
    /// <summary>
    /// The RFC 3161 time-stamp authority a record's signature is sent to when the machine policy says <c>on</c> (only the
    /// signature's SHA-256 leaves the device). A policy address replaces it; <c>off</c>, or null here, sends nothing.
    /// </summary>
    public Uri? TimestampAuthority { get; init; } = DefaultTimestampAuthority;

    /// <summary>DigiCert's public service (owner, 14 Nov). Plain http is fine: the token is signed, and only a hash leaves.</summary>
    public static Uri DefaultTimestampAuthority { get; } = new("http://timestamp.digicert.com");

    /// <summary>Whether records are time-stamped at all (the app's own switch; the machine policy has its own).</summary>
    public bool Timestamping { get; init; } = true;

    /// <summary>How long the authority may take before the record goes without a token and waits in the queue.</summary>
    public TimeSpan TimestampTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Roots trusted for the authority's certificate besides DigiCert's, which the SDK carries: the roots an organisation's own
    /// time-stamp server (the machine policy's <c>timestamping</c>) chains to. The computer's certificate store is not asked. A
    /// token whose signer chains to none of them does not count; the TypeScript SDK's <c>timestampRoots</c> works the same.
    /// </summary>
    public X509Certificate2Collection? TimestampRoots { get; init; }

    /// <summary>How many queued records are stamped at a time, once the authority answers again.</summary>
    public int QueueBatch { get; init; } = 20;

    /// <summary>Where the backend logs what it skips (event ids only, never a value); the agent's logger once it signs a record, else none.</summary>
    public ILogger? Logger { get; init; }

    /// <summary>The handler the time-stamp request goes through (tests, a proxy); the SDK's own when null.</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>
    /// Who provides the AI system, as the record names it: <c>standalone</c> (owner, 14 Nov); a server names its organisation
    /// there, and an app may set the organisation's name.
    /// </summary>
    public string Provider { get; init; } = "standalone";

    /// <summary>
    /// The signer; the installation's (a key per OS user and own-AI person, kept by the OS key store) when null. One the app gives signs for
    /// every own-AI person this is used for.
    /// </summary>
    public DeviceSigner? Signer { get; init; }

    /// <summary>How the key's file is encrypted, for a test; the device's default otherwise.</summary>
    internal ISecretProtector? Protector { get; init; }

    /// <summary>
    /// Where the records, the queue and the placement log go; the <c>provenance</c> folder of the agent's own-AI person when null. A folder
    /// the app gives is the first person's: a further one's (<see cref="LocalProfileOptions.Person"/>) always go into their own
    /// <c>provenance</c> folder, so that "Export my data" and "Remove my data" find each person's records and nobody else's.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>The largest the placement log grows before it rotates.</summary>
    public long MaxLogBytes { get; init; } = 1024 * 1024;

    /// <summary>How many rotated logs are kept besides the current one.</summary>
    public int KeepLogs { get; init; } = 3;

    /// <summary>The time, for the record and the queue; tests set it.</summary>
    public Func<DateTimeOffset>? Clock { get; init; }
}

/// <summary>
/// Provenance with no server (sdk/51 F10): the device's own policy defaults, records signed on the device in the server's
/// format (<see cref="DeviceSigner"/>) with an RFC 3161 time-stamp from DigiCert, and placements in a local log that rotates.
/// Nothing leaves the device but the signature's hash to the time-stamp authority, and that only when the policy allows.
/// </summary>
/// <remarks>
/// <para>
/// The local backup (owner, 14 Nov): every signed record is kept on the device with its token. When the authority cannot be
/// reached, the record keeps the device's clock, labelled as such (<c>time_source: device-clock</c>), and waits in the queue
/// (it survives a restart: the queue is the kept records still waiting); it is stamped when the authority answers again,
/// so it then also proves it existed no later than that time.
/// </para>
/// <para>
/// The record's <c>content_hash</c> is the plain SHA-256 of the content (<c>hash_key_version</c> 0): a server's is a keyed
/// HMAC under its own key version, which a device does not have.
/// </para>
/// </remarks>
public sealed class LocalProvenanceBackend : IProvenanceBackend, IDisposable
{
    /// <summary>The <c>hash_key_version</c> of a device's record: the content's plain SHA-256.</summary>
    public const int PlainHashKeyVersion = 0;

    /// <summary>What dated the record: the authority's token, or the device's clock (labelled, until a token comes).</summary>
    public const string AuthorityTime = "authority";

    public const string DeviceClockTime = "device-clock";

    private const string SourceTypes = "http://cv.iptc.org/newscodes/digitalsourcetype/";

    /// <summary>The own-AI person the records and the signing key are kept for; fixed, so a key is never read for one and used for another.</summary>
    private readonly string _userId;

    /// <summary>The device's further own-AI persons' backends by user id, made when an agent of theirs is first seen; held by the first one's.</summary>
    private readonly Dictionary<string, LocalProvenanceBackend> _persons = new(StringComparer.Ordinal);
    private readonly LocalProvenanceBackend _first;
    private readonly LocalProvenanceOptions _options;
    private readonly object _signerLock = new();
    private DeviceSigner? _signer;
    private DateTime _signerWritten;
    private DateTimeOffset _signerTried;
    private int _signerRemovals;
    private readonly Lazy<HttpClient> _http;
    private readonly object _logLock = new();
    private readonly SemaphoreSlim _queueGate = new(1, 1);
    private ILogger _logger;

    public LocalProvenanceBackend(LocalProvenanceOptions? options = null) : this(options, LocalAgentBackend.StandaloneId, null)
    {
    }

    private LocalProvenanceBackend(LocalProvenanceOptions? options, string userId, LocalProvenanceBackend? first)
    {
        _userId = userId;
        _first = first ?? this;
        _options = options ?? new LocalProvenanceOptions();
        _logger = _options.Logger ?? NullLogger.Instance;
        _http = new Lazy<HttpClient>(() => _options.Handler is { } handler
            ? new HttpClient(handler, disposeHandler: false)
            : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }));
    }

    public LocalProvenanceOptions Options => _options;

    /// <summary>
    /// The backend of <paramref name="agent"/>'s own-AI person (<see cref="LocalProfileOptions.Person"/>): this one for the device's first
    /// person, one of their own for each further one, with that person's records and signing key. Signing, reporting and
    /// <see cref="FlushTimestampQueueAsync"/> go to it by themselves; an app asks for it to read a person's <see cref="KeptRecords"/>.
    /// Asked by the agent, not by its profile, so it is right before the agent has started (OWASP ASVS 5.0 V8.2.2). An agent signed in
    /// to a server (an app that passes this backend for it) has no own-AI person: its records and key go to the folder of the person
    /// the server signed in, where that identity's export and removal find them, never into an own-AI person's (ASVS 5.0 V8.2.2).
    /// </summary>
    /// <exception cref="InvalidOperationException">An agent of a server whose profile names no person (not started, or an older server).</exception>
    public LocalProvenanceBackend For(FadenstackAgent agent)
    {
        if (agent is null)
        {
            throw new ArgumentNullException(nameof(agent));
        }
        var userId = agent.OwnAiUserId ?? ServerPerson(agent);
        if (string.Equals(userId, _userId, StringComparison.Ordinal))
        {
            return this;
        }
        if (!ReferenceEquals(_first, this))
        {
            return _first.For(agent);
        }
        lock (_persons)
        {
            if (!_persons.TryGetValue(userId, out var own))
            {
                _persons[userId] = own = new LocalProvenanceBackend(_options, userId, this);
            }
            return own;
        }
    }

    /// <summary>The user id of the person a server signed in for <paramref name="agent"/>, as the SDK keeps it (its folder's id).</summary>
    private static string ServerPerson(FadenstackAgent agent)
    {
        Models.AgentPrincipal? principal;
        try
        {
            principal = agent.Profile.Principal;
        }
        catch (InvalidOperationException)
        {
            principal = null; // not started: no person is known yet
        }
        return principal?.UserId is { Length: > 0 } user ? user
            : throw new InvalidOperationException("The agent's server has named no person yet, so its provenance records have no folder to go to.");
    }

    /// <summary>Where the person's signing key lies, when the app gave no signer.</summary>
    internal string SignerFile => Path.Combine(FadenstackPaths.User(_userId, "keys"), "provenance-signing.key");

    /// <summary>
    /// The device's signer (made, or read from the OS key store, on first use). A key whose file is gone or another one's is not used any
    /// more: after "Remove my data", here or in another app, the next record is signed with a new key, not with the removed one. While the
    /// key store is locked a key in memory signs, and the kept one is asked for again after <see cref="KeyStoreRetry"/>.
    /// </summary>
    public DeviceSigner Signer
    {
        get
        {
            if (_options.Signer is { } given)
            {
                return given;
            }
            lock (_signerLock)
            {
                var protector = _options.Protector ?? SecretProtection.Default;
                var removals = ChatRemovals.Count(FadenstackPaths.UserFolder(_userId), null);
                var before = removals == _signerRemovals ? _signer : null; // a removal takes a key in memory too
                if (before is { Persisted: false } && (!protector.Encrypts || (Now - _signerTried).Duration() < KeyStoreRetry))
                {
                    return before;
                }
                var file = SignerFile;
                var there = File.Exists(file);
                var written = File.GetLastWriteTimeUtc(file); // looked at before the key is read, so one that is replaced meanwhile is read next time
                if (before is { Persisted: true } && there && written == _signerWritten)
                {
                    return before;
                }
                // The one before is not disposed: a record may be being signed with it.
                var signer = DeviceSigner.ForInstallation(file, protector);
                if (before is { Persisted: false } && !signer.Persisted)
                {
                    signer.Dispose(); // still locked: one key in memory for all of that time, not one per try
                    signer = before;
                }
                else if (protector.Encrypts && !signer.Persisted)
                {
                    Log.SignedInMemory(_logger);
                }
                (_signer, _signerRemovals, _signerTried, _signerWritten) = (signer, removals, Now, there ? written : File.GetLastWriteTimeUtc(file));
                return signer;
            }
        }
    }

    /// <summary>How long a key in memory signs before the locked key store is asked for the kept one again: it may ask the person each time.</summary>
    internal static readonly TimeSpan KeyStoreRetry = TimeSpan.FromMinutes(1);

    private DateTimeOffset Now => _options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    // A folder the app chose holds the first person's records; a further person's stay with the rest of that person's data.
    private string Folder => ChosenFolder ?? Path.Combine(FadenstackPaths.UserFolder(_userId), "provenance");

    private string RecordsFolder => Path.Combine(Folder, "records");

    private string? ChosenFolder => ReferenceEquals(_first, this) ? _options.Folder : null;

    /// <summary>Makes the folder for what is about to be written, owner only. Reading never does: a removed person's folder stays gone.</summary>
    private void MakeFolder(string folder)
    {
        if (ChosenFolder is null)
        {
            FadenstackPaths.User(_userId, "provenance");
        }
        Directory.CreateDirectory(folder);
    }

    /// <summary>The local defaults: mark everything but standard editing (the default exempt kinds), record what is missing.</summary>
    public Task<ProvenancePolicy> GetPolicyAsync(FadenstackAgent agent, CancellationToken cancellationToken) =>
        Task.FromResult(new ProvenancePolicy());

    public Task<SignedRecord> SignRecordAsync(FadenstackAgent agent, RecordRequest request, CancellationToken cancellationToken) =>
        For(agent).SignOwnAsync(agent, request, cancellationToken);

    private async Task<SignedRecord> SignOwnAsync(FadenstackAgent agent, RecordRequest request, CancellationToken cancellationToken)
    {
        UseLogger(agent);
        var app = agent.App;
        var record = new ProvenanceRecord
        {
            Id = Guid.NewGuid().ToString("D"),
            DigitalSourceType = SourceTypes + (request.EditKind == EditKind.Generated
                ? "trainedAlgorithmicMedia" : "compositeWithTrainedAlgorithmicMedia"),
            EditKind = request.EditKind,
            System = new ProvenanceSystem
            {
                Name = app?.Name is { Length: > 0 } name ? name : "Fadenstack SDK",
                Version = app?.Version is { Length: > 0 } version ? version : SdkInfo.Version,
            },
            Provider = _options.Provider,
            CreatedAt = Truncated(Now),
            MediaType = request.MediaType,
            ContentHash = request.ContentSha256,
            HashKeyVersion = PlainHashKeyVersion,
            TextHash = request.TextSha256,
            Model = request.Model is { Length: > 0 } model ? new ProvenanceModel { Id = model } : null,
            ReceiptId = request.ReceiptId,
        };
        var payload = JsonNode.Parse(JsonSerializer.Serialize(record, FadenstackJson.Options))!;
        var removals = Removals();
        var signature = Signer.Sign(payload);
        // The machine policy may name its own server, or switch time-stamps off (F09): then nothing leaves the device.
        var authority = AuthorityFor(agent.MachinePolicy.Timestamping);
        var timestamp = authority is null ? null : await TimestampAsync(signature, authority, cancellationToken).ConfigureAwait(false);
        var signed = new SignedRecord { Record = record, Signature = signature, Timestamp = timestamp };
        Keep(new KeptRecord
        {
            Signed = signed,
            TimeSource = timestamp is null ? DeviceClockTime : AuthorityTime,
            Queued = timestamp is null && authority is not null,
        }, removals);
        if (timestamp is not null)
        {
            // The authority answers: what waited while it did not is stamped now.
            await StampQueuedAsync(authority!, cancellationToken).ConfigureAwait(false);
        }
        return signed;
    }

    /// <summary>
    /// Stamps the records that wait in the queue, when the authority the policy names answers (an app may call it at start;
    /// signing a record does it too, once the authority answers): those of the agent's person. The number stamped.
    /// </summary>
    public Task<int> FlushTimestampQueueAsync(FadenstackAgent agent, CancellationToken cancellationToken = default)
    {
        if (For(agent) is var own && !ReferenceEquals(own, this))
        {
            return own.FlushTimestampQueueAsync(agent, cancellationToken);
        }
        UseLogger(agent);
        return AuthorityFor(agent.MachinePolicy.Timestamping) is { } authority
            ? StampQueuedAsync(authority, cancellationToken)
            : Task.FromResult(0);
    }

    /// <summary>The records kept on the device, oldest first: each with its token, or labelled with the device's clock.</summary>
    public IReadOnlyList<KeptRecord> KeptRecords() =>
        Directory.Exists(RecordsFolder)
            ? Directory.GetFiles(RecordsFolder, "*.json").Select(Read).Where(r => r is not null).Select(r => r!)
                .OrderBy(r => r.Signed.Record.CreatedAt).ToList()
            : new List<KeptRecord>();

    /// <summary>The authority for the policy: its own server, DigiCert (the app's) for <c>on</c>, none for <c>off</c>.</summary>
    internal Uri? AuthorityFor(TimestampingPolicy policy) =>
        !_options.Timestamping ? null
        : policy.Mode switch
        {
            TimestampingMode.Off => null,
            TimestampingMode.OwnServer => policy.Server,
            _ => _options.TimestampAuthority,
        };

    private async Task<int> StampQueuedAsync(Uri authority, CancellationToken cancellationToken)
    {
        if (!await _queueGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return 0; // another stamping round is on its way
        }
        try
        {
            var stamped = 0;
            var removals = Removals();
            foreach (var waiting in KeptRecords().Where(r => r.Queued).Take(Math.Max(1, _options.QueueBatch)))
            {
                var token = await TimestampAsync(waiting.Signed.Signature, authority, cancellationToken).ConfigureAwait(false);
                if (token is null)
                {
                    break; // the authority stopped answering: the rest waits on
                }
                var kept = waiting with
                {
                    Signed = waiting.Signed with { Timestamp = token },
                    Queued = false,
                    StampedLaterAt = Now,
                };
                if (!Keep(kept, removals, again: true))
                {
                    break; // the person removed the records meanwhile, here or in another app: none comes back
                }
                stamped++;
            }
            return stamped;
        }
        finally
        {
            _queueGate.Release();
        }
    }

    /// <summary>The agent's logger, unless the app passed its own.</summary>
    private void UseLogger(FadenstackAgent agent)
    {
        if (_options.Logger is null)
        {
            _logger = Log.For(agent);
        }
    }

    /// <summary>
    /// A record's id as a file name: parsed as a GUID (format <c>D</c>) and written back, so nothing else -- <c>..</c>, a separator,
    /// a drive -- ever reaches a path. An id read back from disk is not trusted (ASVS 5.0 V5 file handling, V1 injection).
    /// </summary>
    private static bool TryFileName(string? id, out string fileName)
    {
        if (id is not null && Guid.TryParseExact(id, "D", out var guid))
        {
            fileName = guid.ToString("D") + ".json";
            return true;
        }
        fileName = "";
        return false;
    }

    /// <summary>
    /// Writes a record that was signed, or read, when the person's data had been removed <paramref name="removals"/> times; false when it was
    /// removed since: a record that waited for its time-stamp does not come back (GDPR Art. 17). <paramref name="again"/>: the record is there
    /// already, and one that is not any more was removed by another app.
    /// </summary>
    private bool Keep(KeptRecord kept, int removals, bool again = false)
    {
        if (!TryFileName(kept.Signed.Record.Id, out var fileName))
        {
            Log.RecordIdRejected(_logger);
            return true;
        }
        var there = true;
        return ChatRemovals.Write(RemovedWith, null, removals, () =>
        {
            var path = Path.Combine(RecordsFolder, fileName);
            if (again && !File.Exists(path))
            {
                there = false;
                return;
            }
            MakeFolder(RecordsFolder);
            SecretProtection.WriteOwnerOnly(path, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(kept, FadenstackJson.Options)));
        }) && there;
    }

    /// <summary>The person's folder, whose removal takes the records; null for a folder the app chose, which a removal leaves to the app.</summary>
    private string? RemovedWith => ChosenFolder is null ? FadenstackPaths.UserFolder(_userId) : null;

    internal int Removals() => ChatRemovals.Count(RemovedWith, null);

    private KeptRecord? Read(string path)
    {
        try
        {
            var kept = JsonSerializer.Deserialize<KeptRecord>(File.ReadAllText(path), FadenstackJson.Options);
            if (kept is not { Signed.Record.Id.Length: > 0 })
            {
                return null;
            }
            if (!TryFileName(kept.Signed.Record.Id, out _))
            {
                Log.RecordIdRejected(_logger); // an id that is no GUID is never turned into a path
                return null;
            }
            return kept;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null; // a damaged entry costs only that entry
        }
    }

    /// <summary>Appends the report to the local log; nothing leaves the device. A report of a record that was removed since is not kept.</summary>
    public Task ReportPlacementAsync(FadenstackAgent agent, PlacementReport report, CancellationToken cancellationToken)
    {
        var own = For(agent);
        own.Report(report, own.Removals());
        return Task.CompletedTask;
    }

    /// <summary>
    /// Appends the report of a call that began when the person's data had been removed <paramref name="removals"/> times. A line goes with its
    /// record: one whose record was removed since, here or in another app, is not written, and one of a record made after the removal is. A line
    /// without a record (unmarked or exempt content) belongs to its call, as the call's entry in the record of tool calls does (GDPR Art. 17).
    /// </summary>
    internal void Report(PlacementReport report, int removals)
    {
        var line = JsonSerializer.Serialize(report, FadenstackJson.Options) + "\n";
        var recorded = TryFileName(report.RecordId, out var record);
        ChatRemovals.Write(RemovedWith, null, recorded ? Removals() : removals, () =>
        {
            lock (_logLock)
            {
                if (recorded && !File.Exists(Path.Combine(RecordsFolder, record)))
                {
                    return;
                }
                MakeFolder(Folder);
                var log = Path.Combine(Folder, "placements.jsonl");
                if (File.Exists(log) && new FileInfo(log).Length + Encoding.UTF8.GetByteCount(line) > _options.MaxLogBytes)
                {
                    Rotate(log, Math.Max(0, _options.KeepLogs));
                }
                File.AppendAllText(log, line, new UTF8Encoding(false));
            }
        });
    }

    /// <summary>placements.jsonl becomes .1, .1 becomes .2, ...; the oldest beyond <paramref name="keep"/> goes.</summary>
    private static void Rotate(string log, int keep)
    {
        if (keep == 0)
        {
            File.Delete(log);
            return;
        }
        var oldest = log + "." + keep;
        if (File.Exists(oldest))
        {
            File.Delete(oldest);
        }
        for (var i = keep - 1; i >= 1; i--)
        {
            var from = log + "." + i;
            if (File.Exists(from))
            {
                File.Move(from, log + "." + (i + 1));
            }
        }
        File.Move(log, log + ".1");
    }

    /// <summary>The longest answer a time-stamp authority may send, in bytes. Python: <c>_MAX_TIMESTAMP_ANSWER</c>; TypeScript: <c>MAX_TIMESTAMP_ANSWER_BYTES</c>.</summary>
    internal const int MaxTimestampAnswer = 1024 * 1024;

    /// <summary>
    /// An answer's body, or null when it is longer than <paramref name="max"/>: a declared <c>Content-Length</c> over it is
    /// refused before a byte is read, otherwise the bytes are counted while reading and the reading stops at the limit.
    /// </summary>
    internal static async Task<byte[]?> ReadAnswerAsync(HttpContent content, int max, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } declared && declared > max)
        {
            return null;
        }
        using var stream = await content.ReadAsStreamAsync().ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, 0, chunk.Length, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + read > max)
            {
                return null;
            }
            bytes.Write(chunk, 0, read);
        }
        return bytes.ToArray();
    }

    /// <summary>
    /// An RFC 3161 token over the signature's bytes (as the engine's), base64 of the authority's whole answer; null when the
    /// authority does not answer, or answers with a token whose signature, certificate or nonce does not check out.
    /// </summary>
    private async Task<string?> TimestampAsync(string signature, Uri authority, CancellationToken cancellationToken)
    {
        var nonce = new byte[8];
        using (var random = RandomNumberGenerator.Create())
        {
            random.GetBytes(nonce);
        }
        nonce[0] = (byte)((nonce[0] & 0x7F) | 0x40); // positive, and never a leading zero
        byte[] hash;
        using (var sha = SHA256.Create())
        {
            hash = sha.ComputeHash(DeviceSigner.SignatureBytes(signature));
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.TimestampTimeout);
        try
        {
            using var content = new ByteArrayContent(Rfc3161.Request(hash, nonce));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
            using var request = new HttpRequestMessage(HttpMethod.Post, authority) { Content = content };
            using var response = await _http.Value.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content is null)
            {
                return null;
            }
            // A token is a few kilobytes: a longer answer is no token, and is never held whole.
            if (await ReadAnswerAsync(response.Content, MaxTimestampAnswer, timeout.Token).ConfigureAwait(false) is not { } answer)
            {
                return null;
            }
            return Rfc3161.Grants(answer, hash, nonce, _options.TimestampRoots) ? Convert.ToBase64String(answer) : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            return null; // offline or slow: the labelled clock, and the queue
        }
    }

    /// <summary>To the millisecond, so the record's time reads back as it was signed.</summary>
    private static DateTimeOffset Truncated(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);

    public void Dispose()
    {
        lock (_persons)
        {
            foreach (var own in _persons.Values)
            {
                own.Dispose();
            }
            _persons.Clear();
        }
        if (_http.IsValueCreated)
        {
            _http.Value.Dispose();
        }
        lock (_signerLock)
        {
            _signer?.Dispose(); // never the app's own (LocalProvenanceOptions.Signer)
        }
        _queueGate.Dispose();
    }
}

/// <summary>A record kept on the device with its token (sdk/51 F10, the local backup).</summary>
public sealed record KeptRecord
{
    /// <summary>The record, its signature and its token (null while it waits).</summary>
    public SignedRecord Signed { get; init; } = new();

    /// <summary><c>authority</c>: the token dates it; <c>device-clock</c>: the device's clock does, labelled as such.</summary>
    public string TimeSource { get; init; } = LocalProvenanceBackend.DeviceClockTime;

    /// <summary>Waiting for a token, because the authority could not be reached when it was signed.</summary>
    public bool Queued { get; init; }

    /// <summary>When a waiting record got its token: it then proves it existed no later than that.</summary>
    public DateTimeOffset? StampedLaterAt { get; init; }
}
