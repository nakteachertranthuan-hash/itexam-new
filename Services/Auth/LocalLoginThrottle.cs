using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Data;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Local-password throttling shared by all worker processes through SQL. Reserve before
    /// the expensive password proof; return the reservation only after a successful proof.
    /// Fixed windows are anchored per bucket, not extended by rejected attempts. Long network
    /// suspicion tightens a short burst limit rather than locking a whole shared NAT for five minutes.
    /// </summary>
    internal sealed class LocalLoginThrottle
    {
        internal const int PairLimit = 8;
        internal const int AccountLimit = 30;
        internal const int NetworkSuspicionThreshold = 300; // aggregate failures/in-flight, not a blanket lock
        internal const int NetworkBurstLimit = 300; // normal school NAT can admit a large concurrent login burst
        internal const int SuspiciousBurstLimit = 15;
        internal const int SuspiciousPairLimit = 2;
        internal const int WindowSeconds = 5 * 60;
        internal const int BurstSeconds = 30;
        // Identical text for a bad proof and a blocked guess; never disclose account existence.
        internal const string InvalidCredentials = "Đăng nhập chưa thành công. Hãy kiểm tra thông tin hoặc thử lại sau vài phút.";
        internal const string RejectedMessage = InvalidCredentials;
        // This is intentionally not a credential. Same legacy work factor for an unknown/no-password account.
        internal const string DummyHash = "10000.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

        // The lock order is network aggregate, burst, account, pair, in every reservation/release. SQL application
        // locks are transaction-scoped and use only fixed-length, domain-separated digests.
        // No password hash computation or remote call occurs while these locks are held.
        internal const string ReserveSql = @"
IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) = 2
BEGIN
    RAISERROR('Local login throttle requires an autonomous SQL batch.',16,1);
    RETURN;
END;
IF OBJECT_ID(N'dbo.LocalLoginThrottleBuckets', N'U') IS NULL
BEGIN
    RAISERROR('Local login throttle unavailable.',16,1);
    RETURN;
END;
DECLARE @restoreXactAbort bit = CASE WHEN (@@OPTIONS & 16384)=0 THEN 1 ELSE 0 END;
DECLARE @restoreNoCount bit = CASE WHEN (@@OPTIONS & 512)=0 THEN 1 ELSE 0 END;
DECLARE @reserved TABLE (BucketKey char(64) NOT NULL PRIMARY KEY,
    ExpiresAtUtc datetime2(3) NOT NULL, LockOrder int NOT NULL);
BEGIN TRY
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
DECLARE @now datetime2(3) = SYSUTCDATETIME(), @lockResult int;
DECLARE @resource nvarchar(255);
SET @resource = N'ITExam.LocalLogin.' + @network;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @burst;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @account;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @pair;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;

-- Refresh the clock after lock acquisition. Never prolong a blocked window.
SET @now = SYSUTCDATETIME();
DECLARE @suspicious bit = 0;
IF EXISTS(SELECT 1 FROM dbo.LocalLoginThrottleBuckets
    WHERE BucketKey=@network AND ExpiresAtUtc>@now AND AttemptCount>=@networkSuspicionThreshold)
    SET @suspicious = 1;
-- No long aggregate deny. Suspicious-mode failed proofs are limited over the short
-- burst window and a stricter account+peer bucket. This applies to known and
-- unknown identifiers alike. A good proof immediately returns its own slot.
DECLARE @limits TABLE (BucketKey char(64) NOT NULL PRIMARY KEY, Ceiling int NOT NULL,
    WindowSeconds int NOT NULL, LockOrder int NOT NULL);
INSERT @limits VALUES
    (@network,2147483647,@windowSeconds,0),
    (@burst,CASE WHEN @suspicious=1 THEN @suspiciousBurstLimit ELSE @burstLimit END,@burstSeconds,1),
    (@account,@accountLimit,@windowSeconds,2),
    (@pair,CASE WHEN @suspicious=1 THEN @suspiciousPairLimit ELSE @pairLimit END,@windowSeconds,3);
