using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Fadenstack.Auth;
using Fadenstack.Storage;
using Microsoft.Extensions.Logging;

namespace Fadenstack.Logging;

/// <summary>How <see cref="FadenstackFileLoggerProvider"/> keeps its files.</summary>
public sealed class FadenstackFileLoggerOptions
{
    /// <summary>
    /// The folder, which must be <see cref="FadenstackPaths.LogRoot"/> or below it (anything else is refused: logs stay in the
    /// OS user's own folder). Default: <see cref="FadenstackPaths.Logs"/> without a user, i.e. the log root itself.
    /// </summary>
    public string? Folder { get; set; }

    /// <summary>A file is closed and numbered (<c>.1</c>, <c>.2</c>, ...) once it would pass this size. Default 5 MB.</summary>
    public long MaxFileBytes { get; set; } = 5L * 1024 * 1024;

    /// <summary>Files older than this are deleted. Default 14 days.</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(14);

    /// <summary>The oldest files are deleted while all of the app's files together are bigger than this. Default 50 MB.</summary>
    public long MaxTotalBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Entries waiting for the writer; more are dropped (and counted) instead of holding up the caller. Default 4096.</summary>
    public int QueueCapacity { get; set; } = 4096;
}

/// <summary>
/// Writes log entries to rolling files in the OS user's own log folder (<see cref="FadenstackPaths.LogRoot"/>):
/// <c>&lt;app&gt;-&lt;yyyyMMdd&gt;.log</c>, one line per entry (UTC time, level, category, event id, message, and for an
/// exception its type, message and stack trace). A file that would pass <see cref="FadenstackFileLoggerOptions.MaxFileBytes"/>
/// is numbered and a new one started; files older than <see cref="FadenstackFileLoggerOptions.MaxAge"/>, and the oldest ones
/// beyond <see cref="FadenstackFileLoggerOptions.MaxTotalBytes"/>, are deleted at start and whenever a file rolls. Only this
/// app's files are touched: add-ins and the desktop agent share the folder.
/// <para>
/// Logging never holds up or fails the caller: entries go to a bounded queue and one background writer; when the queue is
/// full an entry is dropped and counted (<see cref="Dropped"/>, and a line in the file). Dispose writes what is queued.
/// </para>
/// <para>
/// On macOS and Linux the files are created with mode 0600 and the folder is 0700 (checked, not only set). A file that cannot be made
/// owner-only is not written: its entries are dropped and counted, never thrown at the caller; a folder that stays wider than 0700
/// gets one warning entry (the files are owner-only anyway). On Windows the user profile's permissions apply.
/// </para>
/// <para>
/// The SDK's own entries carry no content: no prompts, answers, reasoning, attachments, tool arguments or results, tokens,
/// secrets, and not who the user is. What a host logs through the same <see cref="ILoggerFactory"/> is the host's
/// responsibility: this provider writes every entry it is given as it is.
/// </para>
/// </summary>
/// <example>
/// <code>
/// using var files = new FadenstackFileLoggerProvider("my-addin");
/// using var factory = LoggerFactory.Create(b => b.AddProvider(files));
/// </code>
/// </example>
public sealed class FadenstackFileLoggerProvider : ILoggerProvider
{
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly string _app;
    private readonly string _folder;
    private readonly long _maxFileBytes;
    private readonly TimeSpan _maxAge;
    private readonly long _maxTotalBytes;
    private readonly Regex _ownFiles;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ManualResetEventSlim? _gate;
    private readonly BlockingCollection<Entry> _queue;
    private readonly Thread _writer;
    private static readonly object RegistryGate = new();
    private static readonly List<FadenstackFileLoggerProvider> Registry = new();

    // Set on a thread while it logs the report of a removal (NotIntoFiles): these loggers skip it there.
    [ThreadStatic]
    private static bool _skipFiles;

    // Held by the writer for one entry at a time and by a removal of the app's files, so the two never overlap.
    private readonly object _fileGate = new();
    private long _generation;
    private readonly Action<string> _ownerOnly;
    private long _dropped;
    private long _reported;
    private long _refused;
    private long _refusedReported;
    private int _disposed;
    private FileStream? _file;
    private string? _path;
    private long _size;

    private readonly record struct Entry(DateTimeOffset At, string Line, long Generation);

