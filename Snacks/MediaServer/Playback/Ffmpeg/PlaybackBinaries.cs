namespace Snacks.MediaServer.Playback.Ffmpeg;

/// <summary>
///     The ffmpeg/ffprobe binaries playback uses: exactly the transcoder's (<c>FFMPEG_PATH</c> / <c>FFPROBE_PATH</c>, else
///     <c>ffmpeg</c>/<c>ffprobe</c> on the PATH — the resolution <c>TranscodingService</c>, <c>FfprobeService</c> and
///     <c>FfmpegCapabilityService</c> use). Never a hard-coded install location.
/// </summary>
public static class PlaybackBinaries
{
    /// <summary>
    ///     Stops a media tool process this module started (ffmpeg, ffprobe). An ffmpeg or ffprobe binary starts no children, so
    ///     only the process itself is killed: on macOS a tree kill enumerates every process of the machine and swallows an
    ///     exception for each one it cannot inspect (about 190–580 per kill). The whole tree is still killed
    ///     on Windows, and wherever the configured tool may start children of its own — a script (<c>#!</c>) such as a wrapper an
    ///     operator points <c>FFMPEG_PATH</c> at, or a path that cannot be read — so no real ffmpeg is ever left behind. The
    ///     transcoder's own kills are unchanged.
    /// </summary>
    /// <param name="process"> A process this module started. </param>
    public static void Kill(System.Diagnostics.Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        process.Kill(entireProcessTree: OperatingSystem.IsWindows() || MayStartChildren(process));
    }

    /// <summary> Per tool path: whether it may start children (a script, or unreadable). Bounded: tools are few. </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ToolStartsChildren = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether <paramref name="process"/>'s executable may start children of its own — a script (it runs the
    ///     real tool as its child), a path that is not fully qualified or cannot be read (unknown: assumed so). A native ffmpeg or
    ///     ffprobe binary does not.
    /// </summary>
    /// <param name="process"> A process this module started. </param>
    internal static bool MayStartChildren(System.Diagnostics.Process process)
    {
        string path;
        try { path = process.StartInfo.FileName; }
        catch (InvalidOperationException) { return true; }
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return true;
        if (ToolStartsChildren.Count > 64) ToolStartsChildren.Clear();
        return ToolStartsChildren.GetOrAdd(path, static tool =>
        {
            try
            {
                using var file = File.OpenRead(tool);
                Span<byte> head = stackalloc byte[2];
                return file.ReadAtLeast(head, 2, throwOnEndOfStream: false) < 2 || (head[0] == (byte)'#' && head[1] == (byte)'!');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        });
    }

    /// <summary> The ffmpeg executable. </summary>
    public static string FfmpegPath => Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "ffmpeg";

    /// <summary> The ffprobe executable. </summary>
    public static string FfprobePath => Environment.GetEnvironmentVariable("FFPROBE_PATH") ?? "ffprobe";

    /// <summary>
    ///     The registered <see cref="IPlaybackBinaries"/> — <see cref="FfmpegPath"/> and <see cref="FfprobePath"/>, read at every
    ///     use (a changed variable applies to the next process, never a cached path).
    /// </summary>
    public static IPlaybackBinaries Default { get; } = new TranscoderBinaries();

    /// <summary> <see cref="Default"/>: the transcoder's resolution. </summary>
    private sealed class TranscoderBinaries : IPlaybackBinaries
    {
        /// <inheritdoc/>
        public string Ffmpeg => FfmpegPath;

        /// <inheritdoc/>
        public string Ffprobe => FfprobePath;
    }

    /// <summary>
    ///     An input/output argument for an absolute local path: <c>file:</c>-prefixed so ffmpeg never interprets a name as
    ///     another protocol (<c>http:</c>, <c>concat:</c>, <c>pipe:</c> …) or an option.
    /// </summary>
    /// <param name="absolutePath"> An absolute path. </param>
    /// <exception cref="ArgumentException"> When the path is not absolute. </exception>
    public static string FileUrl(string absolutePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(absolutePath);
        if (!Path.IsPathFullyQualified(absolutePath)) throw new ArgumentException("Playback inputs must be absolute paths.", nameof(absolutePath));
        return "file:" + absolutePath;
    }

    /// <summary> How long the option-file question may take. </summary>
    private static readonly TimeSpan OptionFileProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary> Answers of <see cref="SupportsOptionFilesAsync"/> per executable and version (null: no answer). </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool?>>> OptionFileSupport = new(StringComparer.Ordinal);

    /// <summary>
    ///     Whether <paramref name="ffmpeg"/> reads an option's value from a file (<c>-/option file:…</c>,
    ///     FFmpeg 7.0 and later: the Docker image's 7.1 and the apps' 8.x do). Asked once per executable and version by running it
    ///     on one synthetic frame with <c>-/filter:v</c> read from a file (10 s bound); an ffmpeg that cannot be asked counts as
    ///     without, and is asked again next time. Never throws.
    /// </summary>
    /// <param name="ffmpeg"> The ffmpeg executable. </param>
    /// <param name="cancellationToken"> Stops this wait (a started probe keeps its own bound). </param>
    public static async Task<bool> SupportsOptionFilesAsync(string ffmpeg, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffmpeg);
        var key = ffmpeg;
        try
        {
            var file = new FileInfo(ffmpeg);
            if (file.Exists) key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* the name alone */ }
        var probe = OptionFileSupport.GetOrAdd(key, _ => new Lazy<Task<bool?>>(() => ProbeOptionFilesAsync(ffmpeg, OptionFileProbeTimeout)));
        var answer = await probe.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (answer is { } known) return known;
        OptionFileSupport.TryRemove(new KeyValuePair<string, Lazy<Task<bool?>>>(key, probe));
        return false;
    }

