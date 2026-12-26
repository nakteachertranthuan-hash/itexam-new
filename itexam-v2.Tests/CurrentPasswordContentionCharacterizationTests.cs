using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    /// <summary>
    /// Diagnostic-only wrapper around the existing, unchanged strict benchmark.
    /// Do not add this explicit test to the ordinary integrated CI suite.
    /// The additional read-only observer means timing is characterization, not
    /// directly equivalent to the previous uninstrumented benchmark.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public sealed class CurrentPasswordContentionCharacterizationTests
    {
        [Test]
        [Explicit("Only the separately reviewed disposable hosted SQL characterization.")]
        public async Task ObserveUnchangedCurrentPasswordBenchmarkAndReconcileOnlyOnFailure()
        {
            var sql = VerifyPrivateDiagnostic();
            var target = new SqlConnectionStringBuilder(sql.ConnectionString)
            { InitialCatalog = sql.InitialCatalog + "_G3CurrentLogin", Pooling = false, ConnectTimeout = 10 };
            var master = new SqlConnectionStringBuilder(sql.ConnectionString)
            { InitialCatalog = "master", Pooling = false, ConnectTimeout = 10 };
            // Fresh private SQL only. Refuse ambiguous pre-existing fixture; never reset or delete it.
            Assert.That(await CatalogExistsAsync(master.ConnectionString, target.InitialCatalog), Is.False);
            ExceptionDispatchInfo originalFailure = null;
            Observation observation;
            using (var stop = new CancellationTokenSource())
            {
                // Raw ADO read-only observer, outside EF's benchmark command interceptor.
                // The observer never acquires app locks or alters SQL session settings.
                Task<Observation> monitor = ObserveAsync(master.ConnectionString, target.InitialCatalog, stop.Token);
                try
                {
                    // Exact existing test method and its strict zero-error checks, no
                    // modified thresholds, workload, execution path or retry.
                    await new CurrentPasswordLoginBenchmarkTests().ExistingPasswordSameNatBurstPreservesHashAndRateLimits();
                }
                catch (Exception ex)
                {
                    originalFailure = ExceptionDispatchInfo.Capture(ex);
                }
                finally { stop.Cancel(); }
                observation = await monitor;
            }
            observation.Print();
            if (originalFailure != null)
            {
                // Existing Measure() has awaited all jobs and disposed the interceptor
                // before asserting zero errors. No new login/KDF/lock workload after
                // failure. Reconcile only stored scalar aggregates, best effort, then
                // rethrow the original failure even if diagnostic reads are unavailable.
                try { await ReconcileFailureAsync(master.ConnectionString, target); }
                catch (Exception ex) { TestContext.Progress.WriteLine("post-failure read-only reconciliation unavailable: " + ErrorCategory(ex)); }
                originalFailure.Throw();
            }
            Assert.That(observation.Error, Is.Null, "Read-only SQL observation must be supported; no permission escalation.");
            Assert.That(observation.TargetSamples, Is.GreaterThan(0), "No sampled private benchmark database.");
        }

        private static SqlConnectionStringBuilder VerifyPrivateDiagnostic()
        {
            Assert.That(Environment.GetEnvironmentVariable("ITEXAM_G3_LOGIN_CHARACTERIZATION"), Is.EqualTo("wait-sample-v1"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), Is.EqualTo("true"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), Is.EqualTo("nakteachertranthuan-hash/itexam-new"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_REF"), Is.EqualTo("refs/heads/qa/technical-audit-g3-login-contention-characterization"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), Is.EqualTo("1"));
            Assert.That(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT"), Is.EqualTo("github-hosted"));
            Assert.That(Environment.GetEnvironmentVariable("RUNNER_OS"), Is.EqualTo("Windows"));
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(!string.IsNullOrWhiteSpace(configured), Is.True, "Diagnostic connection must be explicitly set.");
            SqlConnectionStringBuilder sql;
            try { sql = new SqlConnectionStringBuilder(configured); }
            catch (ArgumentException) { throw new InvalidOperationException("Invalid diagnostic connection configuration."); }
            string runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
            Assert.That(!string.IsNullOrEmpty(runId) && runId.All(c => c >= '0' && c <= '9'), Is.True, "Exact hosted run ID required.");
            Assert.That(string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase) &&
                sql.IntegratedSecurity &&
                sql.InitialCatalog == "ITExam_Security_" + runId + "_1_ContentionDiagnostic" &&
                string.IsNullOrEmpty(sql.AttachDBFilename) && string.IsNullOrEmpty(sql.FailoverPartner),
                Is.True, "Only the exact disposable private integrated-security LocalDB catalog is allowed.");
            return sql;
        }

        private static async Task<bool> CatalogExistsAsync(string cs, string catalog)
        {
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT CASE WHEN DB_ID(@catalog) IS NULL THEN 0 ELSE 1 END";
                cmd.Parameters.Add("@catalog", SqlDbType.NVarChar, 128).Value = catalog;
                await conn.OpenAsync();
                return (int)await cmd.ExecuteScalarAsync() == 1;
            }
        }

        // Observations are current, sampled wait/lock states, NOT exact lock acquisition
        // durations, not a cumulative wait-time counter and not a query/literal trace.
        // No resource descriptions, session IDs, digests, execution plans or SQL text
        // are materialized by this query; WHERE restricts the exact disposable DB.
        private const string SampleSql = @"
DECLARE @dbid int = DB_ID(@catalog);
SELECT CASE WHEN @dbid IS NULL THEN 0 ELSE 1 END,
 (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests WHERE database_id=@dbid),
 (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests WHERE database_id=@dbid AND wait_type LIKE N'LCK[_]M[_]%'),
 (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests WHERE database_id=@dbid AND wait_type=N'WRITELOG'),
 (SELECT COUNT_BIG(*) FROM sys.dm_exec_requests WHERE database_id=@dbid AND wait_type LIKE N'PAGEIOLATCH%'),
 (SELECT COALESCE(MAX(wait_time),0) FROM sys.dm_exec_requests WHERE database_id=@dbid),
 (SELECT COUNT_BIG(*) FROM sys.dm_tran_locks WHERE resource_database_id=@dbid AND resource_type=N'APPLICATION' AND request_status IN (N'WAIT',N'CONVERT')),
 (SELECT COUNT_BIG(*) FROM sys.dm_tran_locks WHERE resource_database_id=@dbid AND resource_type=N'APPLICATION' AND request_status=N'GRANT'),
 (SELECT COUNT_BIG(*) FROM sys.dm_tran_locks WHERE resource_database_id=@dbid AND resource_type IN (N'KEY',N'PAGE',N'RID',N'OBJECT') AND request_status IN (N'WAIT',N'CONVERT'));";

        private static async Task<Observation> ObserveAsync(string cs, string catalog, CancellationToken stop)
        {
            var result = new Observation();
            var elapsed = Stopwatch.StartNew();
            try
            {
                using (var conn = new SqlConnection(cs))
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandTimeout = 5;
                    cmd.CommandText = SampleSql;
                    cmd.Parameters.Add("@catalog", SqlDbType.NVarChar, 128).Value = catalog;
                    await conn.OpenAsync(stop);
                    // 2 Hz, capped at 360 observations. No parallel pollers, no retry.
                    for (int i = 0; i < 360 && !stop.IsCancellationRequested; i++)
                    {
                        using (var reader = await cmd.ExecuteReaderAsync(stop))
                        {
                            if (!await reader.ReadAsync(stop)) throw new InvalidOperationException("Missing aggregate observation.");
                            if (reader.GetInt32(0) == 1)
                            {
                                long[] counts = { reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
                                    reader.GetInt64(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8) };
                                result.Add((int)(elapsed.Elapsed.TotalSeconds / 5), counts);
                            }
                        }
                        await Task.Delay(500, stop);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex)
            {
                // No elevation, no fallback, no retry. Do not log raw SQL/exception text.
                if (!stop.IsCancellationRequested) result.Error = ErrorCategory(ex);
            }
            return result;
        }

        private static async Task ReconcileFailureAsync(string master, SqlConnectionStringBuilder target)
        {
            if (!await CatalogExistsAsync(master, target.InitialCatalog))
            {
                TestContext.Progress.WriteLine("post-failure: exact benchmark catalog unavailable; no reconciliation");
                return;
            }
            using (var conn = new SqlConnection(target.ConnectionString))
            {
                await conn.OpenAsync();
                foreach (int size in new[] { 30, 100, 150 })
                {
                    // All rows have the benchmark's own synthetic prefix. Only transient
                    // IDs are needed to derive the exact bucket digests; neither IDs,
                    // digests nor raw hash/stamp values are logged or retained.
                    var userIds = new List<int>();
                    int stamped = 0, currentFactor = 0, student = 0;
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        cmd.CommandText = @"SELECT Id,
CASE WHEN ActiveSessionStamp=SecurityStamp AND ActiveSessionLastActivityAt IS NOT NULL THEN 1 ELSE 0 END,
CASE WHEN PasswordHash LIKE '10000.%' THEN 1 ELSE 0 END,
CASE WHEN Role=@role THEN 1 ELSE 0 END
FROM dbo.Users WHERE Username LIKE @prefix";
                        cmd.Parameters.Add("@role", SqlDbType.Int).Value = (int)UserRole.Student;
                        cmd.Parameters.Add("@prefix", SqlDbType.NVarChar, 150).Value = "g3bench." + size + ".%";
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                userIds.Add(reader.GetInt32(0));
                                stamped += reader.GetInt32(1);
                                currentFactor += reader.GetInt32(2);
                                student += reader.GetInt32(3);
                            }
                        }
                    }
                    if (userIds.Count == 0)
                    {
                        TestContext.Progress.WriteLine($"post-failure cohort={size} defined=0; not reached or setup incomplete");
                        continue;
                    }
                    if (userIds.Count > size) throw new InvalidOperationException("Unexpected synthetic cohort size.");
                    TestContext.Progress.WriteLine($"post-failure cohort={size} defined={userIds.Count} session-stamped={stamped} current-factor-format={currentFactor} student-role={student}; format only, no exact hash digest proof");
                    // Exactly the same peer grouping as the frozen existing benchmark.
                    var peer = "192.0.2." + size;
                    var keys = new List<(int Domain, string Key)>();
                    foreach (var userId in userIds)
                    {
                        var account = LocalLoginThrottle.BucketKeys(userId, "", peer);
                        keys.Add((0, account[0]));
                        keys.Add((1, account[1]));
                    }
                    var shared = LocalLoginThrottle.BucketKeys(0, "", peer);
                    keys.Add((2, shared[2])); keys.Add((3, shared[3]));
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 5;
                        var values = new List<string>();
                        for (int i = 0; i < keys.Count; i++)
                        {
                            // Domain is a fixed numeric test category, never raw identity;
                            // keys parameterized and never included in diagnostic output.
                            string name = "@k" + i;
                            values.Add("(" + keys[i].Domain + "," + name + ")");
                            cmd.Parameters.Add(name, SqlDbType.Char, 64).Value = keys[i].Key;
                        }
                        cmd.CommandText = @"SELECT v.Domain, COUNT_BIG(*), COUNT_BIG(b.BucketKey),
COALESCE(SUM(CONVERT(bigint,b.AttemptCount)),0),
COALESCE(SUM(CASE WHEN b.ExpiresAtUtc>SYSUTCDATETIME() AND b.AttemptCount>0 THEN CONVERT(bigint,b.AttemptCount) ELSE 0 END),0),
COALESCE(MAX(b.AttemptCount),0)
FROM (VALUES " + string.Join(",", values) + @") v(Domain,BucketKey)
LEFT JOIN dbo.LocalLoginThrottleBuckets b ON b.BucketKey=v.BucketKey
GROUP BY v.Domain ORDER BY v.Domain";
                        string[] domains = { "account", "pair", "network", "burst" };
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                var domain = domains[reader.GetInt32(0)];
                                TestContext.Progress.WriteLine($"post-failure cohort={size} domain={domain} expected-rows={reader.GetInt64(1)} present-rows={reader.GetInt64(2)} counted={reader.GetInt64(3)} active-counted={reader.GetInt64(4)} max-counted={reader.GetInt32(5)}");
                            }
                        }
                    }
                }
            }
        }

        private static string ErrorCategory(Exception ex)
        {
            var sql = ex.GetBaseException() as SqlException;
            return sql == null ? ex.GetType().Name : "SQL" + sql.Number;
        }

        private sealed class Window
        {
            public int Count, AppWaitSamples;
            public readonly long[] Peaks = new long[8];
            public void Add(long[] counts)
            {
                Count++;
                if (counts[5] > 0) AppWaitSamples++;
                for (int i = 0; i < Peaks.Length; i++) Peaks[i] = Math.Max(Peaks[i], counts[i]);
            }
            public string Format() => $"samples={Count} app-wait-samples={AppWaitSamples} peak-requests={Peaks[0]} peak-lock-wait-requests={Peaks[1]} peak-writelog-requests={Peaks[2]} peak-pageiolatch-requests={Peaks[3]} peak-current-request-wait-ms={Peaks[4]} peak-app-wait={Peaks[5]} peak-app-granted={Peaks[6]} peak-data-wait={Peaks[7]}";
        }

        private sealed class Observation
        {
            private readonly DateTime _startedUtc = DateTime.UtcNow;
            private readonly Window _overall = new Window();
            private readonly SortedDictionary<int, Window> _windows = new SortedDictionary<int, Window>();
            public int TargetSamples => _overall.Count;
            public string Error;
            public void Add(int fiveSecondWindow, long[] counts)
            {
                _overall.Add(counts);
                if (!_windows.TryGetValue(fiveSecondWindow, out var window))
                    _windows.Add(fiveSecondWindow, window = new Window());
                window.Add(counts);
            }
            public void Print()
            {
                // UTC origin + monotonic 5s buckets allow comparison with the
                // unchanged benchmark's aggregate job log without retaining a trace.
                TestContext.Progress.WriteLine($"read-only sampler started-utc={_startedUtc:O} {_overall.Format()} sampler-error={Error ?? "none"}");
                foreach (var window in _windows)
                    TestContext.Progress.WriteLine($"read-only sampler elapsed-window={window.Key * 5}..{(window.Key + 1) * 5}s {window.Value.Format()}");
            }
        }
    }
}