    /// <param name="app">
    /// The app's name, in the file names (<c>&lt;app&gt;-20261028.log</c>); made safe as a file name with
    /// <see cref="FadenstackPaths.SafeName"/>.
    /// </param>
    /// <param name="options">Folder, size and age limits; the defaults if not given.</param>
    /// <exception cref="ArgumentException">The folder is not under <see cref="FadenstackPaths.LogRoot"/>.</exception>
    public FadenstackFileLoggerProvider(string app, FadenstackFileLoggerOptions? options = null)
        : this(app, options, null, null)
    {
    }

    /// <param name="app">The app's name.</param>
    /// <param name="options">Folder, size and age limits.</param>
    /// <param name="clock">The time, for tests.</param>
    /// <param name="writerGate">Holds the writer until set, for tests that fill the queue.</param>
    /// <param name="ownerOnly">The step that makes a file owner-only and checks it (tests simulate its failure); default <c>SecretProtection.RequireOwnerOnly</c>.</param>
    /// <param name="folderIsOwnerOnly">Whether the folder is owner-only (0700) after the chmod (tests simulate a wider one); default a check of its mode.</param>
    internal FadenstackFileLoggerProvider(string app, FadenstackFileLoggerOptions? options, Func<DateTimeOffset>? clock,
        ManualResetEventSlim? writerGate, Action<string>? ownerOnly = null, Func<string, bool>? folderIsOwnerOnly = null)
    {
        options ??= new FadenstackFileLoggerOptions();
        if (string.IsNullOrWhiteSpace(app))
        {
            throw new ArgumentException("An app name is required.", nameof(app));
        }
        _app = FadenstackPaths.SafeName(app);
        _folder = options.Folder is null ? FadenstackPaths.Logs(null) : FadenstackPaths.LogFolder(options.Folder);
        _maxFileBytes = Math.Max(1, options.MaxFileBytes);
        _maxAge = options.MaxAge;
        _maxTotalBytes = options.MaxTotalBytes;
        _ownFiles = new Regex($@"^{Regex.Escape(_app)}-\d{{8}}\.log(\.\d+)?$", RegexOptions.CultureInvariant);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _gate = writerGate;
        _ownerOnly = ownerOnly ?? SecretProtection.RequireOwnerOnly;
        _queue = new BlockingCollection<Entry>(Math.Max(1, options.QueueCapacity));
        DeleteOld();
        var folderOwnerOnly = folderIsOwnerOnly ?? FolderIsOwnerOnly;
        _writer = new Thread(Run) { IsBackground = true, Name = "Fadenstack file logger" };
        _writer.Start();
        if (!folderOwnerOnly(_folder))
        {
            var now = _clock();
            _queue.TryAdd(new Entry(now, $"{now.UtcDateTime:O} WRN Fadenstack.Logging 0 The log folder is open to other users (its mode is wider than 0700); the files are owner-only anyway", 0));
        }
        lock (RegistryGate)
        {
            Registry.Add(this);
        }
    }

