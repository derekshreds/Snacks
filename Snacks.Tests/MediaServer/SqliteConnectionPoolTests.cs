using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog.Events;
using Snacks.MediaServer;
using Snacks.MediaServer.Data;
using Snacks.MediaServer.Playback.Extras;
using Snacks.Tests.MediaServer.Accounts;
using Snacks.Tests.MediaServer.Browse;
using Snacks.Tests.MediaServer.Events;
using Xunit;
using Xunit.Abstractions;

namespace Snacks.Tests.MediaServer;

/// <summary>
///     Microsoft.Data.Sqlite's connection pool must never hand one native SQLite handle to two
///     live connections, and must never close the handle of a live connection. In 10.0.10 the connection's activation set it active before
///     it set its owner, outside the pool's lock, so an opener that found the pool empty at an even count reclaimed the half-activated
///     connection as "leaked" and two live connections shared one handle (a transaction of one became the other's; the media server's
///     per-connection pragmas then failed with "Safety level may not be changed inside a transaction"). 10.0.13 reorders that activation.
///     Both databases use the pool: snacks.db (<c>Program.cs</c>, <c>Data Source=…</c>) and mediaserver.db
///     (<c>MediaServerPaths.ConnectionString</c>, the builder form) — every burst alternates the two connection-string forms.
///     <para>Plain Microsoft.Data.Sqlite: no EF, no host. Each arm has a FIXED burst budget and a wall-time cap that is a HANG GUARD, not a
///     power claim: an arm that reaches its cap below its floor (half its budget) FAILS (starvation or a hang); one that reaches it at or
///     above the floor passes, its achieved count written to the output (a slow machine is never a failure, and never a silent early exit).
///     Per burst, while every connection is held: (i) no two live connections share a handle; (ii) every live connection is open, its handle
///     neither closed nor invalid, and <c>SELECT 1</c> succeeds on it.</para>
///     <list type="bullet">
///         <item>REUSE (N = 2, 50,000 bursts; N = 6, 10,000 bursts): a fresh pool pre-warmed SEQUENTIALLY to N idle connections (asserted:
///               Count N, warm stack N, cold stack 0), then N + 1 openers released together. On 10.0.10 this harness measured 2e-4 to
///               1.8e-2 failing bursts per burst at N = 2 on macOS (the lowest under load; a second, independent harness measured 1.35e-2), so N = 2 is the
///               sentinel: at the lowest measured rate a 10.0.10 run passes with P = (1 − 2e-4)^25,000 ≈ 0.7 % at its floor (25,000) and
///               ≈ 4.5e-5 at its full budget (at a budget of 5,000 that P would be 0.37). N = 6 is coverage: it passed one
///               of three runs on 10.0.10.</item>
///         <item>GROWTH (K = 3, 40,000 bursts; K = 6, 20,000 bursts): a fresh, empty pool and K openers released together, so the even,
///               fully checked-out state arises inside the burst. Its 10.0.10 rate is low: this harness measured 2 in 560,000 bursts at
///               K = 3 (3.6e-6) and 78 in 275,000 at K = 6 (2.8e-4, clustered), so in this suite-sized budget its power on 10.0.10 is about
///               13 % at K = 3 and near 100 % at K = 6 only if hits were independent (they cluster, so less): it is coverage here; growth
///               detection was shown by a separate long run. An upstream report describes a growth-path variant on a later 10.0.x, so this
///               arm must stay green.</item>
///         <item>CLEAR (2,000 bursts of the REUSE N = 2 shape, 2,000 of the GROWTH K = 3 shape): one more thread clears the pool at a
///               jittered point (0–50 µs) while the openers open — the path the media server's disable takes. Expected 0 on 10.0.13.</item>
///     </list>
///     <para>Linux rates are unmeasured; the fails-before was shown on macOS. Pool internals are read by reflection only to assert the idle
///     precondition and to keep the factory's list of released pools short (its periodic prune walks that list); every lookup is asserted, so
///     a changed internal fails loudly instead of weakening the test.</para>
/// </summary>
[Collection(SqlitePoolCollection.Name)]
public sealed class SqliteConnectionPoolTests
{
    // Budgets (pre-registered; never loosened). The caps are hang guards; the floor is half of each budget.
    internal const int ReuseN2Bursts  = 50_000;   // P(pass on 10.0.10) <= 1 % at the floor at the lowest measured rate
    internal const int ReuseN6Bursts  = 10_000;
    internal const int GrowthK3Bursts = 40_000;
    internal const int GrowthK6Bursts = 20_000;
    internal const int ClearBursts    = 2_000;
    internal const int FloorPercent   = 50;
    internal static readonly TimeSpan ReuseN2Cap  = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan ReuseN6Cap  = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan GrowthK3Cap = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan GrowthK6Cap = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan ClearCap    = TimeSpan.FromSeconds(120);

