using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml;
using itexam_v2.Migrations;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class LocalLoginReleasePlanCharacterizationTests
    {
        // Isolated SQL-only primitive characterization. Neither SQL string is
        // installed as runtime code, and there are no actual login/proof requests.
        // Keys exist only in this synthetic in-memory fixture and parameter values.
        private const string VariantUpdate = @"UPDATE b SET AttemptCount=AttemptCount-1
FROM dbo.LocalLoginThrottleBuckets b
JOIN (VALUES (@key1,@expiry1),(@key2,@expiry2),(@key3,@expiry3),(@key4,@expiry4)) AS r(BucketKey,ExpiresAtUtc)
    ON b.BucketKey=r.BucketKey AND b.ExpiresAtUtc=r.ExpiresAtUtc
WHERE b.AttemptCount>0;";

        private static readonly DateTime Future = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Past = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Keys = LocalLoginThrottle.BucketKeys(910001, "private-fixture", "192.0.2.101")
            .Skip(2).Concat(LocalLoginThrottle.BucketKeys(910001, "private-fixture", "192.0.2.101").Take(2)).ToArray();

        [Test]
        [Explicit("One independently reviewed disposable SQL release-plan characterization only.")]
        public async Task ExactGuardedReleasePredicateParityAndBoundedAggregatePlanEvidence()
        {
            try { await RunAsync(); }
            catch (AssertionException) { throw; }
            catch (Exception ex)
            {
                // Diagnostic state stays incomplete, not a retry or alternative query.
                // Never expose raw SQL exceptions/plan/keys, even from malformed input.
                var sql = ex.GetBaseException() as SqlException;
                throw new AssertionException("Private release-plan diagnostic incomplete: " +
                    (sql == null ? ex.GetType().Name : "SQL" + sql.Number));
            }
        }

        private static async Task RunAsync()
        {
            var sql = PrivateSql();
            var master = new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" };
            using (var conn = new SqlConnection(master.ConnectionString))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandTimeout = 5;
                cmd.CommandText = "SELECT CASE WHEN DB_ID(@catalog) IS NULL THEN 0 ELSE 1 END";
                cmd.Parameters.Add("@catalog", SqlDbType.NVarChar, 128).Value = sql.InitialCatalog;
                await conn.OpenAsync();
                Assert.That((int)await cmd.ExecuteScalarAsync(), Is.Zero, "Fresh diagnostic catalog only.");
            }
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            }).Update();

            string baseline = LocalLoginThrottle.ReleaseSql;
            // Replace exactly one known statement while preserving all surrounding
            // bytes, including fixed ordered applocks, SET/transaction guards,
            // COMMIT-before-continuation, CATCH rollback and timeout policy.
            string oldUpdate = ExactUpdate(baseline);
            string variant = ReplaceOnce(baseline, oldUpdate, VariantUpdate);
            Assert.That(string.Equals(ReplaceOnce(variant, VariantUpdate, oldUpdate), baseline, StringComparison.Ordinal), Is.True, "Only exact guarded UPDATE may differ.");
            var alternatives = new[] { baseline, variant };
            var labels = new[] { "exact-or", "typed-values-join" };
            string cs = sql.ConnectionString;

            Assert.That(Keys.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(4));
            await VerifySchemaAsync(cs);

            // Exact generation semantics: matching old/expired is still matching;
            // the existing release intentionally does not compare expiry to now.
            var cases = new[]
            {
                new RowCase("matching", new int?[]{5,6,2,3}, new[]{Future,Future,Future,Future},
                    new[]{Future,Future,Future,Future}, new int?[]{4,5,1,2}),
                new RowCase("one-replaced", new int?[]{5,6,2,3}, new[]{Future.AddSeconds(1),Future,Future,Future},
                    new[]{Future,Future,Future,Future}, new int?[]{5,5,1,2}),
                new RowCase("one-missing", new int?[]{5,null,2,3}, new[]{Future,Future,Future,Future},
                    new[]{Future,Future,Future,Future}, new int?[]{4,null,1,2}),
                new RowCase("one-zero", new int?[]{5,6,0,3}, new[]{Future,Future,Future,Future},
                    new[]{Future,Future,Future,Future}, new int?[]{4,5,0,2}),
                new RowCase("matching-expired", new int?[]{5,6,2,3}, new[]{Past,Future,Future,Future},
                    new[]{Past,Future,Future,Future}, new int?[]{4,5,1,2}),
                new RowCase("all-replaced", new int?[]{5,6,2,3}, new[]{Future,Future,Future,Future},
                    new[]{Past,Past,Past,Past}, new int?[]{5,6,2,3})
            };
            foreach (var rowCase in cases)
            {
                foreach (string statement in alternatives)
                {
                    await ResetTargetsAsync(cs, rowCase);
                    await ExecuteReleaseAsync(cs, statement, rowCase.ExpectedGeneration);
                    await AssertTargetStateAsync(cs, rowCase, rowCase.After);
                }
                TestContext.Progress.WriteLine("release semantic parity: " + rowCase.Label);
            }

            // Exact unchanged lock order and timeout, rollback and caller transaction
            // ownership: force a negative first lock result on independent connection.
            foreach (string statement in alternatives)
            {
                await ResetTargetsAsync(cs, cases[0]);
                await AssertHeldLockFailureAsync(cs, statement, cases[0].ExpectedGeneration);
                await AssertTargetStateAsync(cs, cases[0], cases[0].Before);
                await AssertCallerTransactionRejectedAsync(cs, statement, cases[0].ExpectedGeneration);
                await AssertTargetStateAsync(cs, cases[0], cases[0].Before);
            }

            // Bounded samples; alternate order to avoid always warming the variant.
            // Actual release batch plan/statistics is read once per fresh target state.
            // Tenure uses a separate instrumented copy and no plan/statistics overhead.
            // It is an approximate elapsed observation, never production lock timing.
            foreach (int noise in new[] { 0, 4096 })
            {
                if (noise > 0) await AddNoiseAsync(cs, noise);
                var plans = new[] { new List<PlanObservation>(), new List<PlanObservation>() };
                var timings = new[] { new List<TimingObservation>(), new List<TimingObservation>() };
                for (int sample = 0; sample < 4; sample++)
                {
                    foreach (int i in sample % 2 == 0 ? new[] { 0, 1 } : new[] { 1, 0 })
                    {
                        await ResetTargetsAsync(cs, cases[0]);
                        plans[i].Add(await ReadPlanAsync(cs, alternatives[i], cases[0].ExpectedGeneration));
                        await AssertTargetStateAsync(cs, cases[0], cases[0].After);
                        await AssertNoiseAsync(cs, noise);
                        await ResetTargetsAsync(cs, cases[0]);
                        timings[i].Add(await TimeReleaseAsync(cs, alternatives[i], cases[0].ExpectedGeneration));
                        await AssertTargetStateAsync(cs, cases[0], cases[0].After);
                        await AssertNoiseAsync(cs, noise);
                    }
                }
                for (int i = 0; i < 2; i++)
                {
                    var p = plans[i];
                    var t = timings[i];
                    Assert.That(p.Count, Is.EqualTo(4));
                    Assert.That(t.Count, Is.EqualTo(4));
                    TestContext.Progress.WriteLine(
                        $"release-plan noise-rows={noise} variant={labels[i]} observations={p.Count} " +
                        $"table-logical-reads-med={Median(p.Select(x => x.Reads)):F1} min={p.Min(x=>x.Reads)} max={p.Max(x=>x.Reads)} " +
                        $"update-plan-seek-counts={string.Join(",", p.Select(x=>x.Seeks))} " +
                        $"update-plan-scan-counts={string.Join(",", p.Select(x=>x.Scans))} " +
                        $"update-plan-write-counts={string.Join(",", p.Select(x=>x.Writes))} " +
                        $"instrumented-lock-acquire-us-med={Median(t.Select(x=>x.LockUs)):F1} " +
                        $"instrumented-dml-us-med={Median(t.Select(x=>x.DmlUs)):F1} " +
                        $"instrumented-transaction-us-med={Median(t.Select(x=>x.TotalUs)):F1} min={t.Min(x=>x.TotalUs)} max={t.Max(x=>x.TotalUs)}");
                }
            }
            TestContext.Progress.WriteLine("release-plan diagnostic complete: semantic checks and bounded aggregate observations; no deployment or performance improvement claim from pass status alone.");
        }

        private static string ExactUpdate(string sql)
        {
            var matches = Regex.Matches(sql, @"UPDATE dbo\.LocalLoginThrottleBuckets\s+SET AttemptCount=AttemptCount-1\s+WHERE AttemptCount>0 AND\s+\(\(BucketKey=@key1 AND ExpiresAtUtc=@expiry1\) OR\s+\(BucketKey=@key2 AND ExpiresAtUtc=@expiry2\) OR\s+\(BucketKey=@key3 AND ExpiresAtUtc=@expiry3\) OR\s+\(BucketKey=@key4 AND ExpiresAtUtc=@expiry4\)\);", RegexOptions.CultureInvariant);
            Assert.That(matches.Count, Is.EqualTo(1), "Exact guarded UPDATE anchor changed.");
            return matches[0].Value;
        }

        private static string ReplaceOnce(string source, string target, string replacement)
        {
            int i = source.IndexOf(target, StringComparison.Ordinal);
            Assert.That(i >= 0 && source.IndexOf(target, i + target.Length, StringComparison.Ordinal) < 0, Is.True,
                "Exact private diagnostic anchor must occur once.");
            return source.Substring(0, i) + replacement + source.Substring(i + target.Length);
        }

        private static SqlConnectionStringBuilder PrivateSql()
        {
            Assert.That(Environment.GetEnvironmentVariable("ITEXAM_G3_RELEASE_PLAN_DIAGNOSTIC"), Is.EqualTo("release-plan-v1"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), Is.EqualTo("true"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"), Is.EqualTo("nakteachertranthuan-hash/itexam-new"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_REF"), Is.EqualTo("refs/heads/qa/technical-audit-g3-release-plan-characterization"));
            Assert.That(Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), Is.EqualTo("1"));
            Assert.That(Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT"), Is.EqualTo("github-hosted"));
            Assert.That(Environment.GetEnvironmentVariable("RUNNER_OS"), Is.EqualTo("Windows"));
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(!string.IsNullOrWhiteSpace(configured), Is.True, "Explicit private SQL configuration required.");
            SqlConnectionStringBuilder sql;
            try { sql = new SqlConnectionStringBuilder(configured); }
            catch (ArgumentException) { throw new InvalidOperationException("Invalid private diagnostic configuration."); }
            string run = Environment.GetEnvironmentVariable("GITHUB_RUN_ID");
            Assert.That(!string.IsNullOrEmpty(run) && run.All(c => c >= '0' && c <= '9'), Is.True);
            Assert.That(string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase) &&
                sql.IntegratedSecurity && sql.InitialCatalog == "ITExam_Security_" + run + "_1_ReleasePlanDiagnostic" &&
                string.IsNullOrEmpty(sql.AttachDBFilename) && string.IsNullOrEmpty(sql.FailoverPartner), Is.True,
                "Exact fresh private LocalDB fixture only.");
            // All measurement connections are disposable/non-pooled so STATISTICS
            // settings cannot carry from a plan probe into a tenure sample.
            sql.Pooling = false;
            return sql;
        }

        private static async Task VerifySchemaAsync(string cs)
        {
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                await conn.OpenAsync();
                cmd.CommandText = @"SELECT
 (SELECT COUNT(*) FROM sys.columns c JOIN sys.types t ON c.user_type_id=t.user_type_id
 WHERE c.object_id=OBJECT_ID(N'dbo.LocalLoginThrottleBuckets') AND
 ((c.name=N'BucketKey' AND t.name=N'char' AND c.max_length=64) OR
  (c.name=N'ExpiresAtUtc' AND t.name=N'datetime2' AND c.scale=3) OR
  (c.name=N'AttemptCount' AND t.name=N'int')) AND c.is_nullable=0),
 (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id
  JOIN sys.columns c ON ic.object_id=c.object_id AND ic.column_id=c.column_id
  WHERE i.object_id=OBJECT_ID(N'dbo.LocalLoginThrottleBuckets') AND i.is_primary_key=1 AND i.type=1 AND ic.key_ordinal=1 AND c.name=N'BucketKey'),
 (SELECT COUNT(*) FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id
  JOIN sys.columns c ON ic.object_id=c.object_id AND ic.column_id=c.column_id
  WHERE i.object_id=OBJECT_ID(N'dbo.LocalLoginThrottleBuckets') AND i.name=N'IX_LocalLoginThrottleBuckets_Expiry' AND i.type=2 AND ic.key_ordinal=1 AND c.name=N'ExpiresAtUtc'),
 (SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.LocalLoginThrottleBuckets') AND index_id>0),
 (SELECT compatibility_level FROM sys.databases WHERE database_id=DB_ID())";
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    Assert.That(await reader.ReadAsync(), Is.True);
                    Assert.That(reader.GetInt32(0), Is.EqualTo(3));
                    Assert.That(reader.GetInt32(1), Is.EqualTo(1));
                    Assert.That(reader.GetInt32(2), Is.EqualTo(1));
                    Assert.That(reader.GetInt32(3), Is.EqualTo(2));
                    TestContext.Progress.WriteLine($"release-plan database-compatibility={reader.GetByte(4)}");
                }
            }
        }

        private static SqlParameter KeyParameter(string name, string key) => new SqlParameter(name, SqlDbType.Char, 64) { Value = key };
        private static SqlParameter ExpiryParameter(string name, DateTime expiry) => new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = expiry };

        private static SqlParameter[] ReleaseParameters(DateTime[] expected)
        {
            var rows = Keys.Select((k, i) => new LocalLoginThrottle.Reservation { BucketKey = k, ExpiresAtUtc = expected[i], LockOrder = i }).ToList();
            var parameters = LocalLoginThrottle.ReleaseParameters(rows);
            Assert.That(parameters.Length, Is.EqualTo(8));
            for (int i = 0; i < 4; i++)
            {
                Assert.That(parameters[i*2].SqlDbType == SqlDbType.Char && parameters[i*2].Size == 64 &&
                    parameters[i*2+1].SqlDbType == SqlDbType.DateTime2 && parameters[i*2+1].Scale == 3,
                    Is.True, "Exact release parameter types.");
            }
            return parameters;
        }

        private static void BindTargetKeys(SqlCommand cmd)
        {
            for (int i = 0; i < 4; i++) cmd.Parameters.Add(KeyParameter("@k"+i, Keys[i]));
        }

        private static async Task ResetTargetsAsync(string cs, RowCase rowCase)
        {
            using (var conn = new SqlConnection(cs))
            {
                await conn.OpenAsync();
                using (var tx = conn.BeginTransaction())
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandText = "DELETE dbo.LocalLoginThrottleBuckets WHERE BucketKey IN (@k0,@k1,@k2,@k3)";
                        BindTargetKeys(cmd);
                        await cmd.ExecuteNonQueryAsync();
                    }
                    for (int i = 0; i < 4; i++)
                    {
                        if (!rowCase.Before[i].HasValue) continue;
                        using (var cmd = conn.CreateCommand())
                        {
                            cmd.Transaction = tx;
                            cmd.CommandText = "INSERT dbo.LocalLoginThrottleBuckets(BucketKey,ExpiresAtUtc,AttemptCount) VALUES (@k,@e,@c)";
                            cmd.Parameters.Add(KeyParameter("@k", Keys[i]));
                            cmd.Parameters.Add(ExpiryParameter("@e", rowCase.StoredGeneration[i]));
                            cmd.Parameters.Add("@c", SqlDbType.Int).Value = rowCase.Before[i].Value;
                            await cmd.ExecuteNonQueryAsync();
                        }
                    }
                    tx.Commit();
                }
            }
        }

        private static async Task AssertTargetStateAsync(string cs, RowCase rowCase, int?[] expected)
        {
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                await conn.OpenAsync();
                cmd.CommandText = @"SELECT v.Ordinal,b.AttemptCount,b.ExpiresAtUtc FROM (VALUES
(0,@k0),(1,@k1),(2,@k2),(3,@k3)) v(Ordinal,KeyValue)
LEFT JOIN dbo.LocalLoginThrottleBuckets b ON b.BucketKey=v.KeyValue ORDER BY v.Ordinal";
                BindTargetKeys(cmd);
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    int i = 0;
                    while (await reader.ReadAsync())
                    {
                        Assert.That(reader.GetInt32(0), Is.EqualTo(i));
                        Assert.That(reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1), Is.EqualTo(expected[i]), "Exact generation/count parity.");
                        if (expected[i].HasValue) Assert.That(reader.GetDateTime(2), Is.EqualTo(rowCase.StoredGeneration[i]));
                        else Assert.That(reader.IsDBNull(2), Is.True);
                        i++;
                    }
                    Assert.That(i, Is.EqualTo(4));
                }
            }
        }

        private static async Task ExecuteReleaseAsync(string cs, string statement, DateTime[] generations)
        {
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                await conn.OpenAsync();
                cmd.CommandTimeout = 15; // existing release timeout; no relaxation
                cmd.CommandText = statement;
                cmd.Parameters.AddRange(ReleaseParameters(generations));
                await cmd.ExecuteNonQueryAsync();
            }
        }

        private static async Task AssertHeldLockFailureAsync(string cs, string statement, DateTime[] generations)
        {
            using (var holder = new SqlConnection(cs))
            {
                await holder.OpenAsync();
                using (var tx = holder.BeginTransaction())
                {
                    using (var cmd = holder.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.CommandTimeout = 15;
                        cmd.CommandText = @"DECLARE @rc int;
EXEC @rc=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=3000;
SELECT @rc;";
                        cmd.Parameters.Add("@resource", SqlDbType.NVarChar, 255).Value = "ITExam.LocalLogin." + Keys[0];
                        Assert.That((int)await cmd.ExecuteScalarAsync(), Is.GreaterThanOrEqualTo(0));
                    }
                    bool rejected = false;
                    try { await ExecuteReleaseAsync(cs, statement, generations); }
                    catch (SqlException ex) when (ex.Number == 51020) { rejected = true; }
                    Assert.That(rejected, Is.True, "Held independent app lock must reject batch with no writes.");
                    tx.Rollback();
                }
            }
        }

        private static async Task AssertCallerTransactionRejectedAsync(string cs, string statement, DateTime[] generations)
        {
            using (var conn = new SqlConnection(cs))
            {
                await conn.OpenAsync();
                using (var tx = conn.BeginTransaction())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandTimeout = 15;
                    cmd.CommandText = statement;
                    cmd.Parameters.AddRange(ReleaseParameters(generations));
                    bool rejected = false;
                    try { await cmd.ExecuteNonQueryAsync(); }
                    catch (SqlException ex) when (ex.Number == 50000) { rejected = true; }
                    Assert.That(rejected, Is.True);
                    cmd.Parameters.Clear();
                    cmd.CommandText = "SELECT CASE WHEN @@TRANCOUNT=1 AND XACT_STATE()=1 THEN 1 ELSE 0 END";
                    Assert.That((int)await cmd.ExecuteScalarAsync(), Is.EqualTo(1), "Caller transaction remains owned/committable.");
                    tx.Rollback();
                }
            }
        }

        private static async Task AddNoiseAsync(string cs, int count)
        {
            using (var table = new DataTable())
            using (var hash = SHA256.Create())
            {
                table.Columns.Add("BucketKey", typeof(string));
                table.Columns.Add("ExpiresAtUtc", typeof(DateTime));
                table.Columns.Add("AttemptCount", typeof(int));
                for (int i = 0; i < count; i++)
                {
                    string key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes("release-plan-noise-" + i))).Replace("-", "");
                    Assert.That(!Keys.Contains(key), Is.True);
                    table.Rows.Add(key, Future, 7);
                }
                using (var conn = new SqlConnection(cs))
                {
                    await conn.OpenAsync();
                    using (var bulk = new SqlBulkCopy(conn))
                    {
                        bulk.DestinationTableName = "dbo.LocalLoginThrottleBuckets";
                        bulk.BatchSize = 128;
                        bulk.ColumnMappings.Add("BucketKey", "BucketKey");
                        bulk.ColumnMappings.Add("ExpiresAtUtc", "ExpiresAtUtc");
                        bulk.ColumnMappings.Add("AttemptCount", "AttemptCount");
                        await bulk.WriteToServerAsync(table);
                    }
                }
            }
            await AssertNoiseAsync(cs, count);
        }

        private static async Task AssertNoiseAsync(string cs, int expected)
        {
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                await conn.OpenAsync();
                cmd.CommandText = @"SELECT COUNT_BIG(*),COALESCE(SUM(CASE WHEN AttemptCount<>7 OR ExpiresAtUtc<>@expiry THEN CONVERT(bigint,1) ELSE 0 END),0)
FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey NOT IN (@k0,@k1,@k2,@k3)";
                BindTargetKeys(cmd);
                cmd.Parameters.Add(ExpiryParameter("@expiry", Future));
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    Assert.That(await reader.ReadAsync(), Is.True);
                    Assert.That(reader.GetInt64(0), Is.EqualTo(expected));
                    Assert.That(reader.GetInt64(1), Is.Zero);
                }
            }
        }

        private static async Task<PlanObservation> ReadPlanAsync(string cs, string statement, DateTime[] generations)
        {
            var aggregate = new PlanObservation();
            using (var conn = new SqlConnection(cs))
            {
                await conn.OpenAsync();
                using (var setup = conn.CreateCommand())
                {
                    setup.CommandText = "SET STATISTICS IO ON; SET STATISTICS XML ON;";
                    await setup.ExecuteNonQueryAsync();
                }
                // No raw message capture: parse only the known table's numeric logical
                // reads, never statement text, IDs, resource description or raw plan.
                SqlInfoMessageEventHandler onInfo = (sender, args) =>
                {
                    foreach (SqlError error in args.Errors)
                    {
                        var match = Regex.Match(error.Message,
                            @"^Table 'LocalLoginThrottleBuckets'\.\s+Scan count [0-9]+, logical reads ([0-9]+)(?:,|\.)",
                            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            aggregate.IoRecords++;
                            aggregate.Reads += long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                        }
                    }
                };
                conn.InfoMessage += onInfo;
                try
                {
                    using (var cmd = conn.CreateCommand())
                    {
                        cmd.CommandTimeout = 15;
                        cmd.CommandText = statement;
                        cmd.Parameters.AddRange(ReleaseParameters(generations));
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            do
                            {
                                while (await reader.ReadAsync())
                                {
                                    // Exact release returns no business rows. Only
                                    // actual XML showplan rows are accepted; provider
                                    // mismatch is incomplete, not a raw-text fallback.
                                    Assert.That(reader.FieldCount == 1 && reader.GetDataTypeName(0) == "xml", Is.True,
                                        "Expected actual XML plan rows only.");
                                    using (var xml = reader.GetSqlXml(0).CreateReader())
                                        ReadTargetUpdateOperators(xml, aggregate);
                                }
                            } while (await reader.NextResultAsync());
                        }
                    }
                }
                finally { conn.InfoMessage -= onInfo; }
                // Connection is disposable and never reused for stopwatch samples.
            }
            Assert.That(aggregate.TargetUpdateStatements, Is.EqualTo(1), "Exact target UPDATE actual plan required.");
            Assert.That(aggregate.ActualUpdates, Is.EqualTo(1), "Runtime counters for exact UPDATE required.");
            Assert.That(aggregate.IoRecords, Is.GreaterThan(0), "Known table's logical reads required; no fallback.");
            Assert.That(aggregate.Writes, Is.GreaterThan(0));
            return aggregate;
        }

        private static void ReadTargetUpdateOperators(XmlReader stream, PlanObservation aggregate)
        {
            // Streaming only. Never access StatementText or Parameter scalars; never
            // materialize the XML or store any raw plan. Count only fixed operator labels.
            while (stream.Read())
            {
                if (stream.NodeType != XmlNodeType.Element || stream.LocalName != "StmtSimple" ||
                    stream.GetAttribute("StatementType") != "UPDATE") continue;
                int seeks = 0, scans = 0, writes = 0;
                bool target = false, actual = false;
                using (var node = stream.ReadSubtree())
                {
                    while (node.Read())
                    {
                        if (node.NodeType != XmlNodeType.Element) continue;
                        if (node.LocalName == "Object" && node.GetAttribute("Table") == "[LocalLoginThrottleBuckets]") target = true;
                        if (node.LocalName == "RunTimeCountersPerThread") actual = true;
                        if (node.LocalName != "RelOp") continue;
                        string op = node.GetAttribute("PhysicalOp");
                        if (op == "Clustered Index Seek" || op == "Index Seek") seeks++;
                        if (op == "Clustered Index Scan" || op == "Index Scan" || op == "Table Scan") scans++;
                        if (op == "Clustered Index Update" || op == "Index Update" || op == "Table Update") writes++;
                    }
                }
                if (!target) continue;
                aggregate.TargetUpdateStatements++;
                if (actual) aggregate.ActualUpdates++;
                aggregate.Seeks += seeks;
                aggregate.Scans += scans;
                aggregate.Writes += writes;
            }
        }

        private static async Task<TimingObservation> TimeReleaseAsync(string cs, string statement, DateTime[] generations)
        {
            // Same exact in-memory SQL with four timestamp observations inserted
            // at exact anchors and a single scalar result after COMMIT/SET restore.
            // These are intentionally not the exact uninstrumented plan commands.
            string update = statement.Contains(VariantUpdate) ? VariantUpdate : ExactUpdate(statement);
            string timed = ReplaceOnce(statement, "BEGIN TRANSACTION;",
                "DECLARE @qaBegin datetime2(7),@qaLocked datetime2(7),@qaBeforeCommit datetime2(7),@qaAfterCommit datetime2(7);\nBEGIN TRANSACTION;\nSET @qaBegin=SYSUTCDATETIME();");
            timed = ReplaceOnce(timed, update, "SET @qaLocked=SYSUTCDATETIME();\n" + update);
            timed = ReplaceOnce(timed, "COMMIT TRANSACTION;", "SET @qaBeforeCommit=SYSUTCDATETIME();\nCOMMIT TRANSACTION;\nSET @qaAfterCommit=SYSUTCDATETIME();");
            timed = ReplaceOnce(timed, "END TRY", @"SELECT DATEDIFF_BIG(microsecond,@qaBegin,@qaLocked),
DATEDIFF_BIG(microsecond,@qaLocked,@qaBeforeCommit),DATEDIFF_BIG(microsecond,@qaBegin,@qaAfterCommit);
END TRY");
            using (var conn = new SqlConnection(cs))
            using (var cmd = conn.CreateCommand())
            {
                await conn.OpenAsync();
                cmd.CommandTimeout = 15;
                cmd.CommandText = timed;
                cmd.Parameters.AddRange(ReleaseParameters(generations));
                using (var reader = await cmd.ExecuteReaderAsync())
                {
                    Assert.That(await reader.ReadAsync(), Is.True, "Post-commit synthetic timing row must exist.");
                    var t = new TimingObservation
                    { LockUs = reader.GetInt64(0), DmlUs = reader.GetInt64(1), TotalUs = reader.GetInt64(2) };
                    Assert.That(t.LockUs >= 0 && t.DmlUs >= 0 && t.TotalUs >= t.LockUs + t.DmlUs, Is.True,
                        "Only a coherent nonnegative server timing sample is eligible.");
                    Assert.That(await reader.ReadAsync(), Is.False);
                    Assert.That(await reader.NextResultAsync(), Is.False);
                    return t;
                }
            }
        }

        private static double Median(IEnumerable<long> samples)
        {
            var v = samples.OrderBy(x => x).ToArray();
            return (v[1] + v[2]) / 2.0;
        }

        private sealed class RowCase
        {
            public readonly string Label;
            public readonly int?[] Before, After;
            public readonly DateTime[] StoredGeneration, ExpectedGeneration;
            public RowCase(string label, int?[] before, DateTime[] stored, DateTime[] expected, int?[] after)
            { Label = label; Before = before; StoredGeneration = stored; ExpectedGeneration = expected; After = after; }
        }

        private sealed class PlanObservation
        {
            public int IoRecords, TargetUpdateStatements, ActualUpdates, Seeks, Scans, Writes;
            public long Reads;
        }
        private sealed class TimingObservation
        { public long LockUs, DmlUs, TotalUs; }
    }
}