    /// <summary> Runs the option-file question: true/false when ffmpeg ran to its end, null when it timed out or could not start. </summary>
    private static async Task<bool?> ProbeOptionFilesAsync(string ffmpeg, TimeSpan timeout)
    {
        string? script = null;
        try
        {
            script = Path.Combine(Path.GetTempPath(), "snacks-optfile-" + Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(script, "null").ConfigureAwait(false);
            var run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = ffmpeg, RedirectStandardInput = false, Timeout = timeout,
                Arguments = ["-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "nullsrc=s=16x16:d=0.04", "-/filter:v", FileUrl(script), "-f", "null", "-"],
            }, CancellationToken.None).ConfigureAwait(false);
            return run.End == MediaProcessEnd.Exited ? run.ExitCode == 0 : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (script != null) try { File.Delete(script); } catch { /* the temp folder's own cleanup */ }
        }
    }
}

/// <summary>
///     A source a cluster node reads over HTTP: the master's
///     <c>GET /api/cluster/media-source/{token}</c>, a single-range capability URL. ffmpeg's <c>http</c> protocol seeks with a
///     new range request, so the chunk's seeks, read limit and frames are those of a <c>file:</c> run (the MKV 3/23 s and
///     MPEG-TS search rules are demuxer behaviour, not protocol behaviour). The URL is validated here: http or
///     https only, no user info, query or fragment — nothing but the token travels in it, and never the cluster secret.
/// </summary>
public sealed record PlaybackHttpInput
{
    /// <summary> Microseconds a single read or connect may block before ffmpeg gives up (<c>-rw_timeout</c>). </summary>
    public const long ReadTimeoutMicroseconds = 15_000_000;

    /// <summary>
    ///     Default size of each range request (<c>-request_size</c>, 256 KiB). An open-ended range that ffmpeg abandons on a seek
    ///     still costs the master what it already sent; bounded ranges cap that (measured on 3-segment chunks over the real
    ///     media-source endpoint: open-ended 3.2–3.7 MB of source egress for a Matroska chunk needing ≈ 1.1 MB, 4.6–5.8 MB for an
    ///     MPEG-TS chunk; 256 KiB requests with a 64 KiB initial size 1.51 MB and 2.15 MB; 1 MiB 1.62 MB and 4.5 MB; 4 MiB no
    ///     better than open-ended). Each request costs a round trip on the kept-alive connection: ≈ 100 MB/s on wired 1 GbE.
    /// </summary>
    public const long DefaultRequestSize = 256 * 1024;

    /// <summary> Default size of the requests made while ffmpeg probes and parses headers (<c>-initial_request_size</c>, 64 KiB). </summary>
    public const long DefaultInitialRequestSize = 64 * 1024;