IF NOT EXISTS(SELECT 1 FROM dbo.LocalLoginThrottleBuckets b JOIN @limits l ON b.BucketKey=l.BucketKey
    WHERE b.ExpiresAtUtc>@now AND b.AttemptCount>=l.Ceiling)
BEGIN
    UPDATE b SET AttemptCount = CASE WHEN b.ExpiresAtUtc<=@now THEN 1 ELSE b.AttemptCount+1 END,
        ExpiresAtUtc = CASE WHEN b.ExpiresAtUtc<=@now THEN DATEADD(second,l.WindowSeconds,@now) ELSE b.ExpiresAtUtc END
    FROM dbo.LocalLoginThrottleBuckets b JOIN @limits l ON b.BucketKey=l.BucketKey;
    INSERT dbo.LocalLoginThrottleBuckets(BucketKey,ExpiresAtUtc,AttemptCount)
    SELECT l.BucketKey,DATEADD(second,l.WindowSeconds,@now),1 FROM @limits l
    WHERE NOT EXISTS(SELECT 1 FROM dbo.LocalLoginThrottleBuckets b WHERE b.BucketKey=l.BucketKey);
    INSERT @reserved(BucketKey,ExpiresAtUtc,LockOrder)
    SELECT b.BucketKey,b.ExpiresAtUtc,l.LockOrder FROM dbo.LocalLoginThrottleBuckets b
        JOIN @limits l ON b.BucketKey=l.BucketKey;
    IF (SELECT COUNT(*) FROM @reserved) <> 4
        THROW 51020, 'Local login throttle returned invalid reservation.', 1;
END;
-- Crucial: release all transaction applocks on the SQL server before producing any
-- result rows. Thread-pool/async EF continuations cannot delay committing the NAT lock.
COMMIT TRANSACTION;
IF @@TRANCOUNT <> 0 THROW 51020, 'Unexpected throttle transaction state.', 1;
IF @restoreXactAbort=1 SET XACT_ABORT OFF;
IF @restoreNoCount=1 SET NOCOUNT OFF;
SELECT BucketKey,ExpiresAtUtc,LockOrder,@now AS AdmittedAtUtc FROM @reserved ORDER BY LockOrder;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    IF @restoreXactAbort=1 SET XACT_ABORT OFF;
    IF @restoreNoCount=1 SET NOCOUNT OFF;
    THROW;
END CATCH;";

        // Generation-safe release after a correct password. A late completion must never
        // decrement a freshly reset bucket, and a success never clears other failures.
        private const string ReleasePrefix = @"
IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) = 2
BEGIN
    RAISERROR('Local login throttle requires an autonomous SQL batch.',16,1);
    RETURN;
END;
IF OBJECT_ID(N'dbo.LocalLoginThrottleBuckets', N'U') IS NULL
BEGIN
    RAISERROR('Local login throttle unavailable.',16,1);
    RETURN;
END;
DECLARE @restoreXactAbort bit = CASE WHEN (@@OPTIONS & 16384)=0 THEN 1 ELSE 0 END;
DECLARE @restoreNoCount bit = CASE WHEN (@@OPTIONS & 512)=0 THEN 1 ELSE 0 END;
BEGIN TRY
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
DECLARE @lockResult int, @resource nvarchar(255);
SET @resource = N'ITExam.LocalLogin.' + @key1;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @key2;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @key3;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
SET @resource = N'ITExam.LocalLogin.' + @key4;
EXEC @lockResult = sys.sp_getapplock @Resource=@resource, @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=3000;
IF @lockResult < 0 THROW 51020, 'Local login throttle unavailable.', 1;
";
        private const string ReleaseUpdate=@"UPDATE dbo.LocalLoginThrottleBuckets
SET AttemptCount=AttemptCount-1
WHERE AttemptCount>0 AND
((BucketKey=@key1 AND ExpiresAtUtc=@expiry1) OR
 (BucketKey=@key2 AND ExpiresAtUtc=@expiry2) OR
 (BucketKey=@key3 AND ExpiresAtUtc=@expiry3) OR
 (BucketKey=@key4 AND ExpiresAtUtc=@expiry4));