    /// <summary>Whether the folder is owner-only (0700) after <see cref="FadenstackPaths"/> tightened it; always true on Windows, and where the mode cannot be read.</summary>
    private static bool FolderIsOwnerOnly(string folder)
    {
#if NET
        if (OperatingSystem.IsWindows())
        {
            return true;
        }
        try
        {
            return (File.GetUnixFileMode(folder) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return true; // no mode to read (a file system without Unix modes): nothing to say
        }
#else
        return true; // .NET Standard cannot read a mode without libc calls; the files are made 0600 all the same
#endif
    }

    /// <summary>How many entries were dropped because the queue was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped) + Interlocked.Read(ref _refused);

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }
        lock (RegistryGate)
        {
            Registry.Remove(this);
        }
        _queue.CompleteAdding();
        if (_writer.Join(TimeSpan.FromSeconds(5)))
        {
            _queue.Dispose();
        }
    }

    private void Enqueue(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        var at = _clock();
        var line = new StringBuilder()
            .Append(at.UtcDateTime.ToString("O")).Append(' ').Append(Abbreviation(level)).Append(' ').Append(category).Append(' ')
            .Append(eventId.Id).Append(' ').Append(OneLine(message));
        if (exception is not null)
        {
            line.Append(" | ").Append(exception.GetType().FullName).Append(": ").Append(OneLine(exception.Message))
                .Append(" | ").Append(OneLine(exception.StackTrace ?? ""));
        }
        try
        {
            if (!_queue.TryAdd(new Entry(at, line.ToString(), Interlocked.Read(ref _generation))))
            {
                Interlocked.Increment(ref _dropped);
            }
        }
        catch (InvalidOperationException)
        {
            // disposed: nothing to write to any more
        }
    }

    private static string OneLine(string text) => text.Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n");

    private static string Abbreviation(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "CRT",
    };

    private void Run()
    {
        while (true)
        {
            _gate?.Wait();
            if (!_queue.TryTake(out var entry, Timeout.Infinite))
            {
                break;
            }
            lock (_fileGate)
            {
                if (entry.Generation == Interlocked.Read(ref _generation))
                {
                    Write(entry);
                }
                NoteDropped();
            }
        }
        lock (_fileGate)
        {
            NoteDropped();
            CloseFile();
        }
    }

    /// <summary>A line in the file for the entries dropped since the last one.</summary>
    private void NoteDropped()
    {
        var dropped = Interlocked.Read(ref _dropped);
        if (dropped > _reported)
        {
            var now = _clock();
            Write(new Entry(now, $"{now.UtcDateTime:O} WRN Fadenstack.Logging 0 {dropped - _reported} entries were dropped: the queue was full", 0), note: true);
            _reported = dropped;
        }
        var refused = Interlocked.Read(ref _refused);
        if (refused > _refusedReported)
        {
            var now = _clock();
            var count = refused - _refusedReported;
            // Said once a file can be written; a note that is refused too is not counted again, and tried with the next entry.
            if (Write(new Entry(now, $"{now.UtcDateTime:O} WRN Fadenstack.Logging 0 {count} entries were dropped: the log file could not be made owner-only", 0), note: true))
            {
                _refusedReported = refused;
            }
        }
    }

    private bool Write(Entry entry, bool note = false)
    {
        try
        {
            var bytes = Utf8.GetBytes(entry.Line + Environment.NewLine);
            var path = Path.Combine(_folder, $"{_app}-{entry.At.UtcDateTime:yyyyMMdd}.log");
            if (_file is null || _path != path)
            {
                if (!Open(path))
                {
                    Refused(note);
                    return false;
                }
                DeleteOld();
            }
            else if (_size > 0 && _size + bytes.Length > _maxFileBytes)
            {
                if (!Roll())
                {
                    Refused(note);
                    return false;
                }
            }
            _file!.Write(bytes, 0, bytes.Length);
            _file.Flush();
            _size += bytes.Length;
            return true;
        }
        catch (Exception)
        {
            CloseFile(); // the next entry tries again; a log never fails its caller
            return false;
        }
    }

    /// <summary>An entry that could not be written because its file cannot be made owner-only: dropped and counted; the next one tries again.</summary>
    private void Refused(bool note)
    {
        if (!note)
        {
            Interlocked.Increment(ref _refused);
        }
    }

    /// <summary>
    /// Opens the file for appending, owner-only on macOS and Linux (created 0600; on .NET Standard created and then made 0600 before the first
    /// write); false, with nothing written and no file left that this call created, when it cannot be made so.
    /// </summary>
    private bool Open(string path)
    {
        CloseFile();
        var existed = File.Exists(path);
        FileStream stream;
#if NET
        if (!OperatingSystem.IsWindows())
        {
            stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = FileShare.ReadWrite | FileShare.Delete,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        }
        else
#endif
        {
            stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        }
        try
        {
            _ownerOnly(path); // also tightens a file an older SDK left with the umask's mode
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            stream.Dispose();
            if (!existed)
            {
                try
                {
                    File.Delete(path);
                }
                catch (Exception d) when (d is IOException or UnauthorizedAccessException)
                {
                    // an empty file stays
                }
            }
            return false;
        }
        _file = stream;
        _path = path;
        _size = _file.Length;
        return true;
    }

    /// <summary>Closes the file under the next free number (<c>.1</c> is the oldest) and starts a new one.</summary>
    private bool Roll()
    {
        var path = _path!;
        CloseFile();
        var last = new DirectoryInfo(_folder).EnumerateFiles(Path.GetFileName(path) + ".*")
            .Select(f => int.TryParse(f.Extension.TrimStart('.'), out var n) ? n : 0).DefaultIfEmpty(0).Max();
        File.Move(path, $"{path}.{last + 1}");
        if (!Open(path))
        {
            return false;
        }
        DeleteOld();
        return true;
    }

    private void CloseFile()
    {
        _file?.Dispose();
        _file = null;
        _path = null;
    }

    /// <summary>Deletes this app's files that are too old, then the oldest while they are too big together; never the open one.</summary>
    private void DeleteOld()
    {
        try
        {
            var cutoff = _clock().UtcDateTime - _maxAge;
            var files = new DirectoryInfo(_folder).EnumerateFiles().Where(f => _ownFiles.IsMatch(f.Name))
                .OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var file in files.Where(f => f.FullName != _path))
            {
                if (file.LastWriteTimeUtc < cutoff || total > _maxTotalBytes)
                {
                    total -= file.Length;
                    file.Delete();
                }
            }
        }
        catch (Exception)
        {
            // what stays is deleted next time
        }
    }

    /// <summary>
    /// Removes this app's files (<c>&lt;app&gt;-*.log</c> and the numbered parts) from its folder: what is queued is dropped (nothing
    /// of it is written afterwards), the open file is closed, and the next entry starts a new file.
    /// </summary>
    internal LogRemoval RemoveOwnFiles()
    {
        lock (_fileGate)
        {
            Interlocked.Increment(ref _generation);
            while (_queue.TryTake(out _))
            {
            }
            _reported = Dropped; // the entries dropped for a full queue before the removal are not reported after it
            CloseFile();
            try
            {
                return LogRemoval.Delete(new DirectoryInfo(_folder).EnumerateFiles().Where(f => _ownFiles.IsMatch(f.Name)).ToList());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return default; // the folder is gone, or cannot be read
            }
        }
    }

    /// <summary>Removes the files of every provider alive in this process (<see cref="RemoveOwnFiles"/>).</summary>
    internal static LogRemoval RemoveFilesOfRegisteredProviders()
    {
        FadenstackFileLoggerProvider[] providers;
        lock (RegistryGate)
        {
            providers = Registry.ToArray();
        }
        var result = default(LogRemoval);
        foreach (var provider in providers)
        {
            result += provider.RemoveOwnFiles();
        }
        return result;
    }

    /// <summary>
    /// Removes the files of every provider alive in this process, then every other file in <see cref="FadenstackPaths.LogRoot"/>
    /// and the folders below it (other apps' logs; the person's data too). A file another process holds open goes where the OS
    /// allows it and is counted as left otherwise.
    /// </summary>
    internal static LogRemoval RemoveEveryLogFile()
    {
        var result = RemoveFilesOfRegisteredProviders();
        try
        {
            var root = new DirectoryInfo(FadenstackPaths.LogRoot);
            if (root.Exists)
            {
                result += LogRemoval.DeleteTree(root);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // the folder cannot be read: what is in it stays
        }
        return result;
    }

    /// <summary>
    /// Runs <paramref name="report"/>, whose entries reach the app's other loggers but not these files: the report of a removal
    /// would otherwise start the file it just removed again at once. What is logged afterwards starts a new file, as before.
    /// </summary>
    internal static void NotIntoFiles(Action report)
    {
        var before = _skipFiles;
        _skipFiles = true;
        try
        {
            report();
        }
        finally
        {
            _skipFiles = before;
        }
    }

    /// <summary>
    /// The longest <see cref="FadenstackFileLoggerOptions.MaxAge"/> among the providers alive in this process, in whole days
    /// (at least 1); null when there is none: then nothing here says how long the logs stay.
    /// </summary>
    public static int? RetentionDays
    {
        get
        {
            lock (RegistryGate)
            {
                return Registry.Count == 0 ? null : Math.Max(1, (int)Math.Min(int.MaxValue, Registry.Max(p => p._maxAge).TotalDays));
            }
        }
    }

    private sealed class FileLogger : ILogger
    {
        private readonly FadenstackFileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FadenstackFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NoScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || _skipFiles)
            {
                return;
            }
            try
            {
                _provider.Enqueue(_category, logLevel, eventId, formatter(state, exception), exception);
            }
            catch (Exception)
            {
                // a log never fails its caller
            }
        }
    }

    private sealed class NoScope : IDisposable
    {
        internal static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}
