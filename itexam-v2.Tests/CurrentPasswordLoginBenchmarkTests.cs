using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class CurrentPasswordLoginBenchmarkTests
    {
        [Test]
        public async Task ExistingPasswordSameNatBurstPreservesHashAndRateLimits()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty, "benchmark requires the isolated SQL CI connection");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_G3CurrentLogin";
            string cs = sql.ConnectionString;
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient")
            }).Update();

            Assert.That(LocalLoginThrottle.PairLimit,Is.EqualTo(5));
            Assert.That(LocalLoginThrottle.AccountLimit,Is.EqualTo(5));
            Assert.That(LocalLoginThrottle.WindowSeconds,Is.EqualTo(300));
            Assert.That(LocalLoginThrottle.SuspiciousPairLimit,Is.EqualTo(2));
            // Existing runtime exactly: no 600k/native helper or upgrade path.
            string password=Guid.NewGuid().ToString("N");
            string sampleHash=PasswordHasherHelper.HashPassword(password);
            Assert.That(sampleHash.StartsWith("10000.",StringComparison.Ordinal),Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword(password,sampleHash),Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword(password+"-wrong",sampleHash),Is.False);
            int attemptsBefore, answersBefore, transfersBefore;
            using (var db = Open(cs))
            {
                Assert.That(await db.Users.AnyAsync(u => u.Username.StartsWith("g3bench.")), Is.False,
                    "require a fresh disposable database");
                attemptsBefore = await db.ExamAttempts.CountAsync();
                answersBefore = await db.ExamAttemptAnswers.CountAsync();
                transfersBefore = await db.LoginTransferRequests.CountAsync();
            }

            foreach (int size in new[] { 30, 100, 150 })
            {
                string prefix = "g3bench." + size + ".";
                string peer = "192.0.2." + size;
                var users = await MakeUsers(cs, prefix, size, password);
                var requests = users.Select(user => new Request(user.Username,password,user.Id,"valid",null,user.SchoolId,user.ClassId)).ToArray();
                var samples = await Measure(cs, peer, requests, "same-NAT-valid-" + size);
                Assert.That(samples.Count(x => x.Admitted), Is.EqualTo(size), "all legitimate logins admitted at " + size);
                Assert.That(samples.All(x => x.SessionMatched && x.ReturnedUserId == x.Request.ExpectedId), Is.True);
                Assert.That(samples.All(x => x.Category == "success"), Is.True);

                using (var db = Open(cs))
                {
                    var persisted = await db.Users.AsNoTracking().Where(u => u.Username.StartsWith(prefix))
                        .Select(u => new { u.Id, u.PasswordHash, u.SecurityStamp, u.ActiveSessionStamp, u.ActiveSessionLastActivityAt })
                        .ToListAsync();
                    Assert.That(persisted.Count, Is.EqualTo(size));
                    Assert.That(persisted.All(u => u.ActiveSessionStamp == u.SecurityStamp &&
                        u.ActiveSessionLastActivityAt.HasValue && u.PasswordHash.StartsWith("10000.")), Is.True);
                    var original=users.ToDictionary(u=>u.Id,u=>u.PasswordHash);
                    Assert.That(persisted.All(u=>u.PasswordHash==original[u.Id]),Is.True,"existing salted hash bytes must remain unchanged");
                    Assert.That(HashAggregate(persisted.OrderBy(u=>u.Id).Select(u=>u.PasswordHash))==
                        HashAggregate(users.OrderBy(u=>u.Id).Select(u=>u.PasswordHash)),Is.True,"exact stored hash digest unchanged");
                    Assert.That(persisted.Select(u=>u.PasswordHash).Distinct().Count(),Is.EqualTo(size));
                    Assert.That(persisted.Select(u => u.SecurityStamp).Distinct().Count(), Is.EqualTo(size));
                    foreach (string key in LocalLoginThrottle.BucketKeys(0, "", peer).Skip(2))
                        Assert.That(await BucketCount(db, key), Is.Zero,
                            "valid proofs must release only their own shared network/burst reservations");
                    foreach (var user in users)
                        foreach (string key in LocalLoginThrottle.BucketKeys(user.Id, user.Username, peer).Take(2))
                            Assert.That(await BucketCount(db, key), Is.Zero);
                }
            }

            // Real admitted KDF work for known-wrong and unknown accounts from the
            // same NAT, interleaved with legitimate synthetic students. Pair/account
            // bucket cap must prevent extra work; no password/session mutation on
            // wrong, unknown or throttled attempts.
            string mixedPeer = "192.0.2.200";
            var mixedUsers = await MakeUsers(cs, "g3bench.mixed.", 31, password);
            var wrongUser = mixedUsers[0];
            var mixed = mixedUsers.Skip(1).Select(user => new Request(user.Username,password,user.Id,"valid",null,user.SchoolId,user.ClassId))
                .Concat(Enumerable.Range(0, 12).Select(_ => new Request(wrongUser.Username, "synthetic-wrong", wrongUser.Id, "wrong")))
                .Concat(Enumerable.Range(0, 12).Select(_ => new Request("g3bench.nonexistent", "synthetic-wrong", 0, "unknown")))
                .ToArray();
            var mixedSamples = await Measure(cs, mixedPeer, mixed, "same-NAT-mixed-valid-wrong-unknown");
            Assert.That(mixedSamples.Count(x => x.Request.Kind == "valid" && x.Admitted), Is.EqualTo(30));
            Assert.That(mixedSamples.Where(x => x.Request.Kind == "valid").All(x =>
                x.SessionMatched && x.ReturnedUserId == x.Request.ExpectedId), Is.True);
            foreach (string kind in new[] { "wrong", "unknown" })
            {
                var denied = mixedSamples.Where(x => x.Request.Kind == kind).ToArray();
                Assert.That(denied.All(x => !x.Admitted && !x.SessionStored), Is.True);
                // Invalid and throttled replies deliberately have one identical
                // external message. Count admitted expensive work through the
                // durable rate buckets, never by revealing an account oracle.
                Assert.That(denied.All(x => x.Category == "denied-generic"), Is.True, kind);
            }
            using (var db = Open(cs))
            {
                var wrong = await db.Users.AsNoTracking().SingleAsync(u => u.Id == wrongUser.Id);
                Assert.That(wrong.PasswordHash==wrongUser.PasswordHash,Is.True);
                Assert.That(wrong.ActiveSessionStamp, Is.Null);
                Assert.That(await db.Users.AnyAsync(u => u.Username == "g3bench.nonexistent"), Is.False);
                Assert.That(await BucketCount(db, LocalLoginThrottle.BucketKeys(wrongUser.Id, wrongUser.Username, mixedPeer)[1]),
                    Is.EqualTo(LocalLoginThrottle.PairLimit));
                Assert.That(await BucketCount(db, LocalLoginThrottle.BucketKeys(0, "g3bench.nonexistent", mixedPeer)[1]),
                    Is.EqualTo(LocalLoginThrottle.PairLimit));
                Assert.That(await BucketCount(db, LocalLoginThrottle.BucketKeys(wrongUser.Id, wrongUser.Username, mixedPeer)[0]),Is.EqualTo(5));
                Assert.That(await BucketCount(db, LocalLoginThrottle.BucketKeys(0, "g3bench.nonexistent", mixedPeer)[0]),Is.EqualTo(5));
                Assert.That(await BucketCount(db, LocalLoginThrottle.BucketKeys(0, "", mixedPeer)[2]),Is.EqualTo(10));
                Assert.That(await db.ExamAttempts.CountAsync(), Is.EqualTo(attemptsBefore));
                Assert.That(await db.ExamAttemptAnswers.CountAsync(), Is.EqualTo(answersBefore));
                Assert.That(await db.LoginTransferRequests.CountAsync(), Is.EqualTo(transfersBefore));
            }

            // Exercise the suspicious-NAT policy after an explicit synthetic
            // aggregate pressure fixture. Genuine proofs can make progress;
            // a burst of hostile attempts may briefly throttle other students,
            // but the short generation must recover while the long count persists.
            string suspiciousPeer = "192.0.2.201";
            var networkKeys = LocalLoginThrottle.BucketKeys(0, "", suspiciousPeer).Skip(2).ToArray();
            using (var db = Open(cs))
                await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.LocalLoginThrottleBuckets(BucketKey,ExpiresAtUtc,AttemptCount)
                    VALUES(@p0,DATEADD(minute,5,SYSUTCDATETIME()),@p1)", networkKeys[0], LocalLoginThrottle.NetworkSuspicionThreshold);
            var suspiciousUsers = await MakeUsers(cs, "g3bench.suspicious.", 31, password);
            Request[] remaining = suspiciousUsers.Take(30).Select(user => new Request(user.Username,password,user.Id,"valid",null,user.SchoolId,user.ClassId)).ToArray();
            var admitted = new List<Sample>();
            for (int wave = 1; wave <= 4 && remaining.Length > 0; wave++)
            {
                var waveSamples = await Measure(cs, suspiciousPeer, remaining, "suspicious-NAT-valid-wave-" + wave);
                Assert.That(waveSamples.All(x => x.Admitted || x.Category == "denied-generic"), Is.True);
                Assert.That(waveSamples.Any(x => x.Admitted), Is.True, "suspicious long count must not create blanket lockout");
                admitted.AddRange(waveSamples.Where(x => x.Admitted));
                remaining = waveSamples.Where(x => !x.Admitted).Select(x => x.Request).ToArray();
            }
            Assert.That(admitted.Count, Is.EqualTo(30));
            Assert.That(admitted.All(x => x.SessionMatched && x.ReturnedUserId == x.Request.ExpectedId), Is.True);
            using (var db = Open(cs))
            {
                Assert.That(await BucketCount(db, networkKeys[0]), Is.EqualTo(LocalLoginThrottle.NetworkSuspicionThreshold));
                Assert.That(await BucketCount(db, networkKeys[1]), Is.Zero);
            }

            // A different school/peer competes for actual CPU/SQL while the
            // suspicious peer's short burst is saturated; its independent rate
            // buckets must not be falsely throttled by the first school.
            string otherPeer = "198.51.100.30";
            var otherUsers = await MakeUsers(cs,"g3bench.other.",30,password,true);
            var spray = Enumerable.Range(0, 20).Select(i => new Request("g3bench.spray." + i,
                "synthetic-wrong", 0, "unknown")).Concat(otherUsers.Select(u =>
                    new Request(u.Username,password,u.Id,"valid-other-school",otherPeer,u.SchoolId,u.ClassId))).ToArray();
            var spraySamples = await Measure(cs, suspiciousPeer, spray, "suspicious-NAT-hostile-burst-and-other-school");
            Assert.That(spraySamples.Where(x=>x.Request.Kind=="unknown").All(x =>
                !x.Admitted && !x.SessionStored && x.Category == "denied-generic"), Is.True);
            Assert.That(spraySamples.Count(x=>x.Request.Kind=="valid-other-school" && x.Admitted),Is.EqualTo(30));
            Assert.That(spraySamples.Where(x=>x.Request.Kind=="valid-other-school").All(x =>
                x.SessionMatched && x.ReturnedUserId==x.Request.ExpectedId && x.ReturnedSchoolId==x.Request.ExpectedSchoolId),Is.True);
            using(var otherDb=Open(cs))
                foreach(string key in LocalLoginThrottle.BucketKeys(0,"",otherPeer).Skip(2))
                    Assert.That(await BucketCount(otherDb,key),Is.Zero);
            DateTime expires;
            using (var db = Open(cs))
            {
                Assert.That(await BucketCount(db, networkKeys[0]), Is.EqualTo(
                    LocalLoginThrottle.NetworkSuspicionThreshold + LocalLoginThrottle.SuspiciousBurstLimit));
                Assert.That(await BucketCount(db, networkKeys[1]), Is.EqualTo(LocalLoginThrottle.SuspiciousBurstLimit));
                expires = await db.Database.SqlQuery<DateTime>(
                    "SELECT ExpiresAtUtc FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0",networkKeys[1]).SingleAsync();
            }
            var finalUser = suspiciousUsers.Last();
            var finalRequest = new Request(finalUser.Username,password,finalUser.Id,"valid",null,finalUser.SchoolId,finalUser.ClassId);
            var whileFull = await Measure(cs,suspiciousPeer,new[] { finalRequest },"suspicious-NAT-valid-while-burst-full");
            Assert.That(whileFull.Single().Category,Is.EqualTo("denied-generic"),"short burst may temporarily throttle a legitimate shared NAT");
            double waitMs = Math.Max(0,(expires-DateTime.UtcNow).TotalMilliseconds) + 250;
            Assert.That(waitMs,Is.LessThanOrEqualTo(31000),"cooldown should be short, not the long suspicion window");
            await Task.Delay((int)waitMs);
            var recovered = await Measure(cs,suspiciousPeer,new[] { finalRequest },"suspicious-NAT-valid-after-real-cooldown");
            Assert.That(recovered.Single().Admitted,Is.True,"legitimate login can recover after bounded real short window");
            Assert.That(recovered.Single().ReturnedUserId,Is.EqualTo(finalUser.Id));
            Assert.That(recovered.Single().SessionMatched,Is.True);
            using (var db = Open(cs))
            {
                Assert.That(await BucketCount(db,networkKeys[0]),Is.EqualTo(
                    LocalLoginThrottle.NetworkSuspicionThreshold + LocalLoginThrottle.SuspiciousBurstLimit));
                Assert.That(await BucketCount(db,networkKeys[1]),Is.Zero);
                Assert.That(await db.ExamAttempts.CountAsync(),Is.EqualTo(attemptsBefore));
                Assert.That(await db.ExamAttemptAnswers.CountAsync(),Is.EqualTo(answersBefore));
                Assert.That(await db.LoginTransferRequests.CountAsync(),Is.EqualTo(transfersBefore));
            }
            using(var db=Open(cs))
            {
                var prior=mixedUsers.Concat(suspiciousUsers).Concat(otherUsers).ToDictionary(u=>u.Id,u=>u.PasswordHash);
                var ids=prior.Keys.ToArray();
                var rows=await db.Users.AsNoTracking().Where(u=>ids.Contains(u.Id))
                    .Select(u=>new{u.Id,u.PasswordHash}).ToListAsync();
                Assert.That(rows.Count,Is.EqualTo(prior.Count));
                Assert.That(rows.All(u=>u.PasswordHash==prior[u.Id]),Is.True,"all valid and denied fixture hashes unchanged");
                Assert.That(HashAggregate(rows.OrderBy(u=>u.Id).Select(u=>u.PasswordHash))==
                    HashAggregate(prior.OrderBy(u=>u.Key).Select(u=>u.Value)),Is.True);
            }
            TestContext.Progress.WriteLine("Suspicious NAT: 30 valid users admitted over bounded retry waves; extra valid proof recovered after real short cooldown ms=" + (long)waitMs +
                " with long aggregate still present. Temporary collateral denial during saturated hostile burst is measured, not hidden.");
            TestContext.Progress.WriteLine("Existing-password login reconciliation: all admitted exact synthetic identity/session/role and stored hashes unchanged, " +
                "wrong/unknown pair cap enforced, successful reservations released, no extra exam attempts/answers/transfers.");
        }

        // Each synthetic current-format account has its own random salt. All hashes
        // are generated before timed admission; no application writer or rehash
        // behavior is changed by this benchmark.
        private static async Task<List<AppUser>> MakeUsers(string cs, string prefix, int count, string password,
            bool secondSchool = false)
        {
            using (var db = Open(cs))
            {
                var template = await db.Classes.AsNoTracking().FirstAsync(c => c.IsActive);
                var school = new School { SchoolCode=prefix.TrimEnd('.'),
                    SchoolName=secondSchool ? "Synthetic independent school" : "Synthetic login school",
                    IsActive=true, CreatedAt=DateTime.Now };
                db.Schools.Add(school);
                await db.SaveChangesAsync();
                var classes = Enumerable.Range(0,(count+29)/30).Select(i=>new SchoolClass
                {
                    SchoolId=school.Id, ClassName="6LG"+(i+1), Grade=template.Grade,
                    SchoolYear=template.SchoolYear, IsActive=true, CreatedAt=DateTime.Now, MaxStudents=35
                }).ToList();
                db.Classes.AddRange(classes);
                await db.SaveChangesAsync();
                var users = Enumerable.Range(0, count).Select(i => new AppUser
                {
                    Username = prefix + i,
                    Email = prefix + i + "@example.test",
                    FullName = "Synthetic login candidate",
                    Role = UserRole.Student,
                    SchoolId = school.Id,
                    ClassId = classes[i/30].Id,
                    IsActive = true,
                    PasswordHash = PasswordHasherHelper.HashPassword(password),
                    CreatedAt = DateTime.Now
                }).ToList();
                db.Users.AddRange(users);
                await db.SaveChangesAsync();
                return users;
            }
        }

        private static async Task<int> BucketCount(ItExamDbContext db, string key) =>
            await db.Database.SqlQuery<int>("SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0),0)", key)
                .SingleAsync();

        private static ItExamDbContext Open(string cs)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = cs;
            return db;
        }

        private sealed class Request
        {
            public Request(string identifier, string password, int expectedId, string kind,
                string peer = null, int? expectedSchoolId = null, int? expectedClassId=null)
            { Identifier = identifier; Password = password; ExpectedId = expectedId; Kind = kind;
              Peer = peer; ExpectedSchoolId = expectedSchoolId; ExpectedClassId=expectedClassId; }
            public string Identifier, Password, Kind, Peer;
            public int ExpectedId;
            public int? ExpectedSchoolId,ExpectedClassId;
        }

        private sealed class Sample
        {
            public Request Request;
            public bool Admitted, SessionStored, SessionMatched;
            public int ReturnedUserId;
            public int? ReturnedSchoolId;
            public string Category;
            public double Milliseconds, InitialQueueMilliseconds;
        }

        private static async Task<Sample[]> Measure(string cs, string peer, Request[] requests, string label)
        {
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            long started = 0;
            var counter = new CommandCounter();
            DbInterception.Add(counter);
            try
            {
                using (var process = Process.GetCurrentProcess())
                {
                    Task<Sample>[] jobs = requests.Select(async request =>
                    {
                        await gate.Task;
                        var sample = new Sample { Request = request,
                            InitialQueueMilliseconds = (Stopwatch.GetTimestamp()-started)*1000d/Stopwatch.Frequency };
                        try
                        {
                            using (var db = Open(cs))
                            {
                                var session = new TestSession();
                                var service = new AccountOrchestratorService(db, session,
                                    new AuthProviderFactory(), new AuthVerificationService(db, session));
                                var attempt = new LoginDeviceAttempt { IpAddress = request.Peer ?? peer };
                                var result = await service.SignInLocalAsync(new LoginViewModel
                                { UsernameOrEmail = request.Identifier, Password = request.Password }, attempt);
                                sample.Admitted = result.IsSuccess;
                                sample.ReturnedUserId = result.Data?.UserId ?? 0;
                                sample.ReturnedSchoolId = result.Data?.SchoolId;
                                var stored=session.GetCurrentSession();
                                sample.SessionStored=stored!=null;
                                sample.SessionMatched=stored!=null && result.Data!=null &&
                                    stored.UserId==request.ExpectedId && stored.UserId==result.Data.UserId &&
                                    stored.SecurityStamp==result.Data.SecurityStamp &&
                                    stored.Role==UserRole.Student && result.Data.Role==UserRole.Student &&
                                    stored.AuthProvider==AuthProviderType.Local &&
                                    (!request.ExpectedSchoolId.HasValue || stored.SchoolId==request.ExpectedSchoolId) &&
                                    (!request.ExpectedClassId.HasValue || stored.ClassId==request.ExpectedClassId);
                                sample.Category = result.IsSuccess ? "success" :
                                    string.Equals(result.Message, LocalLoginThrottle.InvalidCredentials, StringComparison.Ordinal) ? "denied-generic" : "other";
                            }
                        }
                        catch (Exception ex)
                        {
                            sample.Category = "exception-" + ex.GetType().Name;
                        }
                        finally
                        {
                            sample.Milliseconds = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                        }
                        return sample;
                    }).ToArray();
                    TimeSpan cpuStart = process.TotalProcessorTime;
                    started = Stopwatch.GetTimestamp();
                    gate.SetResult(true);
                    Sample[] samples = await Task.WhenAll(jobs);
                    double batchMs = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                    process.Refresh();
                    foreach (var kind in samples.GroupBy(x => x.Request.Kind))
                    {
                        var times = kind.Select(x => x.Milliseconds).OrderBy(x => x).ToArray();
                        var queue = kind.Select(x=>x.InitialQueueMilliseconds).OrderBy(x=>x).ToArray();
                        var service = kind.Select(x=>Math.Max(0,x.Milliseconds-x.InitialQueueMilliseconds)).OrderBy(x=>x).ToArray();
                        TestContext.Progress.WriteLine(label + " " + kind.Key + " n=" + times.Length +
                            " p50-ms=" + Percentile(times, 0.5).ToString("F1") +
                            " p95-ms=" + Percentile(times, 0.95).ToString("F1") +
                            " p99-ms=" + Percentile(times, 0.99).ToString("F1") +
                            " initial-scheduler-queue-p95-ms=" + Percentile(queue,0.95).ToString("F1") +
                            " service-after-initial-queue-p95-ms=" + Percentile(service,0.95).ToString("F1") +
                            " categories=" + string.Join(",", kind.GroupBy(x => x.Category).Select(x => x.Key + ":" + x.Count())));
                    }
                    TestContext.Progress.WriteLine(label + " batch-ms=" + batchMs.ToString("F1") +
                        " admitted-per-second=" + (samples.Count(x=>x.Admitted)*1000d/Math.Max(1,batchMs)).ToString("F2") +
                        " requests-per-second=" + (samples.Length*1000d/Math.Max(1,batchMs)).ToString("F2") +
                        " approximate-process-cpu-ms=" + (long)(process.TotalProcessorTime-cpuStart).TotalMilliseconds +
                        " SQL commands=" + counter.Commands + " SQL errors=" + counter.Errors +
                        " lock/deadlock/timeout errors=" + counter.LockErrors);
                    // Aggregate stage labels and SQL numeric codes only. Reader
                    // duration covers command execution to reader creation, not
                    // subsequent client materialization/transaction continuation.
                    foreach (string report in counter.Aggregates())
                        TestContext.Progress.WriteLine(label + " " + report);
                    Assert.That(counter.LockErrors, Is.Zero, label);
                    Assert.That(counter.Errors, Is.Zero, label);
                    return samples;
                }
            }
            finally { DbInterception.Remove(counter); }
        }

        private static string HashAggregate(IEnumerable<string> hashes)
        {
            using(var sha=SHA256.Create())
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n",hashes))));
        }

        private static double Percentile(double[] ordered, double percentile) =>
            ordered[Math.Max(0, (int)Math.Ceiling(ordered.Length * percentile) - 1)];

        private sealed class TestSession : ISessionHelper
        {
            private UserSessionModel _session;
            public UserSessionModel GetCurrentSession() => _session;
            public void SetSession(UserSessionModel session) => _session = session;
            public void SetAuthCookie(UserSessionModel session) { }
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) { }
            public void ClearSession() => _session = null;
        }

        private sealed class CommandCounter : DbCommandInterceptor
        {
            public int Commands, Errors, LockErrors;
            private readonly ConcurrentDictionary<DbCommand,long> _started = new ConcurrentDictionary<DbCommand,long>();
            private readonly ConcurrentDictionary<string,ConcurrentBag<double>> _elapsed =
                new ConcurrentDictionary<string,ConcurrentBag<double>>();
            private readonly ConcurrentDictionary<string,int> _errors = new ConcurrentDictionary<string,int>();

            private static string Stage(DbCommand command)
            {
                string sql = command.CommandText ?? "";
                if (sql.IndexOf("sp_getapplock", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sql.IndexOf("INSERT dbo.LocalLoginThrottleBuckets", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "rate-reserve";
                if (sql.IndexOf("sp_getapplock", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sql.IndexOf("AttemptCount=AttemptCount-1", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "rate-release";
                if (sql.IndexOf("DELETE TOP(32)", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sql.IndexOf("LocalLoginThrottleBuckets", StringComparison.OrdinalIgnoreCase) >= 0)
                    return "rate-cleanup";
                if (sql.IndexOf("SELECT Id FROM dbo.Users WITH (UPDLOCK",StringComparison.OrdinalIgnoreCase) >= 0)
                    return "user-row-lock";
                if (sql.IndexOf("LOWER(",StringComparison.OrdinalIgnoreCase) >= 0 &&
                    sql.IndexOf("Users",StringComparison.OrdinalIgnoreCase) >= 0)
                    return "credential-projection";
                return "other-sql";
            }

            private void Start(DbCommand command)
            {
                Interlocked.Increment(ref Commands);
                _started[command] = Stopwatch.GetTimestamp();
            }

            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context) => Start(command);
            public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context) => Start(command);
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => Start(command);
            public override void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> context) => End(command,context.Exception);
            public override void ScalarExecuted(DbCommand command, DbCommandInterceptionContext<object> context) => End(command,context.Exception);
            public override void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => End(command,context.Exception);

            private void End(DbCommand command, Exception exception)
            {
                string stage = Stage(command);
                if (_started.TryRemove(command,out long start))
                    _elapsed.GetOrAdd(stage,_=>new ConcurrentBag<double>()).Add(
                        (Stopwatch.GetTimestamp()-start)*1000d/Stopwatch.Frequency);
                if (exception == null) return;
                Interlocked.Increment(ref Errors);
                var sql = exception.GetBaseException() as SqlException;
                if (sql == null)
                {
                    _errors.AddOrUpdate(stage+":non-SQL",1,(_,v)=>v+1);
                    return;
                }
                foreach (int code in sql.Errors.Cast<SqlError>().Select(e=>e.Number).Distinct())
                    _errors.AddOrUpdate(stage+":SQL"+code,1,(_,v)=>v+1);
                if (sql.Errors.Cast<SqlError>().Any(e => e.Number == 1205 || e.Number == -2 || e.Number == 51020 || e.Number == 1222))
                    Interlocked.Increment(ref LockErrors);
            }

            public IEnumerable<string> Aggregates()
            {
                foreach (var pair in _elapsed.OrderBy(x=>x.Key))
                {
                    double[] times = pair.Value.OrderBy(x=>x).ToArray();
                    if (times.Length > 0)
                        yield return pair.Key+" commands="+times.Length+" command-p95-ms="+Percentile(times,0.95).ToString("F1");
                }
                foreach (var pair in _errors.OrderBy(x=>x.Key))
                    yield return "error-code "+pair.Key+" count="+pair.Value;
            }
        }
    }
}