";
        private const string ReleaseCommit=@"COMMIT TRANSACTION;
IF @@TRANCOUNT <> 0 THROW 51020, 'Unexpected throttle transaction state.', 1;
IF @restoreXactAbort=1 SET XACT_ABORT OFF;
IF @restoreNoCount=1 SET NOCOUNT OFF;
";
        private const string ReleaseCatch=@"END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    IF @restoreXactAbort=1 SET XACT_ABORT OFF;
    IF @restoreNoCount=1 SET NOCOUNT OFF;
    THROW;
END CATCH;";

        internal const string ReleaseSql=ReleasePrefix+ReleaseUpdate+ReleaseCommit+ReleaseCatch;

        // Only the optional fresh-reservation path requires a positive accounting
        // acknowledgement for all four old generations. An old already-replaced
        // generation is a valid no-op ONLY after its own SQL expiry. A current
        // generation with no charge, or disappearance before expiry, is uncertain:
        // roll back the entire release and deny without retrying the decrement.
        internal const string ConfirmedUnusedRefundSql=ReleasePrefix+@"
DECLARE @refundNow datetime2(3)=SYSUTCDATETIME();
DECLARE @old TABLE(BucketKey char(64) NOT NULL PRIMARY KEY,ExpiresAtUtc datetime2(3) NOT NULL);
INSERT @old VALUES(@key1,@expiry1),(@key2,@expiry2),(@key3,@expiry3),(@key4,@expiry4);
IF EXISTS(SELECT 1 FROM @old o LEFT JOIN dbo.LocalLoginThrottleBuckets b ON b.BucketKey=o.BucketKey
    WHERE (b.ExpiresAtUtc=o.ExpiresAtUtc AND b.AttemptCount<=0) OR
          (o.ExpiresAtUtc>@refundNow AND (b.BucketKey IS NULL OR b.ExpiresAtUtc<>o.ExpiresAtUtc)))
    THROW 51020, 'Local login unused reservation unverifiable.', 1;
DECLARE @expectedRefund int=(SELECT COUNT(*) FROM @old o JOIN dbo.LocalLoginThrottleBuckets b
    ON b.BucketKey=o.BucketKey AND b.ExpiresAtUtc=o.ExpiresAtUtc AND b.AttemptCount>0);
"+ReleaseUpdate+@"IF @@ROWCOUNT<>@expectedRefund THROW 51020,'Local login unused reservation unverifiable.',1;
"+ReleaseCommit+@"SELECT CAST(1 AS bit);
"+ReleaseCatch;

        // Indexed expiry and a bounded amount of work outside the admission transaction.
        // READPAST skips locks on rows used by other login requests; do not touch active windows.
        private const string CleanupSql = @"
IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) = 2
BEGIN
    RAISERROR('Local login throttle cleanup requires autocommit.',16,1);
    RETURN;
