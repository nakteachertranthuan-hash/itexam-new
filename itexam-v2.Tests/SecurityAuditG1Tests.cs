using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class SecurityAuditG1Tests
    {
        private const string PriorMigration = "202612250000000_AddExamResultPolicyAndAnswerRevision";
        private const string ThrottleMigration = "202612260815000_AddLocalLoginThrottle";
        private const string Sentinel = "SYNTHETIC_EXCEPTION_PRIVATE_PAYLOAD";

        [TestCase(false)]
        [TestCase(true)]
        public void MvcFailureIsGenericWithMatchingCorrelationAndCorrectStatus(bool json)
        {
            var error = new InvalidOperationException(Sentinel, new Exception("token=" + Sentinel));
            string details = SafeErrors.Describe(error, "Fixture.Operation", "fixture-id");
            Assert.That(details, Does.Contain("Fixture.Operation").And.Contain("fixture-id")
                .And.Contain("InvalidOperationException").And.Not.Contain(Sentinel));
            Assert.That(SafeErrors.PublicMessage(error, "Fixture.Operation"), Does.Not.Contain(Sentinel));

            var http = new FakeHttpContext(json);
            var context = new ExceptionContext(new ControllerContext(http, new RouteData(), new FixtureController()), error);
            new SafeErrorFilter().OnException(context);
            Assert.That(context.ExceptionHandled, Is.True);
            Assert.That(http.FixtureResponse.StatusCode, Is.EqualTo(500));
            Assert.That(http.FixtureResponse.TrySkipIisCustomErrors, Is.True);
            Assert.That(http.FixtureResponse.SuppressFormsAuthenticationRedirect, Is.True);
            Assert.That(http.FixtureResponse.FixtureCache.NoStore, Is.True);
            string id = http.FixtureResponse.Headers[SafeErrors.CorrelationHeader];
            Assert.That(Guid.TryParseExact(id, "N", out _), Is.True);
            string rendered = json ? JsonConvert.SerializeObject(((JsonResult)context.Result).Data)
                : ((ContentResult)context.Result).Content;
            Assert.That(rendered, Does.Contain(id).And.Not.Contain(Sentinel).And.Not.Contain("InvalidOperationException"));

            var missing = new ExceptionContext(new ControllerContext(http, new RouteData(), new FixtureController()),
                new HttpException(404, Sentinel));
            new SafeErrorFilter().OnException(missing);
            Assert.That(http.FixtureResponse.StatusCode, Is.EqualTo(404));
            Assert.That(SafeErrors.StatusCode(new HttpException(403, Sentinel)), Is.EqualTo(403));
        }

        [Test]
        public void MvcErrorFilterDoesNotOverrideAlreadyHandledBusinessOrCsrfError()
        {
            var http = new FakeHttpContext(false);
            var expected = new ContentResult { Content = "fixed business message" };
            var ctx = new ExceptionContext(new ControllerContext(http, new RouteData(), new FixtureController()),
                new HttpAntiForgeryException(Sentinel)) { ExceptionHandled = true, Result = expected };
            new SafeErrorFilter().OnException(ctx);
            Assert.That(ctx.Result, Is.SameAs(expected));
            Assert.That(http.FixtureResponse.Headers[SafeErrors.CorrelationHeader], Is.Null);
        }

        [TestCase("Gmail API rejected the message (HTTP 403)", "gmail_http_403")]
        [TestCase("Google rejected the delegated token request: invalid_grant", "delegation_invalid_grant")]
        [TestCase("Gmail API rejected the message (HTTP 403) " + Sentinel, "unknown")]
        [TestCase("token=" + Sentinel, "unknown")]
        public void EmailDiagnosticOnlyAllowsFixedCodesAndStrictNumericStatus(string reason, string expectedCode)
        {
            var failure = new itexam_v2.Services.Email.EmailDeliveryException(
                itexam_v2.Services.Email.EmailDeliveryStage.GmailApi, reason, new Exception(Sentinel));
            string diagnostic = SafeErrors.Describe(failure, "Fixture.Email", "fixture-id");
            Assert.That(diagnostic, Does.Contain("reason=" + expectedCode).And.Not.Contain(Sentinel).And.Not.Contain(reason));
        }

        [Test]
        public void LocalLoginKeyNormalizationDoesNotTrustForwardedLists()
        {
            Assert.That(LocalLoginThrottle.CanonicalPeer("::ffff:192.0.2.1"), Is.EqualTo("192.0.2.1"));
            Assert.That(LocalLoginThrottle.CanonicalPeer("2001:db8:abcd:12::1234"),
                Is.EqualTo(LocalLoginThrottle.CanonicalPeer("2001:db8:abcd:12::5678")));
            Assert.That(LocalLoginThrottle.CanonicalPeer("192.0.2.1, 10.1.2.3"), Is.EqualTo("unknown"));
            Assert.That(LocalLoginThrottle.BucketKeys(7, "student-alias", "192.0.2.1"),
                Is.EqualTo(LocalLoginThrottle.BucketKeys(7, "another-alias@example.test", "::ffff:192.0.2.1")));
            Assert.That(LocalLoginThrottle.BucketKeys(0, " Unknown ", "192.0.2.1"),
                Is.EqualTo(LocalLoginThrottle.BucketKeys(0, "unknown", "192.0.2.1")));
            Assert.That(LocalLoginThrottle.BucketKeys(7, "example", "192.0.2.1").Distinct().Count(), Is.EqualTo(4));
            Assert.That(LocalLoginThrottle.BucketKeys(7, "example", "192.0.2.1").All(key =>
                key.Length == 64 && key.All(Uri.IsHexDigit)), Is.True);
            Assert.That(((IMigrationMetadata)new AddLocalLoginThrottle()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddExamResultPolicyAndAnswerRevision()).Target));
        }

        [Test]
        public async Task ThrottleSqlBatchCommitsBeforeResultAndDoesNotOwnCallerTransaction()
        {
            string cs = LocalConnection("_ServerBatch");
            Migrator(cs).Update();
            const int user = 99301;
            const string peer = "198.51.100.77";
            var keys = LocalLoginThrottle.BucketKeys(user, "fixture", peer);
            var rows = new List<LocalLoginThrottle.Reservation>();
            using (var connection = new SqlConnection(cs))
            {
                await connection.OpenAsync();
                using (var settings = new SqlCommand("SET XACT_ABORT OFF; SET NOCOUNT OFF; SET LOCK_TIMEOUT 1777;", connection))
                    await settings.ExecuteNonQueryAsync();
                using (var reserve = new SqlCommand(LocalLoginThrottle.ReserveSql, connection))
                {
                    reserve.CommandTimeout = 15;
                    reserve.Parameters.AddRange(LocalLoginThrottle.ReserveParameters(user, "fixture", peer));
                    // Leave the reader open and do not consume any reservation result rows.
                    // A separate connection must already be able to obtain every app lock.
                    using (var reader = await reserve.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess))
                    {
                        using (var independent = new SqlConnection(cs))
                        {
                            independent.Open();
                            using (var tx = independent.BeginTransaction())
                            {
                                foreach (var key in new[] { keys[2], keys[3], keys[0], keys[1] })
                                    Assert.That(AcquireThrottleAppLock(independent, tx, key), Is.GreaterThanOrEqualTo(0));
                                tx.Rollback();
                            }
                        }
                        while (await reader.ReadAsync())
                            rows.Add(new LocalLoginThrottle.Reservation
                            {
                                BucketKey = reader.GetString(0), ExpiresAtUtc = reader.GetDateTime(1), LockOrder = reader.GetInt32(2)
                            });
                    }
                }
                Assert.That(rows.Select(r => r.LockOrder), Is.EqualTo(new[] { 0, 1, 2, 3 }));
                Assert.That(rows.Select(r => r.BucketKey), Is.EqualTo(new[] { keys[2], keys[3], keys[0], keys[1] }));
                AssertBatchSessionState(connection, new[] { 0, 0, 0, 0, 1777, 0 }, "reserve after reader");

                // Hold the third lock (account) independently. Both reserve and release
                // must roll back earlier acquired network+burst locks on timeout, restore
                // settings, and neither add nor remove a reservation under partial locks.
                using (var blocker = new SqlConnection(cs))
                {
                    blocker.Open();
                    using (var blockingTransaction = blocker.BeginTransaction())
                    {
                        Assert.That(AcquireThrottleAppLock(blocker, blockingTransaction, keys[0]), Is.GreaterThanOrEqualTo(0));
                        using (var failedReserve = new SqlCommand(LocalLoginThrottle.ReserveSql, connection))
                        {
                            failedReserve.CommandTimeout = 15;
                            failedReserve.Parameters.AddRange(LocalLoginThrottle.ReserveParameters(user, "fixture", peer));
                            var error = Assert.ThrowsAsync<SqlException>(async () =>
                            {
                                using (var reader = await failedReserve.ExecuteReaderAsync())
                                    await reader.ReadAsync();
                            });
                            Assert.That(error.Number, Is.EqualTo(51020));
                        }
                        AssertBatchSessionState(connection, new[] { 0, 0, 0, 0, 1777, 0 }, "failed reserve rollback");
                        using (var failedRelease = new SqlCommand(LocalLoginThrottle.ReleaseSql, connection))
                        {
                            failedRelease.CommandTimeout = 15;
                            failedRelease.Parameters.AddRange(LocalLoginThrottle.ReleaseParameters(rows));
                            var error = Assert.ThrowsAsync<SqlException>(async () => { await failedRelease.ExecuteNonQueryAsync(); });
                            Assert.That(error.Number, Is.EqualTo(51020));
                        }
                        AssertBatchSessionState(connection, new[] { 0, 0, 0, 0, 1777, 0 }, "failed release rollback");
                        using (var independent = new SqlConnection(cs))
                        {
                            independent.Open();
                            using (var tx = independent.BeginTransaction())
                            {
                                Assert.That(AcquireThrottleAppLock(independent, tx, keys[2]), Is.GreaterThanOrEqualTo(0));
                                Assert.That(AcquireThrottleAppLock(independent, tx, keys[3]), Is.GreaterThanOrEqualTo(0));
                                tx.Rollback();
                            }
                        }
                        // A genuine SqlClient command timeout sends attention before the
                        // SQL app-lock timeout. TRY/CATCH cannot handle attention: XACT_ABORT
                        // is what prevents an abandoned transaction and retained app locks.
                        foreach (bool releasing in new[] { false, true })
                        using (var attention = new SqlConnection(cs))
                        {
                            attention.Open();
                            using (var settings = new SqlCommand("SET XACT_ABORT OFF; SET NOCOUNT OFF;", attention))
                                settings.ExecuteNonQuery();
                            using (var canceled = new SqlCommand(releasing ? LocalLoginThrottle.ReleaseSql : LocalLoginThrottle.ReserveSql, attention))
                            {
                                canceled.CommandTimeout = 1;
                                canceled.Parameters.AddRange(releasing ? LocalLoginThrottle.ReleaseParameters(rows) :
                                    LocalLoginThrottle.ReserveParameters(user, "fixture", peer));
                                var error = Assert.ThrowsAsync<SqlException>(async () =>
                                {
                                    if (releasing) await canceled.ExecuteNonQueryAsync();
                                    else using (var reader = await canceled.ExecuteReaderAsync()) await reader.ReadAsync();
                                });
                                Assert.That(error.Number, Is.EqualTo(-2));
                            }
                            var afterAttention = BatchSessionState(attention);
                            TestContext.WriteLine("Throttle attention {0}: tran,xact,abort,nocount,locktimeout,implicit={1}",
                                releasing ? "release" : "reserve", string.Join(",", afterAttention));
                            Assert.That(afterAttention[0], Is.Zero, "attention transaction count");
                            Assert.That(afterAttention[1], Is.InRange(0, 1), "attention committability");
                            AssertNoIdleUserTransaction(attention, releasing ? "release attention" : "reserve attention");
                            // Do not assume session SET restoration after attention. The
                            // application's owned EF connection is closed/reset before reuse.
                            using (var independent = new SqlConnection(cs))
                            {
                                independent.Open();
                                using (var tx = independent.BeginTransaction())
                                {
                                    Assert.That(AcquireThrottleAppLock(independent, tx, keys[2]), Is.GreaterThanOrEqualTo(0));
                                    Assert.That(AcquireThrottleAppLock(independent, tx, keys[3]), Is.GreaterThanOrEqualTo(0));
                                    tx.Rollback();
                                }
                            }
                            attention.Close();
                        }
                        blockingTransaction.Rollback();
                    }
                }
                using (var db = Open(cs))
                    foreach (string key in keys)
                        Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).SingleAsync(), Is.EqualTo(1));
                using (var release = new SqlCommand(LocalLoginThrottle.ReleaseSql, connection))
                {
                    release.CommandTimeout = 15;
                    release.Parameters.AddRange(LocalLoginThrottle.ReleaseParameters(rows));
                    await release.ExecuteNonQueryAsync();
                }
                AssertBatchSessionState(connection, new[] { 0, 0, 0, 0, 1777, 0 }, "verified release");
                using (var db = Open(cs))
                    foreach (string key in keys)
                        Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).SingleAsync(), Is.Zero);

                // The SQL guard must reject caller-owned transactions WITHOUT dooming,
                // committing, rolling back or changing their XACT_ABORT setting.
                using (var settings = new SqlCommand("SET XACT_ABORT ON;", connection))
                    await settings.ExecuteNonQueryAsync();
                using (var caller = connection.BeginTransaction())
                {
                    AssertBatchSessionState(connection, new[] { 1, 1, 1, 0, 1777, 0 }, "caller transaction before guards", caller);
                    using (var command = new SqlCommand(LocalLoginThrottle.ReserveSql, connection, caller))
                    {
                        command.Parameters.AddRange(LocalLoginThrottle.ReserveParameters(99302, "guarded", peer));
                        Assert.ThrowsAsync<SqlException>(async () =>
                        {
                            using (var reader = await command.ExecuteReaderAsync()) await reader.ReadAsync();
                        });
                    }
                    using (var command = new SqlCommand(LocalLoginThrottle.ReleaseSql, connection, caller))
                    {
                        command.Parameters.AddRange(LocalLoginThrottle.ReleaseParameters(rows));
                        Assert.ThrowsAsync<SqlException>(async () => { await command.ExecuteNonQueryAsync(); });
                    }
                    AssertBatchSessionState(connection, new[] { 1, 1, 1, 0, 1777, 0 }, "caller transaction after guards", caller);
                    caller.Rollback();
                }
                AssertBatchSessionState(connection, new[] { 0, 0, 1, 0, 1777, 0 }, "caller rollback");

                // Explicit EF transactions are rejected locally, without touching their state.
                using (var db = Open(cs))
                using (var transaction = db.Database.BeginTransaction())
                {
                    var limiter = new LocalLoginThrottle(db);
                    Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await limiter.TryReserveAsync(99303, "guarded-ef", peer);
                    });
                    Assert.That(await db.Database.SqlQuery<int>("SELECT @@TRANCOUNT").SingleAsync(), Is.EqualTo(1));
                    transaction.Rollback();
                }

                // Reject an explicitly caller-open EF session too, without changing its
                // settings or closing it even when no transaction was begun.
                using (var db = Open(cs))
                {
                    db.Database.Connection.Open();
                    await db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction,
                        "SET XACT_ABORT ON; SET NOCOUNT ON; SET LOCK_TIMEOUT 1888;");
                    var limiter = new LocalLoginThrottle(db);
                    Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await limiter.TryReserveAsync(99305, "guarded-open", peer);
                    });
                    await limiter.ReleaseVerifiedAsync(rows);
                    Assert.That(db.Database.Connection.State, Is.EqualTo(System.Data.ConnectionState.Open));
                    AssertBatchSessionState((SqlConnection)db.Database.Connection,
                        new[] { 0, 0, 1, 1, 1888, 0 }, "caller-open preserved");
                    db.Database.Connection.Close();
                }

                // A genuine .NET ambient TransactionScope is rejected before EF opens or
                // enlists its connection, regardless of the SQL connection's Enlist option.
                using (var scope = new System.Transactions.TransactionScope(
                    System.Transactions.TransactionScopeOption.Required,
                    System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
                using (var db = Open(cs))
                {
                    var ambient = System.Transactions.Transaction.Current;
                    Assert.That(ambient, Is.Not.Null);
                    var limiter = new LocalLoginThrottle(db);
                    Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    {
                        await limiter.TryReserveAsync(99306, "guarded-ambient", peer);
                    });
                    await limiter.ReleaseVerifiedAsync(rows);
                    Assert.That(db.Database.Connection.State, Is.EqualTo(System.Data.ConnectionState.Closed));
                    Assert.That(System.Transactions.Transaction.Current, Is.EqualTo(ambient));
                    Assert.That(ambient.TransactionInformation.Status, Is.EqualTo(System.Transactions.TransactionStatus.Active));
                    scope.Complete();
                }

                // Implicit transactions ON would cause nested transaction behavior.
                // Reject before changing settings even if no transaction has started yet.
                using (var command = new SqlCommand("SET IMPLICIT_TRANSACTIONS ON;", connection))
                    await command.ExecuteNonQueryAsync();
                using (var command = new SqlCommand(LocalLoginThrottle.ReserveSql, connection))
                {
                    command.Parameters.AddRange(LocalLoginThrottle.ReserveParameters(99304, "guarded-implicit", peer));
                    Assert.ThrowsAsync<SqlException>(async () =>
                    {
                        using (var reader = await command.ExecuteReaderAsync()) await reader.ReadAsync();
                    });
                }
                AssertBatchSessionState(connection, new[] { 0, 0, 1, 0, 1777, 1 }, "implicit mode guard");
                using (var command = new SqlCommand("SET IMPLICIT_TRANSACTIONS OFF; SET XACT_ABORT OFF;", connection))
                    await command.ExecuteNonQueryAsync();
            }

            using (var db = Open(cs))
                foreach (int deniedId in new[] { 99302, 99303, 99304, 99305, 99306 })
                {
                    string accountKey = LocalLoginThrottle.BucketKeys(deniedId, "", peer)[0];
                    Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", accountKey).SingleAsync(), Is.Zero);
                }
        }

        private static int AcquireThrottleAppLock(SqlConnection connection, SqlTransaction tx, string key)
        {
            using (var command = new SqlCommand(@"DECLARE @result int;
                EXEC @result=sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
                SELECT @result;", connection, tx))
            {
                command.Parameters.AddWithValue("@resource", "ITExam.LocalLogin." + key);
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        private static void AssertBatchSessionState(SqlConnection connection, int[] expected, string stage, SqlTransaction tx = null)
        {
            int[] state = BatchSessionState(connection, tx);
            TestContext.WriteLine("Batch state {0}: tran,xact,abort,nocount,locktimeout,implicit={1}", stage, string.Join(",", state));
            Assert.That(state[0], Is.EqualTo(expected[0]), stage + " transaction count");
            Assert.That(state.Skip(2), Is.EqualTo(expected.Skip(2)), stage + " original session options");
            if (expected[0] > 0)
                Assert.That(state[1], Is.EqualTo(expected[1]), stage + " caller committability");
            else
            {
                // XACT_STATE() can report a committable diagnostic statement transaction
                // after a prior error while @@TRANCOUNT is zero. Do not merely accept it:
                // prove this target session has zero USER transactions while independently
                // observed at idle, without running another diagnostic statement on it.
                Assert.That(state[1], Is.InRange(0, 1), stage + " no doomed transaction");
                AssertNoIdleUserTransaction(connection, stage);
            }
        }

        private static void AssertNoIdleUserTransaction(SqlConnection target, string stage)
        {
            int spid;
            using (var session = new SqlCommand("SELECT @@SPID;", target))
                spid = Convert.ToInt32(session.ExecuteScalar(), CultureInfo.InvariantCulture);
            // LocalDB guarded fixture runs as its owner. Inspect target from another
            // connection while target has no active command; no production DMV permission required.
            using (var observer = new SqlConnection(target.ConnectionString))
            {
                observer.Open();
                using (var command = new SqlCommand(@"SELECT COUNT(*) FROM sys.dm_tran_session_transactions
                    WHERE session_id=@id AND is_user_transaction=1;", observer))
                {
                    command.Parameters.AddWithValue("@id", spid);
                    Assert.That(Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture), Is.Zero,
                        stage + " idle target has no user transaction");
                }
            }
        }

        private static int[] BatchSessionState(SqlConnection connection, SqlTransaction tx = null)
        {
            using (var command = new SqlCommand(@"DECLARE @tran int, @xact int;
                SET @tran=@@TRANCOUNT; SET @xact=XACT_STATE();
                SELECT @tran, @xact,
                CASE WHEN (@@OPTIONS & 16384)=16384 THEN 1 ELSE 0 END,
                CASE WHEN (@@OPTIONS & 512)=512 THEN 1 ELSE 0 END,
                @@LOCK_TIMEOUT,
                CASE WHEN (@@OPTIONS & 2)=2 THEN 1 ELSE 0 END;", connection, tx))
            using (var reader = command.ExecuteReader())
            {
                Assert.That(reader.Read(), Is.True);
                return Enumerable.Range(0, 6).Select(i => Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture)).ToArray();
            }
        }

        [Test]
        public async Task LocalLoginThrottleMigrationAndDistributedAdmissionAreAtomic()
        {
            string cs = LocalConnection("_Throttle");
            var migrator = Migrator(cs);
            // Use raw SQL for the exact old-schema boundary, so a later unrelated EF model
            // migration does not make this 42<->43 rehearsal use a mismatched current DbContext.
            migrator.Update(PriorMigration);
            SqlExecute(cs, "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130");
            SqlExecute(cs, @"INSERT dbo.Users(Username,FullName,Email,Role,SecurityStamp,IsActive,GoogleLinkPromptHandled,CreatedAt)
                VALUES(N'audit-throttle-boundary',N'Synthetic inactive marker',N'audit-throttle-boundary@example.test',3,
                'synthetic-boundary-stamp',0,1,GETDATE())");
            int boundaryUsers = SqlInt(cs, "SELECT COUNT(*) FROM dbo.Users");
            Assert.That(boundaryUsers, Is.GreaterThan(0));
            Assert.That(SqlInt(cs, "SELECT CASE WHEN OBJECT_ID('dbo.LocalLoginThrottleBuckets') IS NULL THEN 1 ELSE 0 END"), Is.EqualTo(1));
            migrator.Update(ThrottleMigration);
            Assert.That(SqlInt(cs, "SELECT CAST(compatibility_level AS int) FROM sys.databases WHERE database_id = DB_ID()"), Is.EqualTo(130));
            SqlExecute(cs, "INSERT dbo.LocalLoginThrottleBuckets VALUES(REPLICATE('B',64),DATEADD(minute,5,SYSUTCDATETIME()),1)");
            // Only this operational migration is installed at the boundary, never a later
            // model migration. This test rollback is confined to its private synthetic DB.
            migrator.Update(PriorMigration);
            Assert.That(SqlInt(cs, "SELECT CASE WHEN OBJECT_ID('dbo.LocalLoginThrottleBuckets') IS NULL THEN 1 ELSE 0 END"), Is.EqualTo(1));
            Assert.That(SqlInt(cs, "SELECT COUNT(*) FROM dbo.Users"), Is.EqualTo(boundaryUsers));
            migrator.Update(ThrottleMigration);
            Assert.That(SqlInt(cs, "SELECT COUNT(*) FROM dbo.LocalLoginThrottleBuckets"), Is.Zero);
            Assert.That(SqlInt(cs, "SELECT COUNT(*) FROM dbo.Users"), Is.EqualTo(boundaryUsers));
            migrator.Update();
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
            int baselineUsers;
            using (var db = Open(cs))
            {
                Assert.That(db.Database.CompatibleWithModel(true), Is.True);
                baselineUsers = await db.Users.CountAsync();
            }

            // Independent SQL connections, one canonical account with multiple aliases and mapped IPv4.
            const int account = 99101;
            const string ip = "192.0.2.10";
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var contenders = Enumerable.Range(0, 12).Select(async i =>
            {
                using (var db = Open(cs))
                {
                    await start.Task;
                    return await new LocalLoginThrottle(db).TryReserveAsync(account, "alias-" + i,
                        i % 2 == 0 ? ip : "::ffff:" + ip);
                }
            }).ToArray();
            start.SetResult(true);
            var reservations = await Task.WhenAll(contenders);
            Assert.That(reservations.Count(r => r != null), Is.EqualTo(LocalLoginThrottle.PairLimit));
            var successfulReservations = reservations.Where(r => r != null).ToArray();
            var released = successfulReservations[0];
            using (var db = Open(cs))
            {
                var throttle = new LocalLoginThrottle(db);
                Assert.That(await throttle.TryReserveAsync(account, "same-account", ip), Is.Null);
                await throttle.ReleaseVerifiedAsync(released);
                Assert.That(await throttle.TryReserveAsync(account, "retry", ip), Is.Not.Null);
            }
            // Both admission and release take the same network/burst/account/pair locks in
            // the same order. Overlap independent processes; every returned proof releases
            // exactly one reservation, and each admitted retry adds exactly one new count.
            var overlap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releases = successfulReservations.Skip(1).Take(4).Select(async reservation =>
            {
                using (var db = Open(cs))
                {
                    await overlap.Task;
                    await new LocalLoginThrottle(db).ReleaseVerifiedAsync(reservation);
                }
            }).ToArray();
            var retries = Enumerable.Range(0, 4).Select(async i =>
            {
                using (var db = Open(cs))
                {
                    await overlap.Task;
                    return await new LocalLoginThrottle(db).TryReserveAsync(account, "retry-" + i, ip);
                }
            }).ToArray();
            overlap.SetResult(true);
            await Task.WhenAll(releases);
            var admittedRetries = await Task.WhenAll(retries);
            int expectedCount = LocalLoginThrottle.PairLimit - releases.Length + admittedRetries.Count(r => r != null);
            using (var db = Open(cs))
            {
                var throttle = new LocalLoginThrottle(db);
                foreach (var row in released)
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", row.BucketKey).SingleAsync(), Is.EqualTo(expectedCount));
                // A fresh account at the same school NAT is not pair-throttled.
                Assert.That(await throttle.TryReserveAsync(99102, "other", ip), Is.Not.Null);
                // Expire only the bounded synthetic rows, then reset the time window.
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET ExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME())");
                var newGeneration = await throttle.TryReserveAsync(account, "retry", ip);
                Assert.That(newGeneration, Is.Not.Null);
                await throttle.ReleaseVerifiedAsync(successfulReservations.Last()); // still outstanding in the expired generation
                foreach (var row in newGeneration)
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", row.BucketKey).SingleAsync(), Is.EqualTo(1));
            }

            // Distributed attack across distinct networks still reaches the account ceiling.
            for (int i = 1; i <= LocalLoginThrottle.AccountLimit; i++)
                using (var db = Open(cs))
                    Assert.That(await new LocalLoginThrottle(db).TryReserveAsync(99103, "target", "198.51.100." + i), Is.Not.Null);
            using (var db = Open(cs))
                Assert.That(await new LocalLoginThrottle(db).TryReserveAsync(99103, "target", "198.51.100.250"), Is.Null);

            // Verified attempts give back their own reservation; common-NAT valid sign-ins
            // do not accumulate the network counter. Use distinct account IDs.
            const string schoolPeer = "203.0.113.40";
            for (int i = 0; i < 35; i++)
                using (var db = Open(cs))
                {
                    var limiter = new LocalLoginThrottle(db);
                    var admitted = await limiter.TryReserveAsync(99200 + i, "school", schoolPeer);
                    Assert.That(admitted, Is.Not.Null);
                    await limiter.ReleaseVerifiedAsync(admitted);
                }
            using (var db = Open(cs))
            {
                var networkKeys = LocalLoginThrottle.BucketKeys(0, "", schoolPeer);
                string networkKey = networkKeys[2], burstKey = networkKeys[3];
                foreach (string key in new[] { networkKey, burstKey })
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).SingleAsync(), Is.Zero);
                // Long aggregate suspicion tightens the short work budget, not a blanket
                // 5-minute lockout of a school. Known and unknown identifiers use the same budget.
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=@p0 WHERE BucketKey=@p1",
                    LocalLoginThrottle.NetworkSuspicionThreshold, networkKey);
                var limiter = new LocalLoginThrottle(db);
                var newHealthy = await limiter.TryReserveAsync(99000, "healthy", schoolPeer);
                Assert.That(newHealthy, Is.Not.Null);
                await limiter.ReleaseVerifiedAsync(newHealthy);
                Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", networkKey).SingleAsync(),
                    Is.EqualTo(LocalLoginThrottle.NetworkSuspicionThreshold));
                for (int i = 0; i < LocalLoginThrottle.SuspiciousPairLimit; i++)
                    Assert.That(await limiter.TryReserveAsync(0, "unknown-spray", schoolPeer), Is.Not.Null);
                Assert.That(await limiter.TryReserveAsync(0, "unknown-spray", schoolPeer), Is.Null);
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=@p0, ExpiresAtUtc=DATEADD(second,30,SYSUTCDATETIME()) WHERE BucketKey=@p1",
                    LocalLoginThrottle.SuspiciousBurstLimit, burstKey);
                Assert.That(await limiter.TryReserveAsync(99001, "fresh-account", schoolPeer), Is.Null);
                Assert.That(await limiter.TryReserveAsync(0, "another-unknown", schoolPeer), Is.Null);
                // An independent school/transport peer is not collateral damage.
                const string secondSchoolPeer = "203.0.113.41";
                var independentKnown = await limiter.TryReserveAsync(99002, "second-school", secondSchoolPeer);
                var independentUnknown = await limiter.TryReserveAsync(0, "unknown-other-peer", secondSchoolPeer);
                Assert.That(independentKnown, Is.Not.Null);
                Assert.That(independentUnknown, Is.Not.Null);
                await limiter.ReleaseVerifiedAsync(independentKnown);
                // The hostile school's burst remains saturated, unaffected by another school's proof.
                Assert.That(await limiter.TryReserveAsync(99003, "fresh-account", schoolPeer), Is.Null);
                // Expire only the short work window; long suspicion remains active.
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET ExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE BucketKey=@p0", burstKey);
                Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0 AND ExpiresAtUtc>SYSUTCDATETIME()", networkKey).SingleAsync(),
                    Is.GreaterThanOrEqualTo(LocalLoginThrottle.NetworkSuspicionThreshold));
                var afterShortWindow = await limiter.TryReserveAsync(99001, "fresh-account", schoolPeer);
                Assert.That(afterShortWindow, Is.Not.Null);
                await limiter.ReleaseVerifiedAsync(afterShortWindow);
                Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", burstKey).SingleAsync(), Is.Zero);
                // Old rows are removed without modifying active counters.
                string staleKey = new string('A', 64);
                await db.Database.ExecuteSqlCommandAsync("INSERT dbo.LocalLoginThrottleBuckets VALUES(@p0, DATEADD(hour,-2,SYSUTCDATETIME()),1)", staleKey);
                await new LocalLoginThrottle(db).TryReserveAsync(99110, "cleaner", "203.0.113.55");
                Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", staleKey).SingleAsync(), Is.Zero);
                Assert.That(await db.Users.CountAsync(), Is.EqualTo(baselineUsers));
            }

            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
        }

        [Test]
        public async Task LocalPasswordEntryPointThrottlesAliasesReleasesCorrectProofAndFailsClosedWithoutTable()
        {
            string cs = LocalConnection("_SignIn");
            var migrator = Migrator(cs);
            migrator.Update();
            string secret = Guid.NewGuid().ToString("N");
            int userId;
            using (var db = Open(cs))
            {
                var cls = await db.Classes.FirstAsync();
                var user = NewStudent(cls, "audit-local-proof");
                user.PasswordHash = PasswordHasherHelper.HashPassword(secret);
                db.Users.Add(user);
                await db.SaveChangesAsync();
                userId = user.Id;
            }
            const string peer = "192.0.2.72";
            var wrongUnknown = await SignIn(cs, "no-such-fixture", "invalid-password", peer);
            for (int i = 0; i < LocalLoginThrottle.PairLimit; i++)
            {
                string alias = i % 2 == 0 ? " AUDIT-LOCAL-PROOF " : "audit-local-proof@example.test";
                var wrong = await SignIn(cs, alias, "invalid-password", peer);
                Assert.That(wrong.IsSuccess, Is.False);
                Assert.That(wrong.Message, Is.EqualTo(wrongUnknown.Message));
            }
            var blocked = await SignIn(cs, "audit-local-proof", secret, peer);
            Assert.That(blocked.IsSuccess, Is.False);
            Assert.That(blocked.Message, Is.EqualTo(LocalLoginThrottle.RejectedMessage));
            using (var db = Open(cs))
            {
                Assert.That(await db.Users.Where(u => u.Id == userId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.Null);
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET ExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME())");
                // Simulate an active suspicious aggregate with a fresh short and pair
                // window. A true proof remains possible instead of blocking every student.
                string aggregateKey = LocalLoginThrottle.BucketKeys(userId, "audit-local-proof", peer)[2];
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=@p0, ExpiresAtUtc=DATEADD(minute,5,SYSUTCDATETIME()) WHERE BucketKey=@p1",
                    LocalLoginThrottle.NetworkSuspicionThreshold, aggregateKey);
            }
            var accepted = await SignIn(cs, "audit-local-proof", secret, peer);
            Assert.That(accepted.IsSuccess, Is.True, accepted.Message);
            string originalStamp;
            using (var db = Open(cs))
            {
                originalStamp = await db.Users.Where(u => u.Id == userId).Select(u => u.ActiveSessionStamp).SingleAsync();
                var keys = LocalLoginThrottle.BucketKeys(userId, "audit-local-proof", peer);
                for (int i = 0; i < keys.Length; i++)
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", keys[i]).SingleAsync(),
                        Is.EqualTo(i == 2 ? LocalLoginThrottle.NetworkSuspicionThreshold : 0));
            }

            // Actual password proof race on independent contexts, not just limiter calls:
            // one correct and four incorrect proofs for the same account/aliases/peer.
            int raceUserId;
            using (var db = Open(cs))
            {
                var raceUser = NewStudent(await db.Classes.FirstAsync(), "audit-proof-race");
                raceUser.PasswordHash = PasswordHasherHelper.HashPassword(secret);
                db.Users.Add(raceUser);
                await db.SaveChangesAsync();
                raceUserId = raceUser.Id;
            }
            const string racePeer = "192.0.2.73";
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var proofs = Enumerable.Range(0, 5).Select(async i =>
            {
                await start.Task;
                return await SignIn(cs, i % 2 == 0 ? "audit-proof-race" : "audit-proof-race@example.test",
                    i == 0 ? secret : "invalid-password", racePeer);
            }).ToArray();
            start.SetResult(true);
            var proofResults = await Task.WhenAll(proofs);
            Assert.That(proofResults.Count(r => r.IsSuccess), Is.EqualTo(1));
            Assert.That(proofResults[0].IsSuccess, Is.True, proofResults[0].Message);
            Assert.That(proofResults.Skip(1).All(r => !r.IsSuccess && r.Message == LocalLoginThrottle.InvalidCredentials), Is.True);
            using (var db = Open(cs))
            {
                foreach (string key in LocalLoginThrottle.BucketKeys(raceUserId, "audit-proof-race", racePeer))
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).SingleAsync(), Is.EqualTo(4));
                Assert.That(await db.Users.Where(u => u.Id == raceUserId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.Not.Null.And.Not.Empty);
            }

            // Independent SQL lock holder forces the documented 3-second app-lock limit.
            // Even a correct password may not bypass an unavailable reservation.
            const string lockedPeer = "192.0.2.74";
            string lockedNetworkKey = LocalLoginThrottle.BucketKeys(userId, "audit-local-proof", lockedPeer)[2];
            using (var blocker = new SqlConnection(cs))
            {
                blocker.Open();
                using (var tx = blocker.BeginTransaction())
                {
                    using (var command = new SqlCommand(@"DECLARE @result int;
                        EXEC @result=sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
                        SELECT @result;", blocker, tx))
                    {
                        command.Parameters.AddWithValue("@resource", "ITExam.LocalLogin." + lockedNetworkKey);
                        Assert.That(Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture), Is.GreaterThanOrEqualTo(0));
                    }
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    var timedOut = await SignIn(cs, "audit-local-proof", secret, lockedPeer);
                    Assert.That(timedOut.IsSuccess, Is.False);
                    Assert.That(timedOut.Message, Does.StartWith(LocalLoginThrottle.RejectedMessage).And.Not.Contain("lock"));
                    Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)));
                    tx.Rollback();
                }
            }
            using (var db = Open(cs))
            {
                Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", lockedNetworkKey).SingleAsync(), Is.Zero);
                Assert.That(await db.Users.Where(u => u.Id == userId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.EqualTo(originalStamp));
            }

            // A hostile peer cannot consume another school's short work slots, and
            // blocked correct and unknown credentials at the hostile peer have the same
            // generic message. No account-dependent bypass of a saturated burst.
            const string hostilePeer = "192.0.2.75";
            const string secondSchoolPeer = "192.0.2.76";
            var hostileKeys = LocalLoginThrottle.BucketKeys(0, "", hostilePeer);
            int secondSchoolUserId;
            using (var db = Open(cs))
            {
                var another = new School { SchoolCode = "AUDIT-THROTTLE-S2", SchoolName = "Synthetic independent school" };
                db.Schools.Add(another);
                await db.SaveChangesAsync();
                var cls = new SchoolClass { SchoolId = another.Id, ClassName = "Synthetic S2 class", SchoolYear = "2026-2027", Grade = GradeLevel.Grade6 };
                db.Classes.Add(cls);
                await db.SaveChangesAsync();
                var second = NewStudent(cls, "audit-proof-second-school");
                second.PasswordHash = PasswordHasherHelper.HashPassword(secret);
                db.Users.Add(second);
                await db.SaveChangesAsync();
                secondSchoolUserId = second.Id;
                await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.LocalLoginThrottleBuckets VALUES
                    (@p0,DATEADD(minute,5,SYSUTCDATETIME()),@p1),(@p2,DATEADD(second,30,SYSUTCDATETIME()),@p3)",
                    hostileKeys[2], LocalLoginThrottle.NetworkSuspicionThreshold, hostileKeys[3], LocalLoginThrottle.SuspiciousBurstLimit);
            }
            var hostileKnown = await SignIn(cs, "audit-proof-second-school", secret, hostilePeer);
            var hostileUnknown = await SignIn(cs, "no-such-hostile-fixture", "invalid-password", hostilePeer);
            Assert.That(hostileKnown.IsSuccess, Is.False);
            Assert.That(hostileUnknown.IsSuccess, Is.False);
            Assert.That(hostileKnown.Message, Is.EqualTo(hostileUnknown.Message).And.EqualTo(LocalLoginThrottle.InvalidCredentials));
            using (var db = Open(cs))
                Assert.That(await db.Users.Where(u => u.Id == secondSchoolUserId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.Null);
            var independentSchool = await SignIn(cs, "audit-proof-second-school", secret, secondSchoolPeer);
            Assert.That(independentSchool.IsSuccess, Is.True, independentSchool.Message);
            using (var db = Open(cs))
            {
                foreach (string key in LocalLoginThrottle.BucketKeys(secondSchoolUserId, "audit-proof-second-school", secondSchoolPeer))
                    Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).SingleAsync(), Is.Zero);
                Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", hostileKeys[2]).SingleAsync(),
                    Is.EqualTo(LocalLoginThrottle.NetworkSuspicionThreshold));
                Assert.That(await db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", hostileKeys[3]).SingleAsync(),
                    Is.EqualTo(LocalLoginThrottle.SuspiciousBurstLimit));
            }

            // Simulate an unavailable operational table without rolling back any later model
            // migration. Rename only in this fresh private DB; restore it even on assertion failure.
            SqlExecute(cs, "EXEC sys.sp_rename N'dbo.LocalLoginThrottleBuckets', N'LocalLoginThrottleBuckets_FixtureUnavailable'");
            try
            {
                var unavailable = await SignIn(cs, "audit-local-proof", secret, peer);
                Assert.That(unavailable.IsSuccess, Is.False);
                Assert.That(unavailable.Message, Does.StartWith(LocalLoginThrottle.RejectedMessage).And.Not.Contain("LocalLoginThrottleBuckets"));
                using (var db = Open(cs))
                    Assert.That(await db.Users.Where(u => u.Id == userId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.EqualTo(originalStamp));
            }
            finally
            {
                SqlExecute(cs, "EXEC sys.sp_rename N'dbo.LocalLoginThrottleBuckets_FixtureUnavailable', N'LocalLoginThrottleBuckets'");
            }
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
        }

        [Test]
        public async Task CorrectProofTerminalDenialsReleaseAllBucketsAndMayCreateTransferRows()
        {
            string cs = LocalConnection("_DeniedProof");
            Migrator(cs).Update();
            string secret = Guid.NewGuid().ToString("N");
            string activationCode = AccountActivation.GenerateCode();
            string activatedPassword = Guid.NewGuid().ToString("N");
            const string sharedPeer = "192.0.2.90";
            const string differentSchoolPeer = "198.51.100.90";
            const int repeatedDenials = LocalLoginThrottle.AccountLimit + 1;
            int disabledId, inactiveId, transferId, wrongId, healthyId, independentId;
            using (var db = Open(cs))
            {
                var cls = await db.Classes.FirstAsync();
                var disabled = NewStudent(cls, "audit-denial-disabled");
                disabled.IsActive = false;
                var inactive = NewStudent(cls, "audit-denial-unactivated");
                inactive.ActivationCodeHash = AccountActivation.HashCode(activationCode);
                var transfer = NewStudent(cls, "audit-denial-transfer");
                var wrong = NewStudent(cls, "audit-denial-wrong");
                var healthy = NewStudent(cls, "audit-denial-healthy");
                var independentSchool = new School { SchoolCode = "AUDIT-PROOF-DENIAL-S2", SchoolName = "Synthetic independent school" };
                db.Schools.Add(independentSchool);
                await db.SaveChangesAsync();
                var secondClass = NewClass(independentSchool.Id, "Synthetic independent class");
                db.Classes.Add(secondClass);
                await db.SaveChangesAsync();
                var independent = NewStudent(secondClass, "audit-denial-independent");
                foreach (var user in new[] { disabled, inactive, transfer, wrong, healthy, independent })
                {
                    user.PasswordHash = PasswordHasherHelper.HashPassword(secret);
                    db.Users.Add(user);
                }
                await db.SaveChangesAsync();
                disabledId=disabled.Id; inactiveId=inactive.Id; transferId=transfer.Id;
                wrongId=wrong.Id; healthyId=healthy.Id; independentId=independent.Id;
            }
            // Claim the original transfer-device session; later repeated correct proofs
            // must not revoke it or grant a second session before approval.
            var first = await SignIn(cs, "audit-denial-transfer", secret, sharedPeer);
            Assert.That(first.IsSuccess, Is.True);
            string originalSession;
            using (var db = Open(cs))
                originalSession = await db.Users.Where(u => u.Id == transferId).Select(u => u.ActiveSessionStamp).SingleAsync();

            var denialCases = new[]
            {
                new { Category="disabled", UserId=disabledId, Name="audit-denial-disabled", Message="Tài khoản của bạn đã bị khóa. Vui lòng liên hệ Giáo viên hoặc Quản trị viên." },
                new { Category="unactivated", UserId=inactiveId, Name="audit-denial-unactivated", Message=AccountActivation.NotActivatedMessage },
                new { Category="device-transfer", UserId=transferId, Name="audit-denial-transfer", Message=LoginDeviceGuardService.BlockedMessage }
            };
            foreach (var denial in denialCases)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew();
                TimeSpan cpuBefore = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
                for (int i = 0; i < repeatedDenials; i++)
                {
                    // Alternate aliases to prove canonical account scope. This synthetic
                    // check records no identifiers, credentials, hashes or transfer tokens.
                    string alias = i % 2 == 0 ? denial.Name : denial.Name + "@example.test";
                    var result = await SignIn(cs, alias, secret, sharedPeer);
                    Assert.That(result.IsSuccess, Is.False, denial.Category);
                    Assert.That(result.Message, Is.EqualTo(denial.Message), denial.Category);
                }
                timer.Stop();
                double cpuMs = (System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds;
                int[] counts = await DeniedProofBucketCounts(cs, denial.UserId, denial.Name, sharedPeer);
                Assert.That(counts, Is.EqualTo(new[] { 0, 0, 0, 0 }), denial.Category);
                TestContext.WriteLine("Proof-denial {0}: terminal={1}, account/pair/network/burst={2}, elapsed-ms={3}, test-process-cpu-ms={4:F0}",
                    denial.Category, repeatedDenials, string.Join(",", counts), timer.ElapsedMilliseconds, cpuMs);
            }
            using (var db = Open(cs))
            {
                Assert.That(await db.Users.Where(u => u.Id == disabledId || u.Id == inactiveId)
                    .CountAsync(u => u.ActiveSessionStamp != null), Is.Zero);
                Assert.That(await db.Users.Where(u => u.Id == transferId).Select(u => u.ActiveSessionStamp).SingleAsync(), Is.EqualTo(originalSession));
                var transfers = await db.LoginTransferRequests.Where(r => r.UserId == transferId)
                    .Select(r => r.Status).ToListAsync();
                Assert.That(transfers.Count, Is.EqualTo(repeatedDenials));
                Assert.That(transfers.Count(x => x == LoginTransferStatus.Pending), Is.EqualTo(1));
                Assert.That(transfers.Count(x => x == LoginTransferStatus.Expired), Is.EqualTo(repeatedDenials - 1));
                TestContext.WriteLine("Proof-denial transfer rows: total={0}, pending=1, superseded={1}, original-session-preserved=true",
                    transfers.Count, repeatedDenials - 1);
            }

            // Correct proof completion releases work, but wrong and unknown requests are
            // charged the same and stop at the existing pair ceiling. The messages stay
            // identical even after the ceiling prevents any further actual password work.
            foreach (var invalid in new[] { new { Kind="known-wrong", UserId=wrongId, Name="audit-denial-wrong" },
                new { Kind="unknown", UserId=0, Name="audit-denial-unknown" } })
            {
                string wrongPassword = Guid.NewGuid().ToString("N");
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                TimeSpan cpuBefore = System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime;
                for (int i = 0; i < LocalLoginThrottle.PairLimit + 1; i++)
                {
                    string alias = invalid.UserId != 0 && i % 2 != 0 ? invalid.Name + "@example.test" : invalid.Name;
                    var result = await SignIn(cs, alias, wrongPassword, sharedPeer);
                    Assert.That(result.IsSuccess, Is.False);
                    Assert.That(result.Message, Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
                }
                stopwatch.Stop();
                double cpuMs = (System.Diagnostics.Process.GetCurrentProcess().TotalProcessorTime - cpuBefore).TotalMilliseconds;
                int[] counts = await DeniedProofBucketCounts(cs, invalid.UserId, invalid.Name, sharedPeer);
                Assert.That(counts.Take(2), Is.EqualTo(new[] { LocalLoginThrottle.PairLimit, LocalLoginThrottle.PairLimit }));
                TestContext.WriteLine("Proof-control {0}: attempts={1}, account/pair/network/burst={2}, elapsed-ms={3}, test-process-cpu-ms={4:F0}",
                    invalid.Kind, LocalLoginThrottle.PairLimit + 1, string.Join(",", counts), stopwatch.ElapsedMilliseconds, cpuMs);
            }
            var healthyResult = await SignIn(cs, "audit-denial-healthy", secret, sharedPeer);
            var independentResult = await SignIn(cs, "audit-denial-independent", secret, differentSchoolPeer);
            Assert.That(healthyResult.IsSuccess, Is.True);
            Assert.That(independentResult.IsSuccess, Is.True);
            Assert.That((await DeniedProofBucketCounts(cs, healthyId, "audit-denial-healthy", sharedPeer)).Take(2), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(await DeniedProofBucketCounts(cs, independentId, "audit-denial-independent", differentSchoolPeer), Is.EqualTo(new[] { 0, 0, 0, 0 }));

            // Current legitimate recovery behavior: activation endpoint with new random
            // password unlocks sign-in immediately; an account re-enabled by authorized
            // admin likewise. Existing transfer approval and consumption state machine
            // can finish without another password proof; use the real domain routines
            // directly to avoid any external notifications from a test.
            using (var db = Open(cs))
            {
                var session = new TestSession();
                var activation = await new AccountOrchestratorService(db, session, new AuthProviderFactory(), new AuthVerificationService(db, session))
                    .ActivateImportedAccountAsync(new ActivateAccountViewModel
                    { Username = "audit-denial-unactivated", ActivationCode = activationCode, NewPassword = activatedPassword, ConfirmPassword = activatedPassword });
                Assert.That(activation.IsSuccess, Is.True);
                var reenabled = await db.Users.SingleAsync(u => u.Id == disabledId);
                reenabled.IsActive = true;
                await db.SaveChangesAsync();
            }
            Assert.That((await SignIn(cs, "audit-denial-unactivated", activatedPassword, sharedPeer)).IsSuccess, Is.True);
            Assert.That((await SignIn(cs, "audit-denial-disabled", secret, sharedPeer)).IsSuccess, Is.True);
            using (var db = Open(cs))
            using (var transaction = db.Database.BeginTransaction())
            {
                var owner = await new LoginDeviceGuardService(db).LockUserAsync(transferId);
                var pending = await db.LoginTransferRequests.SingleAsync(r => r.UserId == transferId && r.Status == LoginTransferStatus.Pending);
                DateTime now = DateTime.UtcNow;
                Assert.That(LoginDeviceGuardService.TryDecide(pending, owner, now, true, owner.Id), Is.True);
                Assert.That(LoginDeviceGuardService.TryConsume(pending, owner, now), Is.True);
                Assert.That(owner.ActiveSessionStamp, Is.Not.EqualTo(originalSession));
                await db.SaveChangesAsync();
                transaction.Commit();
            }
            TestContext.WriteLine("Proof-recovery: second school success=true, same-NAT healthy=true, activation sign-in=true, reenable sign-in=true, domain transfer consume=true");
        }

        private static async Task<int[]> DeniedProofBucketCounts(string cs, int userId, string name, string peer)
        {
            using (var db = Open(cs))
            {
                var counts = new List<int>();
                foreach (var key in LocalLoginThrottle.BucketKeys(userId, name, peer))
                    counts.Add(await db.Database.SqlQuery<int>("SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0),0)", key).SingleAsync());
                return counts.ToArray();
            }
        }

        private static async Task<model_Result<UserSessionModel>> SignIn(string cs, string name, string password, string peer)
        {
            using (var db = Open(cs))
            {
                var session = new TestSession();
                return await new AccountOrchestratorService(db, session, new AuthProviderFactory(), new AuthVerificationService(db, session))
                    .SignInLocalAsync(new LoginViewModel { UsernameOrEmail = name, Password = password },
                        new LoginDeviceAttempt { IpAddress = peer });
            }
        }

        [Test]
        public async Task SqlAuthorizationMatrixAppliesSchoolClassSubjectOwnerAndHistoricalScope()
        {
            string cs = LocalConnection("_Scope");
            Migrator(cs).Update();
            UserSessionModel teacher, student, otherStudent, otherTeacher, schoolAdmin, sysAdmin, orphanTeacher;
            int ownClass, unassignedClass, archivedClass, crossClass, alternateClass, primary, alternate;
            int ownAttempt, sameSchoolDeniedAttempt, otherAttempt, archivedAttempt, wrongSubjectAttempt;
            int questionId, teacherAssignmentId;
            using (var db = Open(cs))
            {
                var school = await db.Schools.SingleAsync();
                var another = new School { SchoolCode = "AUDIT-S2", SchoolName = "Synthetic second school" };
                db.Schools.Add(another);
                var subject = await db.Subjects.FirstAsync();
                var secondSubject = new Subject { SubjectCode = "AUDIT-S2", SubjectName = "Synthetic subject" };
                db.Subjects.Add(secondSubject);
                await db.SaveChangesAsync();
                primary = subject.Id; alternate = secondSubject.Id;
                var one = NewClass(school.Id, "Audit own");
                var unassigned = NewClass(school.Id, "Audit unassigned");
                var archived = NewClass(school.Id, "Audit archived", active: false);
                var cross = NewClass(another.Id, "Audit cross");
                var extra = NewClass(school.Id, "Audit secondary");
                db.Classes.AddRange(new[] { one, unassigned, archived, cross, extra });
                await db.SaveChangesAsync();
                ownClass = one.Id; unassignedClass = unassigned.Id; archivedClass = archived.Id; crossClass = cross.Id; alternateClass = extra.Id;
                var teacherUser = NewTeacher(school.Id, primary, "audit-teacher");
                var otherTeacherUser = NewTeacher(another.Id, primary, "audit-other-teacher");
                var ownerUser = NewStudent(one, "audit-owner");
                var unassignedUser = NewStudent(unassigned, "audit-unassigned");
                var archivedUser = NewStudent(archived, "audit-archived");
                var otherUser = NewStudent(cross, "audit-cross");
                db.Users.AddRange(new[] { teacherUser, otherTeacherUser, ownerUser, unassignedUser, archivedUser, otherUser });
                await db.SaveChangesAsync();
                teacher = Session(teacherUser); otherTeacher = Session(otherTeacherUser);
                student = Session(ownerUser); otherStudent = Session(otherUser);
                schoolAdmin = new UserSessionModel { Role = UserRole.Admin, SchoolId = school.Id };
                sysAdmin = new UserSessionModel { Role = UserRole.Admin };
                orphanTeacher = new UserSessionModel { Role = UserRole.Teacher, UserId = teacher.UserId, SubjectId = primary };
                var assignment = Assign(teacherUser.Id, one, primary);
                db.TeacherClassAssignments.AddRange(new[]
                {
                    assignment, Assign(teacherUser.Id, archived, primary), Assign(teacherUser.Id, extra, alternate),
                    // An inconsistent cross-school assignment must not widen access.
                    Assign(teacherUser.Id, cross, primary), Assign(otherTeacherUser.Id, cross, primary)
                });
                await db.SaveChangesAsync();
                teacherAssignmentId = assignment.Id;
                var exam = NewExam(school.Id, primary, teacherUser.Id, "Scope primary");
                var wrongSubject = NewExam(school.Id, alternate, teacherUser.Id, "Scope alternate");
                var outside = NewExam(another.Id, primary, otherTeacherUser.Id, "Scope outside");
                db.Exams.AddRange(new[] { exam, wrongSubject, outside });
                await db.SaveChangesAsync();
                var a1 = NewAttempt(exam.Id, ownerUser);
                var a2 = NewAttempt(exam.Id, unassignedUser);
                var a3 = NewAttempt(outside.Id, otherUser);
                var a4 = NewAttempt(exam.Id, archivedUser);
                var a5 = NewAttempt(wrongSubject.Id, ownerUser);
                db.ExamAttempts.AddRange(new[] { a1, a2, a3, a4, a5 });
                await db.SaveChangesAsync();
                ownAttempt = a1.Id; sameSchoolDeniedAttempt = a2.Id; otherAttempt = a3.Id; archivedAttempt = a4.Id; wrongSubjectAttempt = a5.Id;
                var question = await db.Questions.FirstAsync(q => q.QuestionType != QuestionType.CloudPractice);
                questionId = question.Id;
                foreach (var a in new[] { a1, a2, a3, a4, a5 })
                    db.ExamAttemptAnswers.Add(new ExamAttemptAnswer
                    {
                        AttemptId = a.Id, QuestionId = question.Id, MaxScoreAtStart = 10m,
                        QuestionTypeAtStart = question.QuestionType, ContentHtmlAtStart = question.ContentHtml,
                        OptionsJsonAtStart = question.OptionsJson, AnswerKeyJsonAtStart = question.AnswerKeyJson
                    });
                // No remote file access: authorized/denied file routes exercise the SQL byte branch.
                db.ExamPracticeArtifacts.Add(new ExamPracticeArtifact
                {
                    AttemptId = a1.Id, QuestionId = question.Id, StudentId = ownerUser.Id,
                    SchoolId = school.Id, AppType = WorkspaceAppType.DrawIO, Content = new byte[] { 1, 2, 3 },
                    ContentType = "image/png", CapturedAt = DateTime.Now, CaptureError = "Fake provider path: " + Sentinel
                });
                await db.SaveChangesAsync();
            }
            using (var db = Open(cs))
            {
                var access = new AccessScopeService(db);
                Assert.That(await access.GetAccessibleClassIdsAsync(teacher, subjectId: primary), Is.EquivalentTo(new[] { ownClass }));
                Assert.That(await access.GetAccessibleClassIdsAsync(teacher, includeArchivedClasses: true, subjectId: primary), Is.EquivalentTo(new[] { ownClass, archivedClass }));
                Assert.That(await access.GetAccessibleClassIdsAsync(teacher, subjectId: alternate), Is.EquivalentTo(new[] { alternateClass }));
                Assert.That(await access.CanAccessClassAsync(teacher, crossClass, true, primary), Is.False);
                Assert.That(await access.CanAccessClassAsync(teacher, unassignedClass, true, primary), Is.False);
                Assert.That(await access.CanAccessClassAsync(orphanTeacher, ownClass, true, primary), Is.False);
                Assert.That(await access.CanAccessStudentAsync(teacher, otherStudent.UserId), Is.False);
                Assert.That(await access.CanAccessStudentAsync(student, student.UserId), Is.True);
                Assert.That(await access.CanAccessStudentAsync(student, otherStudent.UserId), Is.False);
                Assert.That(await access.CanAccessStudentAsync(schoolAdmin, student.UserId), Is.False);
                var service = Workflow(db);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, student, false)).IsSuccess, Is.True);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, teacher, false)).IsSuccess, Is.True);
                Assert.That((await service.GetAttemptResultAsync(archivedAttempt, teacher, false)).IsSuccess, Is.True);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, otherStudent, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(otherAttempt, teacher, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(sameSchoolDeniedAttempt, teacher, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(wrongSubjectAttempt, teacher, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, otherTeacher, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(otherAttempt, schoolAdmin, false)).IsSuccess, Is.False);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, schoolAdmin, false)).IsSuccess, Is.True);
                Assert.That((await service.GetAttemptResultAsync(otherAttempt, sysAdmin, false)).IsSuccess, Is.True);
                Assert.That((await service.GetPracticeArtifactAsync(ownAttempt, questionId, student)).Data.Content, Is.EqualTo(new byte[] { 1, 2, 3 }));
                Assert.That((await service.GetPracticeArtifactAsync(ownAttempt, questionId, otherStudent)).IsSuccess, Is.False);
                Assert.That((await service.GetPracticeArtifactAsync(ownAttempt, questionId, otherTeacher)).IsSuccess, Is.False);
                Assert.That((await service.GetPracticeArtifactAsync(ownAttempt, questionId, schoolAdmin)).IsSuccess, Is.False);
                var input = new ExamAttemptGradeInputModel { AttemptId = ownAttempt, Score = "4" };
                Assert.That((await service.GradeAttemptAsync(input, otherTeacher)).IsSuccess, Is.False);
                Assert.That((await service.GradeAttemptAsync(input, schoolAdmin)).IsSuccess, Is.False);
                Assert.That((await service.GradeAttemptAsync(input, student)).IsSuccess, Is.False);
                Assert.That(await db.ExamAttempts.Where(a => a.Id == ownAttempt).Select(a => a.TotalScore).SingleAsync(), Is.Zero);
                Assert.That((await service.GradeAttemptAsync(input, teacher)).IsSuccess, Is.True);
                Assert.That(await db.ExamAttempts.Where(a => a.Id == ownAttempt).Select(a => a.TotalScore).SingleAsync(), Is.EqualTo(4m));
            }
            // Reassignment must take effect even while an authenticated teacher session exists.
            using (var db = Open(cs))
            {
                var assignment = await db.TeacherClassAssignments.SingleAsync(a => a.Id == teacherAssignmentId);
                assignment.IsActive = false;
                await db.SaveChangesAsync();
            }
            using (var db = Open(cs))
            {
                var service = Workflow(db);
                Assert.That((await service.GetAttemptResultAsync(ownAttempt, teacher, false)).IsSuccess, Is.False);
                Assert.That((await service.VoidAttemptAsync(new VoidExamAttemptInputModel { AttemptId = ownAttempt }, teacher)).IsSuccess, Is.False);
                Assert.That(await db.ExamAttempts.Where(a => a.Id == ownAttempt).Select(a => a.VoidedAtUtc).SingleAsync(), Is.Null);
                var projected = await db.ExamPracticeArtifacts.Where(a => a.AttemptId == ownAttempt)
                    .Select(ExamWorkflowService.ArtifactSummary).SingleAsync();
                Assert.That(projected.CaptureError, Is.EqualTo(SafeErrors.CaptureFailureNotice).And.Not.Contain(Sentinel));
                Assert.That(await db.ExamPracticeArtifacts.Where(a => a.AttemptId == ownAttempt).Select(a => a.CaptureError).SingleAsync(),
                    Does.Contain(Sentinel), "Do not mutate historical evidence when redacting it at projection.");
            }
        }

        private static SchoolClass NewClass(int school, string name, bool active = true) => new SchoolClass
        { SchoolId = school, ClassName = name, Grade = GradeLevel.Grade6, SchoolYear = active ? "2026-2027" : "2025-2026", IsActive = active };
        private static AppUser NewStudent(SchoolClass cls, string name) => new AppUser
        { Username = name, FullName = name, Email = name + "@example.test", Role = UserRole.Student, SchoolId = cls.SchoolId, ClassId = cls.Id };
        private static AppUser NewTeacher(int school, int subject, string name) => new AppUser
        { Username = name, FullName = name, Email = name + "@example.test", Role = UserRole.Teacher, SchoolId = school, SubjectId = subject };
        private static TeacherClassAssignment Assign(int teacher, SchoolClass cls, int subject) => new TeacherClassAssignment
        { TeacherId = teacher, ClassId = cls.Id, SubjectId = subject, SchoolYear = cls.SchoolYear };
        private static Exam NewExam(int school, int subject, int teacher, string title) => new Exam
        { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6, Title = title, AllowStudentViewResult = true, IsPublished = true };
        private static ExamAttempt NewAttempt(int exam, AppUser student) => new ExamAttempt
        { ExamId = exam, StudentId = student.Id, ClassId = student.ClassId, ExpiresAt = DateTime.Now, SubmitTime = DateTime.Now, Status = ExamAttemptStatus.Submitted };
        private static UserSessionModel Session(AppUser user) => new UserSessionModel
        { UserId = user.Id, Role = user.Role, Username = user.Username, SchoolId = user.SchoolId, ClassId = user.ClassId, SubjectId = user.SubjectId, Grade = GradeLevel.Grade6 };
        private static ExamWorkflowService Workflow(ItExamDbContext db) =>
            new ExamWorkflowService(db, new AuthVerificationService(db, new TestSession()), new QuestionStrategyFactory());
        private static ItExamDbContext Open(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }
        private static DbMigrator Migrator(string cs) =>
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient") });

        private static void SqlExecute(string cs, string sql)
        {
            using (var connection = new SqlConnection(cs))
            using (var command = new SqlCommand(sql, connection))
            {
                connection.Open();
                command.ExecuteNonQuery();
            }
        }

        private static int SqlInt(string cs, string sql)
        {
            using (var connection = new SqlConnection(cs))
            using (var command = new SqlCommand(sql, connection))
            {
                connection.Open();
                return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }
        }

        private static string LocalConnection(string suffix)
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_SECURITY_TEST_SQL for a fresh private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += suffix;
            return sql.ConnectionString;
        }

        private sealed class TestSession : ISessionHelper
        {
            private UserSessionModel _value;
            public UserSessionModel GetCurrentSession() => _value;
            public void SetSession(UserSessionModel session) => _value = session;
            public void SetAuthCookie(UserSessionModel session) { }
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) { }
            public void ClearSession() => _value = null;
        }

        private sealed class FixtureController : Controller { }
        private sealed class FakeHttpContext : HttpContextBase
        {
            private readonly FakeRequest _request;
            internal FakeResponse FixtureResponse { get; } = new FakeResponse();
            internal FakeHttpContext(bool json) { _request = new FakeRequest(json); }
            public override HttpRequestBase Request => _request;
            public override HttpResponseBase Response => FixtureResponse;
        }
        private sealed class FakeRequest : HttpRequestBase
        {
            internal FakeRequest(bool json) { if (json) Headers["X-Requested-With"] = "XMLHttpRequest"; }
            public override NameValueCollection Headers { get; } = new NameValueCollection();
            public override string[] AcceptTypes => new[] { "text/html" };
            public override string ContentType => "application/x-www-form-urlencoded";
        }
        private sealed class FakeResponse : HttpResponseBase
        {
            public override NameValueCollection Headers { get; } = new NameValueCollection();
            internal FakeCache FixtureCache { get; } = new FakeCache();
            public override HttpCachePolicyBase Cache => FixtureCache;
            public override int StatusCode { get; set; }
            public override bool TrySkipIisCustomErrors { get; set; }
            public override bool SuppressFormsAuthenticationRedirect { get; set; }
            public override void Clear() { }
        }
        private sealed class FakeCache : HttpCachePolicyBase
        {
            internal bool NoStore;
            public override void SetNoStore() => NoStore = true;
            public override void SetCacheability(HttpCacheability cacheability) { }
        }
    }
}