    private readonly ITestOutputHelper _out;

    public SqliteConnectionPoolTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Reusing_a_pool_of_two_idle_connections_never_shares_or_closes_a_live_handle()
        => Run(new Arm("REUSE-N2", Openers: 3, Idle: 2, ReuseN2Bursts, ReuseN2Cap, Clear: false));

    [Fact]
    public void Reusing_a_pool_of_six_idle_connections_never_shares_or_closes_a_live_handle()
        => Run(new Arm("REUSE-N6", Openers: 7, Idle: 6, ReuseN6Bursts, ReuseN6Cap, Clear: false));

    [Fact]
    public void Three_openers_growing_an_empty_pool_never_share_or_close_a_live_handle()
        => Run(new Arm("GROWTH-K3", Openers: 3, Idle: 0, GrowthK3Bursts, GrowthK3Cap, Clear: false));

    [Fact]
    public void Six_openers_growing_an_empty_pool_never_share_or_close_a_live_handle()
        => Run(new Arm("GROWTH-K6", Openers: 6, Idle: 0, GrowthK6Bursts, GrowthK6Cap, Clear: false));

    [Fact]
    public void Clearing_the_pool_during_opens_never_shares_or_closes_a_live_handle()
    {
        Run(new Arm("CLEAR-N2", Openers: 3, Idle: 2, ClearBursts, ClearCap, Clear: true));
        Run(new Arm("CLEAR-K3", Openers: 3, Idle: 0, ClearBursts, ClearCap, Clear: true));
    }

    internal sealed record Arm(string Name, int Openers, int Idle, int Bursts, TimeSpan Cap, bool Clear)
    {
        /// <summary> The fewest bursts a run may achieve before its hang guard: below it the arm was starved or hung. </summary>
        public long Floor => (long)Bursts * FloorPercent / 100;
    }