END;
DELETE TOP(32) FROM dbo.LocalLoginThrottleBuckets WITH (READPAST,READCOMMITTEDLOCK)
WHERE ExpiresAtUtc < DATEADD(hour,-1,SYSUTCDATETIME());";

        private readonly ItExamDbContext _db;
        internal bool LastReservationCleanupSucceeded { get; private set; }
        internal LocalLoginThrottle(ItExamDbContext db) { _db = db; }

        internal sealed class Reservation
        {
            public string BucketKey { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
            public DateTime AdmittedAtUtc { get; set; }
            public int LockOrder { get; set; }
        }

        // Derive the budget exclusively from SQL-clock timestamps, then subtract full
        // monotonic elapsed time from before reservation issuance through proof admission.
        // The 1ms margin covers datetime2(3) timestamp rounding. This can err early,
        // never extend a generation on a slow/fast application host clock.
        internal static TimeSpan RemainingProofBudget(List<Reservation> rows, TimeSpan elapsed)
        {
            if (rows == null || rows.Count != 4 || elapsed < TimeSpan.Zero ||
                rows[0].AdmittedAtUtc == default(DateTime) ||
                rows.Any(r => r.AdmittedAtUtc != rows[0].AdmittedAtUtc))
                return TimeSpan.Zero;
            var ttl = rows.Min(r => r.ExpiresAtUtc) - rows[0].AdmittedAtUtc;
            if (ttl <= TimeSpan.FromMilliseconds(1) || elapsed >= ttl - TimeSpan.FromMilliseconds(1))
                return TimeSpan.Zero;
            return ttl - elapsed - TimeSpan.FromMilliseconds(1);
        }

        internal static string CanonicalPeer(string peer)
        {
            // Only the transport peer, not arbitrary X-Forwarded-For headers.
            if (string.IsNullOrWhiteSpace(peer) || !IPAddress.TryParse(peer, out var address))
                return "unknown";
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                // /64 avoids bypass by rotating IPv6 privacy addresses on one network.
                byte[] bytes = address.GetAddressBytes();
                Array.Clear(bytes, 8, 8);
                return new IPAddress(bytes).ToString();
            }
            return address.ToString();
        }

        internal static string[] BucketKeys(int userId, string normalizedIdentifier, string peer)
        {
            string identity = userId > 0
                ? "id:" + userId.ToString(CultureInfo.InvariantCulture)
                : "name:" + (normalizedIdentifier ?? "").Trim().ToLowerInvariant();
            string network = CanonicalPeer(peer);
            return new[] { Digest("account", identity), Digest("pair", identity + "|" + network),
                Digest("network", network), Digest("network-burst", network) };
        }

        private static string Digest(string domain, string value)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(domain + ":" + value))).Replace("-", "");
        }

        private static SqlParameter KeyParameter(string name, string value) =>
            new SqlParameter(name, SqlDbType.Char, 64) { Value = value };
        private static SqlParameter ExpiryParameter(string name, DateTime value) =>
            new SqlParameter(name, SqlDbType.DateTime2) { Scale = 3, Value = value };

        internal static SqlParameter[] ReserveParameters(int userId, string identifier, string peer)
        {
            var keys = BucketKeys(userId, identifier, peer);
            return new[]
            {
                KeyParameter("@account", keys[0]), KeyParameter("@pair", keys[1]),
                KeyParameter("@network", keys[2]), KeyParameter("@burst", keys[3]),
                new SqlParameter("@accountLimit", AccountLimit), new SqlParameter("@pairLimit", PairLimit),
                new SqlParameter("@networkSuspicionThreshold", NetworkSuspicionThreshold),
                new SqlParameter("@burstLimit", NetworkBurstLimit), new SqlParameter("@suspiciousBurstLimit", SuspiciousBurstLimit),
                new SqlParameter("@suspiciousPairLimit", SuspiciousPairLimit),
                new SqlParameter("@windowSeconds", WindowSeconds), new SqlParameter("@burstSeconds", BurstSeconds)
            };
        }

        internal static SqlParameter[] ReleaseParameters(List<Reservation> rows) => new[]
        {
            KeyParameter("@key1", rows[0].BucketKey), ExpiryParameter("@expiry1", rows[0].ExpiresAtUtc),
            KeyParameter("@key2", rows[1].BucketKey), ExpiryParameter("@expiry2", rows[1].ExpiresAtUtc),
            KeyParameter("@key3", rows[2].BucketKey), ExpiryParameter("@expiry3", rows[2].ExpiresAtUtc),
            KeyParameter("@key4", rows[3].BucketKey), ExpiryParameter("@expiry4", rows[3].ExpiresAtUtc)
        };

        private void EnsureOwnConnection()
        {
            // Account entry points use an EF-managed connection. Do not modify or close a
            // caller-owned open session: hard client attention skips SQL TRY/CATCH and can
            // leave changed SET options until the owned connection is returned to the pool.
            if (System.Transactions.Transaction.Current != null ||
                _db.Database.CurrentTransaction != null || _db.Database.Connection.State != ConnectionState.Closed)
                throw new InvalidOperationException("Local login throttle requires an autonomous SQL batch.");
        }

        private void EndOwnedConnection()
        {
            // EF normally closes a connection it opened. If a canceled command leaves it
            // open/broken, close only the connection which was closed on our entry.
            if (_db.Database.Connection.State == ConnectionState.Closed) return;
            _db.Database.Connection.Close();
        }

        internal async Task<List<Reservation>> TryReserveAsync(int userId, string identifier, string peer)
        {
            LastReservationCleanupSucceeded=false;
            EnsureOwnConnection();
            List<Reservation> rows;
            int? priorTimeout = _db.Database.CommandTimeout;
            _db.Database.CommandTimeout = 15;
            try
            {
                // EF raw SqlQuery does not ensure a client transaction. The SQL batch
                // commits before SELECT; it also independently rejects ambient enlistment.
                rows = await _db.Database.SqlQuery<Reservation>(ReserveSql, ReserveParameters(userId, identifier, peer))
                    .ToListAsync();
                if (rows.Count != 0 && (rows.Count != 4 || !rows.Select(r => r.LockOrder).SequenceEqual(new[] { 0, 1, 2, 3 })))
                    throw new InvalidOperationException("Unexpected local login reservation count/order.");
            }
            finally
            {
                _db.Database.CommandTimeout = priorTimeout;
                EndOwnedConnection();
            }
            // Failed cleanup cannot permit more guesses. It is intentionally best-effort;
            // at most 32 expired rows are removed per request, even for blocked requests.
            try
            {
                _db.Database.CommandTimeout = 2;
                await _db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction, CleanupSql);
                LastReservationCleanupSucceeded=true;
            }
            catch (Exception ex)
            {
                SafeErrors.Report(ex, "LocalLoginThrottle.Cleanup");
            }
            finally
            {
                _db.Database.CommandTimeout = priorTimeout;
                try { EndOwnedConnection(); }
                catch (Exception ex) { LastReservationCleanupSucceeded=false; SafeErrors.Report(ex, "LocalLoginThrottle.CleanupConnection"); }
            }
            return rows.Count == 4 ? rows : null;
        }

        internal Task ReleaseVerifiedAsync(List<Reservation> rows) =>
            ReleaseReservationAsync(rows, "LocalLoginThrottle.Release");

        // A resource-denied request that never started ANY password proof returns
        // only its own reservation, not another request's failure count. The
        // caller chooses one mutually exclusive release path in finally.
        internal Task<bool> ReleaseUnusedReservationAsync(List<Reservation> rows) =>
            ReleaseReservationAsync(rows, "LocalLoginThrottle.ReleaseUnused");

        private async Task<bool> ReleaseReservationAsync(List<Reservation> rows, string stage)
        {
            if (rows == null || rows.Count != 4 || !rows.Select(r => r.LockOrder).SequenceEqual(new[] { 0, 1, 2, 3 })) return false;
            int? priorTimeout = _db.Database.CommandTimeout;
            bool ownsConnection = false, completed=false;
            try
            {
                EnsureOwnConnection();
                ownsConnection = true;
                _db.Database.CommandTimeout = 15;
                // The same ordered SQL app locks and per-row generations apply on
                // release. The autonomous batch commits before EF's continuation.
                // Never retry an uncertain decrement: a failed acknowledgment leaves
                // a conservative charge or one successful release, not a double decrement.
                await _db.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction,
                    ReleaseSql, ReleaseParameters(rows));
                completed=true;
            }
            catch (Exception ex)
            {
                // The failed decrement remains a counted attempt, never a security bypass.
                SafeErrors.Report(ex, stage);
            }
            finally
            {
                _db.Database.CommandTimeout = priorTimeout;
                if (ownsConnection)
                {
                    try { EndOwnedConnection(); }
                    catch (Exception ex) { completed=false; SafeErrors.Report(ex, stage + "Connection"); }
                }
            }
            // Only an acknowledged autonomous commit and owned connection cleanup
            // are sufficient to authorize a fresh unused-generation reservation.
            return completed;
        }

        internal async Task<bool> ConfirmUnusedRefundForRolloverAsync(List<Reservation> rows)
        {
            if(rows==null || rows.Count!=4 || !rows.Select(r=>r.LockOrder).SequenceEqual(new[]{0,1,2,3})) return false;
            bool owns=false,completed=false;
            int? priorTimeout=_db.Database.CommandTimeout;
            try
            {
                EnsureOwnConnection();
                owns=true;
                _db.Database.CommandTimeout=15;
                completed=await _db.Database.SqlQuery<bool>(ConfirmedUnusedRefundSql,ReleaseParameters(rows)).SingleAsync();
            }
            catch(Exception ex) { SafeErrors.Report(ex,"LocalLoginThrottle.ConfirmUnusedRefund"); }
            finally
            {
                _db.Database.CommandTimeout=priorTimeout;
                if(owns)
                {
                    try { EndOwnedConnection(); }
                    catch(Exception ex) { completed=false;SafeErrors.Report(ex,"LocalLoginThrottle.ConfirmUnusedRefundConnection"); }
                }
            }
            return completed;
        }

        // Read the SQL clock, not the app host clock. The caller has already
        // received an acknowledged exact-generation unused refund. Wait once if
        // conservative monotonic arithmetic expired a few ms early; then recheck
        // actual expiry. No SQL/CPU permit or transaction spans the delay.
        internal const string GenerationRemainingSql=@"
