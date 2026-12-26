using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Data;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Local-password throttling shared by all worker processes through SQL. Reserve before
    /// the expensive password proof; return the reservation only after a successful proof.
    /// Fixed five-minute windows are anchored per bucket, not extended by rejected attempts.
    /// </summary>
    internal sealed class LocalLoginThrottle
    {
        internal const int PairLimit = 8;
        internal const int AccountLimit = 30;
        internal const int NetworkLimit = 300; // aggregate failures/in-flight only; large shared school NAT
        internal const int WindowMinutes = 5;
        internal const string RejectedMessage = "Đăng nhập chưa thành công. Vui lòng đợi vài phút và thử lại.";
        internal const string InvalidCredentials = "Tài khoản hoặc mật khẩu không chính xác.";
        // This is intentionally not a credential. Same legacy work factor for an unknown/no-password account.
        internal const string DummyHash = "10000.AAAAAAAAAAAAAAAAAAAAAA==.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

        // The lock order is network, account, pair, in every reservation. SQL application
        // locks are transaction-scoped and use only fixed-length, domain-separated digests.
        // No password hash computation or remote call occurs while these locks are held.
        private const string ReserveSql = @"
SET NOCOUNT ON;
DECLARE @now datetime2(3) = SYSUTCDATETIME(), @expires datetime2(3), @lockResult int;
DECLARE @resource nvarchar(255);
SET @resource = N'ITExam.LocalLogin.' + @network;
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
SET @expires = DATEADD(minute, @windowMinutes, @now);
DECLARE @limits TABLE (BucketKey char(64) NOT NULL PRIMARY KEY, Ceiling int NOT NULL);
INSERT @limits VALUES (@account,@accountLimit),(@pair,@pairLimit),(@network,@networkLimit);
IF EXISTS(SELECT 1 FROM dbo.LocalLoginThrottleBuckets b JOIN @limits l ON b.BucketKey=l.BucketKey
    WHERE b.ExpiresAtUtc>@now AND b.AttemptCount>=l.Ceiling)
BEGIN
    SELECT b.BucketKey,b.ExpiresAtUtc FROM dbo.LocalLoginThrottleBuckets b WHERE 1=0;
    RETURN;
END;
UPDATE b SET AttemptCount = CASE WHEN b.ExpiresAtUtc<=@now THEN 1 ELSE b.AttemptCount+1 END,
    ExpiresAtUtc = CASE WHEN b.ExpiresAtUtc<=@now THEN @expires ELSE b.ExpiresAtUtc END
FROM dbo.LocalLoginThrottleBuckets b JOIN @limits l ON b.BucketKey=l.BucketKey;
INSERT dbo.LocalLoginThrottleBuckets(BucketKey,ExpiresAtUtc,AttemptCount)
SELECT l.BucketKey,@expires,1 FROM @limits l
WHERE NOT EXISTS(SELECT 1 FROM dbo.LocalLoginThrottleBuckets b WHERE b.BucketKey=l.BucketKey);
SELECT b.BucketKey,b.ExpiresAtUtc FROM dbo.LocalLoginThrottleBuckets b JOIN @limits l ON b.BucketKey=l.BucketKey;";

        // Generation-safe release after a correct password. A late completion must never
        // decrement a freshly reset bucket, and a success never clears other failures.
        private const string ReleaseSql = @"
UPDATE dbo.LocalLoginThrottleBuckets
SET AttemptCount=AttemptCount-1
WHERE AttemptCount>0 AND
((BucketKey=@key1 AND ExpiresAtUtc=@expiry1) OR
 (BucketKey=@key2 AND ExpiresAtUtc=@expiry2) OR
 (BucketKey=@key3 AND ExpiresAtUtc=@expiry3));";

        // Indexed expiry and a bounded amount of work outside the admission transaction.
        // READPAST skips locks on rows used by other login requests; do not touch active windows.
        private const string CleanupSql = @"
DELETE TOP(32) FROM dbo.LocalLoginThrottleBuckets WITH (READPAST,READCOMMITTEDLOCK)
WHERE ExpiresAtUtc < DATEADD(hour,-1,SYSUTCDATETIME());";

        private readonly ItExamDbContext _db;
        internal LocalLoginThrottle(ItExamDbContext db) { _db = db; }

        internal sealed class Reservation
        {
            public string BucketKey { get; set; }
            public DateTime ExpiresAtUtc { get; set; }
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
            return new[] { Digest("account", identity), Digest("pair", identity + "|" + network), Digest("network", network) };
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

        internal async Task<List<Reservation>> TryReserveAsync(int userId, string identifier, string peer)
        {
            var keys = BucketKeys(userId, identifier, peer);
            List<Reservation> rows;
            using (var transaction = _db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                rows = await _db.Database.SqlQuery<Reservation>(ReserveSql,
                    KeyParameter("@account", keys[0]), KeyParameter("@pair", keys[1]), KeyParameter("@network", keys[2]),
                    new SqlParameter("@accountLimit", AccountLimit), new SqlParameter("@pairLimit", PairLimit),
                    new SqlParameter("@networkLimit", NetworkLimit), new SqlParameter("@windowMinutes", WindowMinutes))
                    .ToListAsync();
                if (rows.Count != 0 && rows.Count != 3)
                    throw new InvalidOperationException("Unexpected local login reservation count.");
                transaction.Commit();
            }
            // Failed cleanup cannot permit more guesses. It is intentionally best-effort;
            // at most 32 expired rows are removed per request, even for blocked requests.
            try
            {
                await _db.Database.ExecuteSqlCommandAsync(CleanupSql);
            }
            catch (Exception ex)
            {
                SafeErrors.Report(ex, "LocalLoginThrottle.Cleanup");
            }
            return rows.Count == 3 ? rows : null;
        }

        internal async Task ReleaseVerifiedAsync(List<Reservation> rows)
        {
            if (rows == null || rows.Count != 3) return;
            try
            {
                // This private method is invoked exactly once by the login orchestration.
                await _db.Database.ExecuteSqlCommandAsync(ReleaseSql,
                    KeyParameter("@key1", rows[0].BucketKey), ExpiryParameter("@expiry1", rows[0].ExpiresAtUtc),
                    KeyParameter("@key2", rows[1].BucketKey), ExpiryParameter("@expiry2", rows[1].ExpiresAtUtc),
                    KeyParameter("@key3", rows[2].BucketKey), ExpiryParameter("@expiry3", rows[2].ExpiresAtUtc));
            }
            catch (Exception ex)
            {
                // The failed decrement remains a counted attempt, never a security bypass.
                SafeErrors.Report(ex, "LocalLoginThrottle.Release");
            }
        }
    }
}