    private void Run(Arm arm)
    {
        var asm = typeof(SqliteConnection).Assembly;
        var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var dir = Directory.CreateTempSubdirectory("snacks-pool-").FullName;
        var file = Path.Combine(dir, "pool.db");
        var forms = new[] { $"Data Source={file}", new SqliteConnectionStringBuilder { DataSource = file }.ToString() };
        try
        {
            using (var create = new SqliteConnection(forms[0]))
            {
                create.Open();
                using var command = create.CreateCommand();
                command.CommandText = "CREATE TABLE IF NOT EXISTS t(x INTEGER);";
                command.ExecuteNonQuery();
            }
            var result = Bursts(arm, forms);
            _out.WriteLine($"ARM {arm.Name} provider={version} formsEqual={forms[0] == forms[1]} bursts={result.Bursts}/{arm.Bursts} floor={arm.Floor} "
                           + $"achievedPct={result.Bursts * 100.0 / arm.Bursts:F1} failingBursts={result.FailingBursts} "
                           + $"shared={result.Shared} closed={result.Closed} statementFailed={result.StatementFailed} openErrors={result.OpenErrors} "
                           + $"idlePreconditionFails={result.IdleBad} capped={result.Capped} capSecs={arm.Cap.TotalSeconds:F0} secs={result.Seconds:F1}");
            foreach (var line in result.Samples) _out.WriteLine($"ARM {arm.Name} {line}");

            result.IdleBad.Should().Be(0, $"{arm.Name}: every burst must start from a pool of {arm.Idle} IDLE connections (Count {arm.Idle}, warm {arm.Idle}, cold 0)");
            result.FailingBursts.Should().Be(0,
                $"{arm.Name} (Microsoft.Data.Sqlite {version}): no two live connections may share a native handle and every live connection's handle must stay open; "
                + $"{result.Shared} shared, {result.Closed} closed, {result.StatementFailed} failed statements, {result.OpenErrors} open errors in {result.Bursts} bursts: "
                + string.Join(" | ", result.Samples));
            result.Bursts.Should().BeGreaterThanOrEqualTo(arm.Floor,
                $"{arm.Name}: only {result.Bursts} of {arm.Bursts} bursts ran before the {arm.Cap.TotalSeconds:F0} s hang guard (capped={result.Capped}); "
                + $"below the floor of {arm.Floor} ({FloorPercent} % of the budget) the arm was starved or hung");
        }
        finally
        {
            foreach (var cs in forms) ClearPool(cs);
            PurgeReleased();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class Result
    {
        public long Bursts, FailingBursts, Shared, Closed, StatementFailed, OpenErrors, IdleBad;
        public bool Capped;
        public double Seconds;
        public readonly List<string> Samples = new();
    }

    private static Result Bursts(Arm arm, string[] forms)
    {
        var r = new Result();
        var k = arm.Openers;
        var conns = new SqliteConnection?[k];
        var statementOk = new bool[k];
        var openError = new string?[k];
        var stop = false;
        var current = forms[0];
        var sw = Stopwatch.StartNew();

        void Sample(string text) { lock (r.Samples) if (r.Samples.Count < 10) r.Samples.Add(text); }

        void Fresh()
        {
            ClearPool(current);
            if (arm.Idle == 0) return;
            var warm = new SqliteConnection[arm.Idle];
            for (var i = 0; i < arm.Idle; i++) { warm[i] = new SqliteConnection(current); warm[i].Open(); }
            for (var i = 0; i < arm.Idle; i++) { warm[i].Close(); warm[i].Dispose(); }
            using var probe = new SqliteConnection(current);
            var (count, warmCount, cold) = PoolState(probe);
            if (count != arm.Idle || warmCount != arm.Idle || cold != 0)
            {
                r.IdleBad++;
                Sample($"burst {r.Bursts}: idle precondition count={count} warm={warmCount} cold={cold}");
            }
        }

        void Check()
        {
            var v = Inspect(conns, statementOk, openError);
            r.Shared += v.Shared; r.Closed += v.Closed; r.StatementFailed += v.StatementFailed; r.OpenErrors += v.OpenErrors;
            foreach (var message in v.Messages) Sample($"burst {r.Bursts}: {message}");
            if (v.Failed) r.FailingBursts++;
        }

        Fresh();
        var participants = k + (arm.Clear ? 1 : 0);
        using var barrier = new Barrier(participants, b =>
        {
            try
            {
                switch (b.CurrentPhaseNumber % 4)
                {
                    case 2:   // every connection opened and its statement run; all still held
                        Check();
                        break;
                    case 3:   // every connection closed: the next burst on a fresh pool, the other connection-string form
                        r.Bursts++;
                        if (r.Bursts % 1000 == 0) PurgeReleased();
                        if (r.Bursts >= arm.Bursts) { stop = true; break; }
                        if (sw.Elapsed > arm.Cap) { r.Capped = true; stop = true; break; }
                        current = forms[(int)(r.Bursts % 2)];
                        Fresh();
                        break;
                }
            }
            catch (Exception ex)
            {
                Sample($"burst {r.Bursts}: harness error {ex.GetType().Name}: {ex.Message}");
                r.FailingBursts++;
                stop = true;
            }
        });

        var threads = new List<Thread>();
        for (var t = 0; t < k; t++)
        {
            var i = t;
            threads.Add(new Thread(() =>
            {
                while (true)
                {
                    barrier.SignalAndWait();                                   // go
                    if (Volatile.Read(ref stop)) { barrier.RemoveParticipant(); return; }
                    var c = new SqliteConnection(current);
                    conns[i] = c; statementOk[i] = false; openError[i] = null;
                    try { c.Open(); }
                    catch (Exception ex) { openError[i] = $"{ex.GetType().Name}: {ex.Message}"; }
                    barrier.SignalAndWait();                                   // all opened
                    if (openError[i] == null)
                    {
                        try
                        {
                            using var command = c.CreateCommand();
                            command.CommandText = "SELECT 1;";
                            statementOk[i] = Convert.ToInt64(command.ExecuteScalar()) == 1;
                        }
                        catch (Exception) { statementOk[i] = false; }
                    }
                    barrier.SignalAndWait();                                   // checked (post-phase), all held
                    try { c.Close(); } catch (Exception) { /* a shared handle can fail its close: already counted */ }
                    c.Dispose();
                    conns[i] = null;
                    barrier.SignalAndWait();                                   // all closed: fresh pool
                }
            }) { IsBackground = true, Name = $"pool-opener-{i}" });
        }
        if (arm.Clear)
        {
            threads.Add(new Thread(() =>
            {
                var random = new Random(7);
                while (true)
                {
                    barrier.SignalAndWait();                                   // go
                    if (Volatile.Read(ref stop)) { barrier.RemoveParticipant(); return; }
                    var spinUntil = Stopwatch.GetTimestamp() + random.Next(0, 51) * Stopwatch.Frequency / 1_000_000;
                    while (Stopwatch.GetTimestamp() < spinUntil) Thread.SpinWait(10);
                    ClearPool(current);
                    barrier.SignalAndWait();                                   // all opened
                    barrier.SignalAndWait();                                   // checked
                    barrier.SignalAndWait();                                   // all closed
                }
            }) { IsBackground = true, Name = "pool-clearer" });
        }
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        r.Seconds = sw.Elapsed.TotalSeconds;
        return r;
    }

    /// <summary> What (i) and (ii) found on one burst's held connections. </summary>
    internal sealed record Verdict(int Shared, int Closed, int StatementFailed, int OpenErrors, List<string> Messages)
    {
        public bool Failed => Shared + Closed + StatementFailed + OpenErrors > 0;
    }

    /// <summary>
    ///     The burst's detector, while every connection is held: (ii) each connection open, its handle neither closed nor invalid, its
    ///     statement run; (i) no two connections on one native handle. Internal so a planted control can feed it a planted pair.
    /// </summary>
    internal static Verdict Inspect(SqliteConnection?[] conns, bool[] statementOk, string?[] openError)
    {
        int shared = 0, closed = 0, statementFailed = 0, openErrors = 0;
        var messages = new List<string>();
        for (var i = 0; i < conns.Length; i++)
        {
            var c = conns[i];
            if (openError[i] != null) { openErrors++; messages.Add($"open {i} failed: {openError[i]}"); continue; }
            if (c == null || c.State != ConnectionState.Open || c.Handle is null || c.Handle.IsClosed || c.Handle.IsInvalid)
            {
                closed++;
                messages.Add($"connection {i} not open (state={c?.State}, handle closed={c?.Handle?.IsClosed}, invalid={c?.Handle?.IsInvalid})");
                continue;
            }
            if (!statementOk[i]) { statementFailed++; messages.Add($"SELECT 1 failed on connection {i}"); }
        }
        for (var i = 0; i < conns.Length; i++)
            for (var j = i + 1; j < conns.Length; j++)
            {
                var a = conns[i]?.Handle;
                var b = conns[j]?.Handle;
                if (a == null || b == null || a.IsInvalid || b.IsInvalid) continue;
                if (ReferenceEquals(a, b) || a.DangerousGetHandle() == b.DangerousGetHandle())
                {
                    shared++;
                    messages.Add($"connections {i} and {j} share one native handle");
                }
            }
        return new Verdict(shared, closed, statementFailed, openErrors, messages);
    }

    private static void ClearPool(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }

    /******************************************************************
     *  Pool internals (reflection; every lookup asserted)
     ******************************************************************/

    private static readonly PropertyInfo PoolGroupProperty = Required(typeof(SqliteConnection).GetProperty("PoolGroup", BindingFlags.NonPublic | BindingFlags.Instance), "SqliteConnection.PoolGroup");

    private static (int Count, int Warm, int Cold) PoolState(SqliteConnection connection)
    {
        var group = Required(PoolGroupProperty.GetValue(connection), "the connection's pool group");
        var pool = Required(group.GetType().GetField("_pool", BindingFlags.NonPublic | BindingFlags.Instance), "SqliteConnectionPoolGroup._pool").GetValue(group);
        if (pool == null) return (-1, -1, -1);
        var type = pool.GetType();
        var count = (int)Required(type.GetProperty("Count"), "SqliteConnectionPool.Count").GetValue(pool)!;
        var warm = (System.Collections.ICollection)Required(Required(type.GetField("_warmPool", BindingFlags.NonPublic | BindingFlags.Instance), "SqliteConnectionPool._warmPool").GetValue(pool), "the warm stack");
        var cold = (System.Collections.ICollection)Required(Required(type.GetField("_coldPool", BindingFlags.NonPublic | BindingFlags.Instance), "SqliteConnectionPool._coldPool").GetValue(pool), "the cold stack");
        return (count, warm.Count, cold.Count);
    }

    // Every ClearPool leaves the cleared pool on the factory's release list; the factory's periodic prune walks that list with List.Remove
    // (quadratic) holding its lock, which stalled a long run. Remove, under that same lock, only released pools that are already empty
    // (what the prune itself removes).
    private static readonly System.Collections.IList ReleasedPools = (System.Collections.IList)Required(
        Required(Required(typeof(SqliteConnection).Assembly.GetType("Microsoft.Data.Sqlite.SqliteConnectionFactory"), "SqliteConnectionFactory")
                 .GetField("_poolsToRelease", BindingFlags.NonPublic | BindingFlags.Instance), "SqliteConnectionFactory._poolsToRelease")
            .GetValue(Required(Required(typeof(SqliteConnection).Assembly.GetType("Microsoft.Data.Sqlite.SqliteConnectionFactory"), "SqliteConnectionFactory")
                                   .GetField("Instance", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static), "SqliteConnectionFactory.Instance")
                                   .GetValue(null)), "the factory's release list");

    private static void PurgeReleased()
    {
        lock (ReleasedPools)
            for (var i = ReleasedPools.Count - 1; i >= 0; i--)
            {
                var pool = ReleasedPools[i]!;
                if ((int)Required(pool.GetType().GetProperty("Count"), "SqliteConnectionPool.Count").GetValue(pool)! == 0) ReleasedPools.RemoveAt(i);
            }
    }

    private static T Required<T>(T? value, string what) where T : class
        => value ?? throw new InvalidOperationException($"Microsoft.Data.Sqlite internals changed: {what} not found; re-derive this test's pool reflection");

    internal const int HostColdStarts = 100;

    internal const int HostFloor = HostColdStarts / 2;

    internal static readonly TimeSpan HostCap = TimeSpan.FromSeconds(90);

    /// <summary>
    ///     The production composition (the module on a real Kestrel host, as <see cref="AccountsHarness"/> builds it) started
    ///     <see cref="HostColdStarts"/> times on a fresh work directory and database (the first enable migrates it and starts every worker), each
    ///     followed by an off → on toggle — the regression must cover both the cold start and the enable toggle — with a cross-thread overlap
    ///     detector: an interceptor recording which live connection holds each native SQLite handle, on which thread. It must see 0 overlaps
    ///     (two live connections on one handle), 0 failed starts or toggles, the background media-job service running after each, and no
    ///     worker failure. <see cref="HostCap"/> is a HANG GUARD, not a power claim: a run that reaches it below
    ///     <see cref="HostFloor"/> cold starts and <see cref="HostFloor"/> toggles FAILS (starvation or a hang); one that reaches it at or above
    ///     the floor passes, its achieved counts written to the output.
    ///     <para>Its power on 10.0.10 was about 1 failing start per 4,700 starts, so ~4 % here: it is coverage of the product path, not the
    ///     fails-before (that is the REUSE arm above). The class runs alone (<see cref="SqlitePoolCollection"/>), so no other test's
    ///     process-wide <c>ClearAllPools</c> runs during its starts.</para>
    /// </summary>
    [Fact]
    public async Task Cold_starts_and_off_on_toggles_never_put_two_live_connections_on_one_handle()
    {
        var detector = new HandleOverlapDetector();
        var failures = new List<string>();
        int starts = 0, toggles = 0, workerChecks = 0;
        var capped = false;
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < HostColdStarts; i++)
        {
            if (sw.Elapsed > HostCap) { capped = true; break; }
            AccountsHarness? host = null;
            try
            {
                host = await AccountsHarness.StartAsync(services: collection =>
                    collection.ConfigureDbContext<MediaServerDbContext>(options => options.AddInterceptors(detector)));
                starts++;
                await WorkerRunningAsync(host);
                workerChecks++;

                await host.SetEnabledAsync(false);
                await host.SetEnabledAsync(true);
                toggles++;
                await WorkerRunningAsync(host);
                workerChecks++;

                foreach (var worker in host.Services.GetServices<IHostedService>().OfType<MediaServerBackgroundService>())
                    if (worker.LastFailure is { } failed && failures.Count < 20)
                        failures.Add($"start {i}: {worker.GetType().Name} failed: {failed.GetType().Name}: {failed.Message}");
            }
            catch (Exception ex)
            {
                if (failures.Count < 20) failures.Add($"start {i}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (host != null) await host.DisposeAsync();
                detector.Forget();
            }
        }
        var seconds = sw.Elapsed.TotalSeconds;
        _out.WriteLine($"HOST cold starts={starts}/{HostColdStarts} toggles={toggles} floor={HostFloor} workerChecks={workerChecks} opens={detector.Opens} overlaps={detector.Overlaps} staleNotLive={detector.Stale} "
                       + $"failures={failures.Count} capped={capped} capSecs={HostCap.TotalSeconds:F0} secs={seconds:F1} startsPerSec={(starts + toggles) / Math.Max(seconds, 0.001):F1}");
        foreach (var sample in detector.Samples) _out.WriteLine("HOST " + sample);
        foreach (var failure in failures) _out.WriteLine("HOST " + failure);

        detector.Overlaps.Should().Be(0, "no two live connections may hold one native handle: " + string.Join(" | ", detector.Samples));
        failures.Should().BeEmpty("every start and toggle succeeds and no worker fails");
        var guard = $"the {HostCap.TotalSeconds:F0} s hang guard (capped={capped}) came after {starts} cold starts and {toggles} toggles; below the floor of {HostFloor} + {HostFloor} the run was starved or hung";
        starts.Should().BeGreaterThanOrEqualTo(HostFloor, guard);
        toggles.Should().BeGreaterThanOrEqualTo(HostFloor, guard);
        if (!capped)
        {
            starts.Should().Be(HostColdStarts);
            toggles.Should().Be(HostColdStarts);
        }
        detector.Opens.Should().BeGreaterThan(0, "the detector saw the module's connections");
    }

    private static async Task WorkerRunningAsync(AccountsHarness host)
    {
        host.Services.GetRequiredService<MediaServerFeature>().IsEnabled.Should().BeTrue();
        var jobs = host.Services.GetService<MediaJobService>();
        jobs.Should().NotBeNull("the background media-job service is registered");
        await BrowseHarness.WaitForWorkerAsync(() => jobs!.IsRunning, () => jobs!.LastFailure, "the background media-job service", TimeSpan.FromSeconds(10));
    }

    /// <summary>
    ///     Records, per native handle, the connection that last opened on it and its thread. An open on a handle whose recorded connection
    ///     is STILL open on that same handle is an overlap (two live connections on one handle). A recorded connection already closed
    ///     without a close this interceptor saw (EF disposes some connections without raising ConnectionClosing) is not live: counted as
    ///     <see cref="Stale"/>, never as an overlap.
    /// </summary>
    internal sealed class HandleOverlapDetector : DbConnectionInterceptor
    {
        private readonly object _gate = new();
        private readonly Dictionary<IntPtr, (DbConnection Owner, int Thread)> _held = new();
        private long _opens;
        private long _overlaps;
        private long _stale;

        public long Opens => Interlocked.Read(ref _opens);

        public long Overlaps => Interlocked.Read(ref _overlaps);

        public long Stale => Interlocked.Read(ref _stale);

        public List<string> Samples { get; } = new();

        public override InterceptionResult ConnectionDisposing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionDisposingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return ValueTask.FromResult(result);
        }

        public void Forget()
        {
            lock (_gate) _held.Clear();
        }

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Opened(connection);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Opened(connection);
            return Task.CompletedTask;
        }

        public override InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            Closing(connection);
            return ValueTask.FromResult(result);
        }