IF @@TRANCOUNT <> 0 OR (@@OPTIONS & 2) = 2
BEGIN
    RAISERROR('Local login expiry proof requires an autonomous SQL query.',16,1);
    RETURN;
END;
DECLARE @now datetime2(3)=SYSUTCDATETIME();
SELECT CASE WHEN @now>=@expiry THEN 0 ELSE DATEDIFF(millisecond,@now,@expiry)+1 END;";

        internal async Task<bool> ConfirmExpiredGenerationAsync(List<Reservation> rows,
            Stopwatch overall,TimeSpan outerDeadline,CancellationToken cancellation)
        {
            if(rows==null || rows.Count!=4 || overall==null ||
                rows[0].AdmittedAtUtc==default(DateTime) ||
                rows.Any(r=>r.AdmittedAtUtc!=rows[0].AdmittedAtUtc || r.ExpiresAtUtc<=r.AdmittedAtUtc))
                return false;
            DateTime expiry=rows.Min(r=>r.ExpiresAtUtc);
            for(int read=0;read<2;read++)
            {
                if(cancellation.IsCancellationRequested || overall.Elapsed>=outerDeadline) return false;
                int remaining;
                bool owns=false,completed=false;
                int? priorTimeout=_db.Database.CommandTimeout;
                try
                {
                    EnsureOwnConnection();
                    owns=true;
                    _db.Database.CommandTimeout=2;
                    remaining=await _db.Database.SqlQuery<int>(GenerationRemainingSql,ExpiryParameter("@expiry",expiry)).SingleAsync();
                    completed=true;
                }
                catch(Exception ex)
                {
                    SafeErrors.Report(ex,"LocalLoginThrottle.ConfirmExpired");
                    return false;
                }
                finally
                {
                    _db.Database.CommandTimeout=priorTimeout;
                    if(owns)
                    {
                        try { EndOwnedConnection(); }
                        catch(Exception ex) { completed=false;SafeErrors.Report(ex,"LocalLoginThrottle.ConfirmExpiredConnection"); }
                    }
                }
                if(!completed || cancellation.IsCancellationRequested || overall.Elapsed>=outerDeadline) return false;
                if(remaining==0) return true;
                if(read!=0 || remaining<0 || TimeSpan.FromMilliseconds(remaining)>=outerDeadline-overall.Elapsed) return false;
                try { await Task.Delay(remaining,cancellation); }
                catch(OperationCanceledException) { return false; }
            }
            return false;
        }
    }
}