    /// <summary> Creates the input. </summary>
    /// <param name="url"> An absolute http(s) URL without user info, query or fragment. </param>
    /// <param name="requestSize"> Bytes per range request (≥ 16 KiB; default <see cref="DefaultRequestSize"/>). </param>
    /// <param name="initialRequestSize"> Bytes per request while probing (≥ 4 KiB; default <see cref="DefaultInitialRequestSize"/>). </param>
    /// <param name="caFile">
    ///     The CA bundle ffmpeg verifies an https master's certificate against (<c>-ca_file</c>; see
    ///     <see cref="SystemCaBundle"/>). Ignored for http.
    /// </param>
    /// <param name="boundedRequests">
    ///     Whether the ffmpeg that reads it has the bounded-range options (<see cref="SupportsBoundedRequestsAsync"/>).
    ///     Without them the sizes are not passed and ffmpeg reads with open-ended ranges.
    /// </param>
    /// <exception cref="ArgumentException"> The URL is not such a URL. </exception>
    public PlaybackHttpInput(Uri url, long requestSize = DefaultRequestSize, long initialRequestSize = DefaultInitialRequestSize, string? caFile = null,
                             bool boundedRequests = true)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps) || url.Host.Length == 0
            || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
            throw new ArgumentException("A playback HTTP input is an absolute http(s) URL without user info, query or fragment.", nameof(url));
        ArgumentOutOfRangeException.ThrowIfLessThan(requestSize, 16 * 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(initialRequestSize, 4 * 1024);
        if (caFile != null && !Path.IsPathFullyQualified(caFile)) throw new ArgumentException("A CA bundle must be an absolute path.", nameof(caFile));
        Url                = url;
        RequestSize        = requestSize;
        InitialRequestSize = initialRequestSize;
        CaFile             = caFile;
        BoundedRequests    = boundedRequests;
    }

    /// <summary>
    ///     Whether <see cref="Options"/> bound each range request (<c>-request_size</c> / <c>-initial_request_size</c>). False for
    ///     an ffmpeg without those options: it reads with open-ended ranges — the same bytes, more source egress after a seek.
    /// </summary>
    public bool BoundedRequests { get; }

    /// <summary> The CA bundle ffmpeg verifies an https master against, or null. </summary>
    public string? CaFile { get; }

    /// <summary> CA bundles of the common platforms, in lookup order (macOS and Alpine, Debian/Ubuntu, RHEL/Fedora, SUSE). </summary>
    public static IReadOnlyList<string> KnownCaBundles { get; } =
        ["/etc/ssl/cert.pem", "/etc/ssl/certs/ca-certificates.crt", "/etc/pki/tls/certs/ca-bundle.crt", "/etc/ssl/ca-bundle.pem"];

    /// <summary>
    ///     The platform's CA bundle for ffmpeg's TLS verification — <c>SSL_CERT_FILE</c> when it names an existing
    ///     file, else the first existing <see cref="KnownCaBundles"/> entry; null when there is none (Windows without
    ///     <c>SSL_CERT_FILE</c>). Needed because the bundled ffmpeg's OpenSSL looks for its CAs under the directory it was built
    ///     with (<c>/opt/homebrew/etc/openssl@4</c> for the macOS build), which a user's machine does not have.
    /// </summary>
    /// <param name="environment"> Reads an environment variable (default: the process environment). </param>
    /// <param name="exists"> Whether a file exists (default: <see cref="File.Exists"/>). </param>
    public static string? SystemCaBundle(Func<string, string?>? environment = null, Func<string, bool>? exists = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        exists ??= File.Exists;
        var configured = environment("SSL_CERT_FILE");
        if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured) && exists(configured)) return configured;
        foreach (var candidate in KnownCaBundles)
            if (exists(candidate)) return candidate;
        return null;
    }

    /// <summary> Bytes per range request. </summary>
    public long RequestSize { get; }

    /// <summary> Bytes per range request while probing. </summary>
    public long InitialRequestSize { get; }

    /// <summary> The URL. </summary>
    public Uri Url { get; }

    /// <summary> Whether the URL is https (the whitelist then names <c>https,tls,tcp</c>). </summary>
    public bool Https => Url.Scheme == Uri.UriSchemeHttps;

    /// <summary> The <c>-i</c> argument. </summary>
    public string Argument => Url.AbsoluteUri;

    /// <summary>
    ///     Input options placed right before <c>-i</c>: the protocols the URL needs and nothing else (a container
    ///     can never make ffmpeg open a <c>file:</c> or another URL), a seekable resource read over a persistent connection — with
    ///     bounded range requests where the build has them (<see cref="BoundedRequests"/>) —, reconnects on network errors, a
    ///     bounded read wait and no ICY metadata request. Also (ffmpeg's defaults measured on 8.1): the master's certificate is
    ///     verified on https
    ///     (<c>-tls_verify 1</c>; ffmpeg does not by default), redirects are never followed (<c>-max_redirects 0</c>; ffmpeg
    ///     follows 8) and no proxy is used whatever the environment says (<c>-http_proxy ""</c>; ffmpeg honours
    ///     <c>http_proxy</c>) — the same rules as the node's own pre-flight <c>HEAD</c>, so the run reads exactly what was checked,
    ///     and the token never reaches another host. The certificate is checked against <see cref="CaFile"/> (<c>-ca_file</c>, the
    ///     platform's bundle) when one is given.
    /// </summary>
    public IReadOnlyList<(string Name, string Value)> Options => Https
        ? CaFile is { } ca ? [("-tls_verify", "1"), ("-ca_file", ca), .. Common] : [("-tls_verify", "1"), .. Common]
        : Common;

    private IReadOnlyList<(string Name, string Value)> Common
    {
        get
        {
            var options = new List<(string Name, string Value)>
            {
                ("-protocol_whitelist", Https ? "https,tls,tcp" : "http,tcp"),
                ("-max_redirects", "0"),
                ("-http_proxy", ""),
                ("-seekable", "1"),
                ("-multiple_requests", "1"),
                ("-reconnect", "1"),
                ("-reconnect_on_network_error", "1"),
                ("-reconnect_delay_max", "2"),
                ("-rw_timeout", ReadTimeoutMicroseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("-icy", "0"),
            };
            if (BoundedRequests)
            {
                options.Add(("-request_size", RequestSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                options.Add(("-initial_request_size", InitialRequestSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }
            return options;
        }
    }

    /******************************************************************
     *  Build support
     ******************************************************************/

    /// <summary> Answers of <see cref="SupportsBoundedRequestsAsync(string, CancellationToken)"/> per executable and version (null: no answer). </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<bool?>>> BoundedSupport = new(StringComparer.Ordinal);

    /// <summary> How long the <c>-h protocol=http</c> question may take. </summary>
    private static readonly TimeSpan BoundedProbeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     Whether <paramref name="ffmpeg"/>'s <c>http</c> protocol has the bounded-range options (<c>-request_size</c>
    ///     and <c>-initial_request_size</c>, FFmpeg 8.0 and later). The Docker image's jellyfin-ffmpeg 7.1 has neither and refuses
    ///     the whole command line over one of them ("Unrecognized option 'request_size'"), so every HTTP-source chunk of a node
    ///     running it would fail. Read once per executable and version of it (<c>-h protocol=http</c>, 10 s) and never throws: an
    ///     ffmpeg that cannot be asked counts as without them. Only an answer read to its end is kept — a question
    ///     that timed out (an antivirus scanning a new <c>ffmpeg.exe</c> on its first run), could not start or could not be read
    ///     answers "without" for this chunk and is asked again by the next, instead of costing open-ended reads until a restart.
    /// </summary>
    /// <param name="ffmpeg"> The ffmpeg executable (<see cref="PlaybackBinaries.FfmpegPath"/>). </param>
    /// <param name="cancellationToken"> Stops this wait (a started probe keeps its own 10 s bound). </param>
    public static Task<bool> SupportsBoundedRequestsAsync(string ffmpeg, CancellationToken cancellationToken = default)
        => SupportsBoundedRequestsAsync(ffmpeg, BoundedProbeTimeout, cancellationToken);

    /// <summary> <see cref="SupportsBoundedRequestsAsync(string, CancellationToken)"/> with the question's own time bound (tests). </summary>
    /// <param name="ffmpeg"> The ffmpeg executable. </param>
    /// <param name="timeout"> How long the question may take (when this call starts it). </param>
    /// <param name="cancellationToken"> Stops this wait. </param>
    internal static async Task<bool> SupportsBoundedRequestsAsync(string ffmpeg, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(ffmpeg);
        var key = ffmpeg;
        try
        {
            // A replaced binary (an upgrade in place) is asked again.
            var file = new FileInfo(ffmpeg);
            if (file.Exists) key = $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* the name alone */ }
        var probe = BoundedSupport.GetOrAdd(key, _ => new Lazy<Task<bool?>>(() => ProbeBoundedAsync(ffmpeg, timeout)));
        var answer = await probe.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (answer is { } known) return known;
        // No answer: not kept (only this entry, never one a later question put there).
        BoundedSupport.TryRemove(new KeyValuePair<string, Lazy<Task<bool?>>>(key, probe));
        return false;
    }

    /// <summary> Parses <c>ffmpeg -h protocol=http</c>: both bounded-range options are listed. </summary>
    /// <param name="help"> Its output. </param>
    internal static bool ListsBoundedRequests(string? help)
        => !string.IsNullOrEmpty(help)
           && System.Text.RegularExpressions.Regex.IsMatch(help, @"^\s*-request_size\s", System.Text.RegularExpressions.RegexOptions.Multiline)
           && System.Text.RegularExpressions.Regex.IsMatch(help, @"^\s*-initial_request_size\s", System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary> Asks <paramref name="ffmpeg"/>: its answer when the help was read to its end, null when it timed out, could not start or be read. </summary>
    private static async Task<bool?> ProbeBoundedAsync(string ffmpeg, TimeSpan timeout)
    {
        try
        {
            // One MediaProcess run; stderr is kept whole (1 Mi characters).
            var output = new CapturedOutput();
            var run = await MediaProcess.RunAsync(new ProcessSpec
            {
                FileName = ffmpeg, Arguments = ["-hide_banner", "-h", "protocol=http"], RedirectStandardInput = false,
                Timeout = timeout, StandardErrorLimit = 1 << 20, ReadOutput = output.ReadAsync,
            }, CancellationToken.None).ConfigureAwait(false);
            return run.End == MediaProcessEnd.Exited ? ListsBoundedRequests(output.Text + "\n" + run.StandardError) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