        internal void Opened(DbConnection connection)
        {
            if (connection is not SqliteConnection { Handle: { IsInvalid: false } handle }) return;
            var key = handle.DangerousGetHandle();
            var thread = Environment.CurrentManagedThreadId;
            lock (_gate)
            {
                _opens++;
                if (_held.TryGetValue(key, out var other) && !ReferenceEquals(other.Owner, connection))
                {
                    if (other.Owner is SqliteConnection { State: ConnectionState.Open, Handle: { IsInvalid: false } otherHandle } && otherHandle.DangerousGetHandle() == key)
                    {
                        _overlaps++;
                        if (Samples.Count < 10) Samples.Add($"handle 0x{key:x} opened on thread {thread} while a live connection on thread {other.Thread} held it");
                    }
                    else _stale++;
                }
                _held[key] = (connection, thread);
            }
        }

        internal void Closing(DbConnection connection)
        {
            if (connection is not SqliteConnection { Handle: { IsInvalid: false } handle }) return;
            var key = handle.DangerousGetHandle();
            lock (_gate)
                if (_held.TryGetValue(key, out var owner) && ReferenceEquals(owner.Owner, connection)) _held.Remove(key);
        }
    }
}

/// <summary>
///     Turning the media server off (or stopping the host) releases the database's pooled connections only
///     after every worker run has ended — clearing the pool under a run that still opens connections raced the provider's activation. The
///     wait is bounded (10 s); a run still going then keeps the connections, and a Warning names its worker. And the connection interceptor
///     never swallows the pragma failure of an open inside a left-open transaction: it logs it at Error, naming the database, and the open fails.
/// </summary>
[Collection(SqlitePoolCollection.Name)]
public sealed class MediaServerConnectionReleaseTests : IDisposable
{
    private readonly MediaServerTestContext _ctx = new();

    public void Dispose() => _ctx.Dispose();

    private MediaServerDatabase Database => _ctx.Services.GetRequiredService<MediaServerDatabase>();

    private string ConnectionString => _ctx.Services.GetRequiredService<MediaServerPaths>().ConnectionString;

    /// <summary> The test's unique work-directory name: in the logged database path however SQLite spells it (/var or /private/var). </summary>
    private string DatabaseMarker => Path.GetFileName(_ctx.WorkDir);

    /// <summary> Records each release of the connections: whether the worker's run had ended by then. </summary>
    private ConcurrentQueue<bool> TrackReleases(GateWorker worker)
    {
        var releases = new ConcurrentQueue<bool>();
        Database.ConnectionsReleasing = () => releases.Enqueue(worker.Exited);
        return releases;
    }

    [Fact]
    public async Task Disable_releases_the_connections_only_after_a_worker_run_holding_one_has_ended()
    {
        var worker = new GateWorker(_ctx.Feature, ConnectionString);
        var releases = TrackReleases(worker);
        await _ctx.SetEnabledAsync(true);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.Inside.WaitAsync(TimeSpan.FromSeconds(10));

            var disabling = _ctx.SetEnabledAsync(false);
            _ctx.Feature.IsEnabled.Should().BeFalse("routes answer server_disabled at once, before any wait");
            await Task.Delay(300);
            releases.Should().BeEmpty("the pool must not be cleared while a worker run of the ending period holds a connection");
            disabling.IsCompleted.Should().BeFalse("turning the media server off waits for the run");

            worker.Open();
            await disabling.WaitAsync(TimeSpan.FromSeconds(10));
            releases.Should().Equal(new[] { true }, "the connections are released once, after the run ended");
        }
        finally
        {
            worker.Open();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Host_stop_releases_the_connections_only_after_a_worker_run_holding_one_has_ended()
    {
        var worker = new GateWorker(_ctx.Feature, ConnectionString);
        var releases = TrackReleases(worker);
        await _ctx.SetEnabledAsync(true);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.Inside.WaitAsync(TimeSpan.FromSeconds(10));

            var stopping = new MediaServerStartupService(_ctx.Feature).StopAsync(CancellationToken.None);
            _ctx.Feature.IsEnabled.Should().BeFalse();
            await Task.Delay(300);
            releases.Should().BeEmpty("the pool must not be cleared at host stop while a worker run holds a connection");
            stopping.IsCompleted.Should().BeFalse("the host stop waits for the run");

            worker.Open();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));
            releases.Should().Equal(new[] { true }, "the connections are released once, after the run ended");
        }
        finally
        {
            worker.Open();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_run_still_going_at_the_10_s_bound_keeps_the_connections_and_is_named_in_a_Warning()
    {
        using var logs = LevelCapture.Install(out var capture);
        var clock = new ManualTimeProvider();
        _ctx.Feature.StopWaitClock = clock;
        var worker = new GateWorker(_ctx.Feature, ConnectionString);
        var releases = TrackReleases(worker);
        await _ctx.SetEnabledAsync(true);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await worker.Inside.WaitAsync(TimeSpan.FromSeconds(10));

            var disabling = _ctx.SetEnabledAsync(false);
            await Task.Delay(100);
            releases.Should().BeEmpty("the pool must not be cleared while a worker run holds a connection");
            await Eventually(() => clock.ActiveTimers > 0, "the bounded wait's timer");

            clock.Advance(TimeSpan.FromSeconds(9.9));
            await Task.Delay(100);
            disabling.IsCompleted.Should().BeFalse("the wait lasts 10 s on its clock");
            releases.Should().BeEmpty();

            clock.Advance(TimeSpan.FromSeconds(0.1));
            await disabling.WaitAsync(TimeSpan.FromSeconds(10));
            releases.Should().BeEmpty("at the bound the run is still going: the pool is NOT cleared under it");
            worker.Exited.Should().BeFalse();
            capture.At(LogEventLevel.Warning, nameof(GateWorker)).Should().ContainSingle(
                "the bound's expiry is reported at Warning, naming the worker still running; events: " + string.Join(" | ", capture.Any(nameof(GateWorker))));
            _ctx.Feature.IsEnabled.Should().BeFalse();
        }
        finally
        {
            worker.Open();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task An_open_inside_a_left_open_transaction_is_logged_at_Error_and_its_pragma_failure_propagates()
    {
        using var logs = LevelCapture.Install(out var capture);
        await _ctx.SetEnabledAsync(true);
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();

        PlantLeftOpenTransaction();
        await using var db = await factory.CreateDbContextAsync();
        var open = () => db.Database.OpenConnection();
        open.Should().Throw<SqliteException>().Which.Message.Should().Contain("Safety level may not be changed inside a transaction",
            "the pragma failure propagates: the interceptor never swallows it");
        capture.At(LogEventLevel.Error, DatabaseMarker).Should().ContainSingle("the open inside a transaction is logged at Error, naming the database");
    }

    [Fact]
    public async Task An_async_open_inside_a_left_open_transaction_is_logged_at_Error_and_its_pragma_failure_propagates()
    {
        using var logs = LevelCapture.Install(out var capture);
        await _ctx.SetEnabledAsync(true);
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();

        PlantLeftOpenTransaction();
        await using var db = await factory.CreateDbContextAsync();
        var open = async () => await db.Database.OpenConnectionAsync();
        (await open.Should().ThrowAsync<SqliteException>()).Which.Message.Should().Contain("Safety level may not be changed inside a transaction",
            "the pragma failure propagates: the interceptor never swallows it");
        capture.At(LogEventLevel.Error, DatabaseMarker).Should().ContainSingle("the open inside a transaction is logged at Error, naming the database");
    }

    [Fact]
    public async Task A_clean_open_of_the_media_server_database_logs_no_Error()
    {
        using var logs = LevelCapture.Install(out var capture);
        await _ctx.SetEnabledAsync(true);
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MediaServerDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        await db.Database.CloseConnectionAsync();
        capture.At(LogEventLevel.Error, DatabaseMarker).Should().BeEmpty();
    }

    /// <summary>
    ///     The idle pool emptied, then one pooled connection closed with a raw <c>BEGIN</c> still open (a transaction its user never ended), so
    ///     the next open draws that native handle at autocommit 0.
    /// </summary>
    private void PlantLeftOpenTransaction()
    {
        using (var clear = new SqliteConnection(ConnectionString)) SqliteConnection.ClearPool(clear);
        using var raw = new SqliteConnection(ConnectionString);
        raw.Open();
        using (var begin = raw.CreateCommand())
        {
            begin.CommandText = "BEGIN;";
            begin.ExecuteNonQuery();
        }
        SQLitePCL.raw.sqlite3_get_autocommit(raw.Handle).Should().Be(0, "the plant holds an open transaction");
        raw.Close();
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {what}");
            await Task.Delay(10);
        }
    }

    /// <summary>
    ///     A worker whose first run opens a connection, runs a statement and then stays "inside a database call" until <see cref="Open"/> —
    ///     ignoring its token, as a running statement does — then uses the connection again, closes it and returns.
    /// </summary>
    private sealed class GateWorker(MediaServerFeature feature, string connectionString) : MediaServerBackgroundService(feature)
    {
        private readonly TaskCompletionSource _inside = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate   = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _exited;
        private int _runs;

        public Task Inside => _inside.Task;

        public bool Exited => _exited;

        public void Open() => _gate.TrySetResult();

        protected override async Task RunWhileEnabledAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _runs) > 1)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return;
            }
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            Select1(connection);
            _inside.TrySetResult();
            await _gate.Task;
            Select1(connection);
            connection.Close();
            _exited = true;
        }

        private static void Select1(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1;";
            command.ExecuteScalar();
        }
    }
}
