using System;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Auth;
using itexam_v2.Services.Auth;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class LocalLoginPasswordWorkGateTests
    {
        [Test]
        public void ReservationBudgetUsesServerClockAndConservativeMonotonicElapsed()
        {
            // An arbitrary server wall clock cannot affect budget; only SQL-clock
            // time difference + elapsed monotonic time enter this calculation.
            var now = new DateTime(1999,1,1,0,0,0,DateTimeKind.Unspecified);
            var rows = Enumerable.Range(0,4).Select(i => new LocalLoginThrottle.Reservation
                { AdmittedAtUtc=now, ExpiresAtUtc=now.AddSeconds(i==1 ? 30 : 300), LockOrder=i }).ToList();
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.Zero),Is.EqualTo(TimeSpan.FromMilliseconds(29999)));
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.FromSeconds(5)),Is.EqualTo(TimeSpan.FromMilliseconds(24999)));
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.FromMilliseconds(29998)),Is.EqualTo(TimeSpan.FromMilliseconds(1)));
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.FromMilliseconds(29999)),Is.EqualTo(TimeSpan.Zero));
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.FromSeconds(60)),Is.EqualTo(TimeSpan.Zero));
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.FromMilliseconds(-1)),Is.EqualTo(TimeSpan.Zero));
            rows[2].AdmittedAtUtc=now.AddMilliseconds(1);
            Assert.That(LocalLoginThrottle.RemainingProofBudget(rows,TimeSpan.Zero),Is.EqualTo(TimeSpan.Zero));
        }

        [Test]
        public async Task PasswordWorkGateBoundsQueueTimeoutCancellationAndLeaseRelease()
        {
            var gate = new LocalLoginPasswordWorkGate(2,3,TimeSpan.FromSeconds(2));
            var first = await gate.TryEnterAsync(CancellationToken.None);
            var second = await gate.TryEnterAsync(CancellationToken.None);
            Assert.That(first.Acquired && second.Acquired, Is.True);
            using (var cancel = new CancellationTokenSource())
            {
                var waiting = gate.TryEnterAsync(cancel.Token);
                Assert.That(waiting.IsCompleted, Is.False, "only two active CPU proofs");
                Assert.That(gate.Outstanding, Is.EqualTo(3));
                using (var full = await gate.TryEnterAsync(CancellationToken.None))
                    Assert.That(full.Outcome, Is.EqualTo(PasswordWorkAdmission.QueueFull));
                Assert.That(gate.Outstanding, Is.EqualTo(3));
                cancel.Cancel();
                using (var cancelled = await waiting)
                    Assert.That(cancelled.Outcome, Is.EqualTo(PasswordWorkAdmission.Cancelled));
                Assert.That(gate.Outstanding, Is.EqualTo(2));
            }
            using (var expired = await gate.TryEnterAsync(CancellationToken.None, TimeSpan.Zero))
                Assert.That(expired.Outcome, Is.EqualTo(PasswordWorkAdmission.ReservationExpired));
            using (var expiredWhileWaiting = await gate.TryEnterAsync(CancellationToken.None, TimeSpan.FromMilliseconds(50)))
                Assert.That(expiredWhileWaiting.Outcome, Is.EqualTo(PasswordWorkAdmission.ReservationExpired));
            Assert.That(gate.Outstanding, Is.EqualTo(2));

            var next = gate.TryEnterAsync(CancellationToken.None);
            Assert.That(next.IsCompleted, Is.False);
            first.Dispose();
            first.Dispose(); // idempotent even if disposal races cancellation
            using (var acquired = await next)
                Assert.That(acquired.Acquired, Is.True);
            Assert.That(gate.Outstanding, Is.EqualTo(1));
            second.Dispose();
            Assert.That(gate.Outstanding, Is.Zero);

            var shortGate = new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromMilliseconds(100));
            using (var held = await shortGate.TryEnterAsync(CancellationToken.None))
            {
                using (var timedOut = await shortGate.TryEnterAsync(CancellationToken.None))
                    Assert.That(timedOut.Outcome, Is.EqualTo(PasswordWorkAdmission.TimedOut));
                Assert.That(shortGate.Outstanding, Is.EqualTo(1));
            }
            Assert.That(shortGate.Outstanding, Is.Zero);
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                using (var result = await shortGate.TryEnterAsync(canceled.Token))
                    Assert.That(result.Outcome, Is.EqualTo(PasswordWorkAdmission.Cancelled));
            }
            Assert.That(shortGate.Outstanding, Is.Zero);
        }

        [Test]
        public async Task UnusedPasswordGateRefundDoesNotErasePriorWrongProofOrMutateSession()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty);
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_G3WorkGate";
            string cs = sql.ConnectionString;
            new DbMigrator(new Configuration
            { TargetDatabase = new DbConnectionInfo(cs,"System.Data.SqlClient") }).Update();
            const string password = "synthetic-CPU-gate-password";
            const string name = "hs_khoi6";
            const string peer = "192.0.2.211";
            string legacy = PasswordHasherHelper.HashSecret(password,10000);
            int id;
            string originalStamp;
            using(var db=Open(cs))
            {
                var user = await db.Users.SingleAsync(u=>u.Username==name);
                id=user.Id;
                user.PasswordHash=legacy;
                user.ActivationCodeHash=null;
                user.IsActive=true;
                LoginDeviceGuardService.EndSession(user);
                originalStamp=user.SecurityStamp;
                await db.SaveChangesAsync();
            }
            var gate = new LocalLoginPasswordWorkGate(1,1,TimeSpan.FromSeconds(1));
            using(var held=await gate.TryEnterAsync(CancellationToken.None))
            {
                var attempt = new LoginDeviceAttempt { IpAddress=peer };
                await Denied(cs,gate,attempt,password,PasswordWorkAdmission.QueueFull,false);
                await CheckBuckets(cs,id,name,peer,0);
                await CheckUnchanged(cs,id,legacy,originalStamp);
            }
            Assert.That(gate.Outstanding,Is.Zero);

            var wrong = new LoginDeviceAttempt { IpAddress=peer };
            await Denied(cs,gate,wrong,password+"-wrong",PasswordWorkAdmission.Acquired,true);
            await CheckBuckets(cs,id,name,peer,1);
            await CheckUnchanged(cs,id,legacy,originalStamp);

            using(var canceled=new CancellationTokenSource())
            {
                canceled.Cancel();
                var cancelledBeforeIngress=new LoginDeviceAttempt { IpAddress=peer,PasswordWorkCancellation=canceled.Token };
                await Denied(cs,gate,cancelledBeforeIngress,password,PasswordWorkAdmission.NotStarted,false);
                Assert.That(cancelledBeforeIngress.LoginAdmissionOutcome,Is.EqualTo(LoginAdmissionOutcome.Cancelled));
            }
            await CheckBuckets(cs,id,name,peer,1);
            await CheckUnchanged(cs,id,legacy,originalStamp);

            var timeoutGate = new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromMilliseconds(100));
            using(var held=await timeoutGate.TryEnterAsync(CancellationToken.None))
                await Denied(cs,timeoutGate,new LoginDeviceAttempt { IpAddress=peer },
                    password,PasswordWorkAdmission.TimedOut,false);
            Assert.That(timeoutGate.Outstanding,Is.Zero);
            await CheckBuckets(cs,id,name,peer,1);
            await CheckUnchanged(cs,id,legacy,originalStamp);

            // The proof completed before row-lock acquisition. A disconnect at
            // that boundary must deny and retain the already-consumed proof quota,
            // without upgrading or starting a session.
            using (var cancellation = new CancellationTokenSource())
            {
                var cancelAtLock = new CancelAtUserRowLock(cancellation);
                DbInterception.Add(cancelAtLock);
                try
                {
                    await Denied(cs,gate,new LoginDeviceAttempt { IpAddress=peer,
                        PasswordWorkCancellation=cancellation.Token }, password,PasswordWorkAdmission.Acquired,true);
                    Assert.That(cancelAtLock.Fired,Is.True);
                }
                finally { DbInterception.Remove(cancelAtLock); }
            }
            await CheckBuckets(cs,id,name,peer,2);
            await CheckUnchanged(cs,id,legacy,originalStamp);

            using(var db=Open(cs))
            {
                var session = new TestSession();
                var attempt = new LoginDeviceAttempt{IpAddress=peer};
                var service = new AccountOrchestratorService(db,session,new AuthProviderFactory(),
                    new AuthVerificationService(db,session),null,gate);
                var result = await service.SignInLocalAsync(new LoginViewModel
                    {UsernameOrEmail=name,Password=password},attempt);
                Assert.That(result.IsSuccess,Is.True,result.Message);
                Assert.That(attempt.PasswordProofStarted,Is.True);
                Assert.That(session.GetCurrentSession()?.UserId,Is.EqualTo(id));
            }
            Assert.That(gate.Outstanding,Is.Zero);
            await CheckBuckets(cs,id,name,peer,2); // prior wrong and post-proof cancellation remain
            using(var db=Open(cs))
            {
                var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==id);
                Assert.That(user.PasswordHash,Does.StartWith(PasswordHasherHelper.CurrentIterations+"."));
                Assert.That(user.ActiveSessionStamp,Is.EqualTo(user.SecurityStamp));
            }
        }

        [Test]
        public async Task PreReserveIngressBoundsQueueAndDeniesWithoutSqlOrProof()
        {
            string cs=EdgeConnection("_OuterIngress");
            const string name="hs_khoi6",peer="192.0.2.214";
            string password=Guid.NewGuid().ToString("N");
            var fixture=await SeedEdgeUser(cs,name,password);
            var cpu=new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromSeconds(2));
            var fullGate=new LocalLoginAdmissionGate(1,1,TimeSpan.FromSeconds(2));
            using(var held=await fullGate.TryEnterAsync(CancellationToken.None))
            {
                await DeniedIngress(cs,fullGate,cpu,new LoginDeviceAttempt{IpAddress=peer},name,password,LoginAdmissionOutcome.QueueFull);
                Assert.That(fullGate.Outstanding,Is.EqualTo(1));
                held.Dispose();
                held.Dispose();
            }
            Assert.That(fullGate.Outstanding,Is.Zero);

            var waiterGate=new LocalLoginAdmissionGate(1,2,TimeSpan.FromSeconds(2));
            using(var held=await waiterGate.TryEnterAsync(CancellationToken.None))
            using(var cancellation=new CancellationTokenSource())
            {
                var pending=DeniedIngress(cs,waiterGate,cpu,new LoginDeviceAttempt{IpAddress=peer,
                    PasswordWorkCancellation=cancellation.Token},name,password,LoginAdmissionOutcome.Cancelled);
                try
                {
                    var timer=System.Diagnostics.Stopwatch.StartNew();
                    while(waiterGate.Outstanding!=2 && !pending.IsCompleted && timer.Elapsed<TimeSpan.FromSeconds(1))
                        await Task.Delay(10);
                    Assert.That(waiterGate.Outstanding,Is.EqualTo(2));
                    Assert.That(pending.IsCompleted,Is.False);
                    cancellation.Cancel();
                    await pending;
                    Assert.That(waiterGate.Outstanding,Is.EqualTo(1));
                }
                finally { cancellation.Cancel(); try { await pending; } catch {} }
            }
            Assert.That(waiterGate.Outstanding,Is.Zero);
            var timeoutGate=new LocalLoginAdmissionGate(1,2,TimeSpan.FromMilliseconds(100));
            using(var held=await timeoutGate.TryEnterAsync(CancellationToken.None))
                await DeniedIngress(cs,timeoutGate,cpu,new LoginDeviceAttempt{IpAddress=peer},name,password,LoginAdmissionOutcome.TimedOut);
            Assert.That(timeoutGate.Outstanding,Is.Zero);
            Assert.That(cpu.Outstanding,Is.Zero);
            await CheckBuckets(cs,fixture.Item1,name,peer,0);
            await CheckUnchanged(cs,fixture.Item1,fixture.Item2,fixture.Item3);

            // Recovered capacity must perform the genuine distributed reservation
            // and proof, and upgrade the correct synthetic user only.
            using(var db=Open(cs))
            {
                var session=new TestSession();
                var attempt=new LoginDeviceAttempt{IpAddress=peer};
                var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),
                    new AuthVerificationService(db,session),null,cpu,waiterGate);
                var result=await service.SignInLocalAsync(new LoginViewModel{UsernameOrEmail=name,Password=password},attempt);
                Assert.That(result.IsSuccess,Is.True);
                Assert.That(attempt.LoginAdmissionOutcome,Is.EqualTo(LoginAdmissionOutcome.Acquired));
                Assert.That(attempt.PasswordProofStarted,Is.True);
                Assert.That(session.GetCurrentSession()?.UserId,Is.EqualTo(fixture.Item1));
            }
            Assert.That(waiterGate.Outstanding,Is.Zero);
            Assert.That(cpu.Outstanding,Is.Zero);
            await CheckBuckets(cs,fixture.Item1,name,peer,0);
        }

        private static async Task DeniedIngress(string cs,LocalLoginAdmissionGate ingress,
            LocalLoginPasswordWorkGate cpu,LoginDeviceAttempt attempt,string name,string password,LoginAdmissionOutcome expected)
        {
            var sql=new CountSqlDuringDeniedIngress();
            DbInterception.Add(sql);
            try
            {
                using(var db=Open(cs))
                {
                    var session=new TestSession();
                    var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),
                        new AuthVerificationService(db,session),null,cpu,ingress);
                    var result=await service.SignInLocalAsync(new LoginViewModel{UsernameOrEmail=name,Password=password},attempt);
                    Assert.That(result.IsSuccess,Is.False);
                    Assert.That(result.Message,Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
                    Assert.That(attempt.LoginAdmissionOutcome,Is.EqualTo(expected));
                    Assert.That(attempt.PasswordWorkOutcome,Is.EqualTo(PasswordWorkAdmission.NotStarted));
                    Assert.That(attempt.PasswordProofStarted,Is.False);
                    Assert.That(session.GetCurrentSession(),Is.Null);
                }
                Assert.That(sql.Commands,Is.Zero,"outer resource denial does not execute any SQL");
            }
            finally { DbInterception.Remove(sql); }
        }

        private sealed class CountSqlDuringDeniedIngress:DbCommandInterceptor
        {
            internal int Commands;
            public override void ReaderExecuting(DbCommand command,DbCommandInterceptionContext<DbDataReader> context)=>Interlocked.Increment(ref Commands);
            public override void NonQueryExecuting(DbCommand command,DbCommandInterceptionContext<int> context)=>Interlocked.Increment(ref Commands);
            public override void ScalarExecuting(DbCommand command,DbCommandInterceptionContext<object> context)=>Interlocked.Increment(ref Commands);
        }

        [Test]
        public async Task CancelledQueuedProofRefundsOnlyUnchangedGenerationsAfterNewBurstWrongProof()
        {
            string cs = EdgeConnection("_GateMixedGeneration");
            string password = Guid.NewGuid().ToString("N");
            const string name = "hs_khoi6", peer = "192.0.2.212";
            var fixture = await SeedEdgeUser(cs, name, password);
            var gate = new LocalLoginPasswordWorkGate(1, 2, TimeSpan.FromSeconds(10));
            var independentGate = new LocalLoginPasswordWorkGate(1, 2, TimeSpan.FromSeconds(10));
            string burst = LocalLoginThrottle.BucketKeys(fixture.Item1, name, peer)[3];

            using (var held = await gate.TryEnterAsync(CancellationToken.None))
            using (var cancellation = new CancellationTokenSource())
            {
                var delayedAttempt = new LoginDeviceAttempt { IpAddress=peer, PasswordWorkCancellation=cancellation.Token };
                var pending = Denied(cs, gate, delayedAttempt, password, PasswordWorkAdmission.Cancelled, false);
                try
                {
                    await WaitForQueuedRequest(gate, pending);
                    Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 1, 1, 1, 1 }));
                    DateTime oldExpiry = await ReadBurstExpiry(cs, burst);
                    // Force ONLY the synthetic burst row into a past expiry. Other
                    // three generations remain current; this simulates a window rollover
                    // while the earlier request waits for its CPU permit.
                    await SetBurstExpiry(cs, burst, -1);
                    var wrong = new LoginDeviceAttempt { IpAddress=peer };
                    await Denied(cs, independentGate, wrong, Guid.NewGuid().ToString("N"), PasswordWorkAdmission.Acquired, true);
                    DateTime freshExpiry = await ReadBurstExpiry(cs, burst);
                    Assert.That(freshExpiry, Is.GreaterThan(DateTime.UtcNow));
                    Assert.That(freshExpiry, Is.Not.EqualTo(oldExpiry));
                    Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 2, 2, 2, 1 }));
                    cancellation.Cancel();
                    await pending;
                    // Unused earlier generation refunds original account/pair/network
                    // once and cannot decrement the fresh burst wrong-proof charge.
                    Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 1, 1, 1, 1 }));
                    Assert.That(await ReadBurstExpiry(cs, burst), Is.EqualTo(freshExpiry));
                    Assert.That(gate.Outstanding, Is.EqualTo(1));
                    Assert.That(independentGate.Outstanding, Is.Zero);
                    await CheckUnchanged(cs, fixture.Item1, fixture.Item2, fixture.Item3);
                    TestContext.WriteLine("Queued cancel mixed generation: pre-refund=2,2,2,1; post-refund=1,1,1,1; fresh-burst expiry unchanged; no proof/session mutation.");
                }
                finally
                {
                    // No orphan task if a diagnostic assertion fails before cancellation.
                    cancellation.Cancel();
                    try { await pending; } catch { }
                }
            }
            Assert.That(gate.Outstanding, Is.Zero);
        }

        [Test]
        public async Task ActualSqlBurstExpiryWhileWaitingRejectsProofAndKeepsPriorWrongReservation()
        {
            string cs = EdgeConnection("_GateRealExpiry");
            string password = Guid.NewGuid().ToString("N");
            const string name = "hs_khoi6", peer = "192.0.2.213";
            var fixture = await SeedEdgeUser(cs, name, password);
            var gate = new LocalLoginPasswordWorkGate(1, 2, TimeSpan.FromSeconds(15));
            var independentGate = new LocalLoginPasswordWorkGate(1, 2, TimeSpan.FromSeconds(15));
            string burst = LocalLoginThrottle.BucketKeys(fixture.Item1, name, peer)[3];
            await Denied(cs, independentGate, new LoginDeviceAttempt { IpAddress=peer },
                Guid.NewGuid().ToString("N"), PasswordWorkAdmission.Acquired, true);
            Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 1, 1, 1, 1 }));

            // Make the existing real SQL generation short-lived (not an artificial
            // gate timeout). The queued login is admitted into this generation.
            await SetBurstExpiry(cs, burst, 6);
            DateTime expiry = await ReadBurstExpiry(cs, burst);
            using (var held = await gate.TryEnterAsync(CancellationToken.None))
            using (var cancellation = new CancellationTokenSource())
            {
                var queuedAttempt = new LoginDeviceAttempt { IpAddress=peer, PasswordWorkCancellation=cancellation.Token };
                var outerShort=new LocalLoginAdmissionGate(1,2,TimeSpan.FromSeconds(1));
                var pending = Denied(cs, gate, queuedAttempt, password, PasswordWorkAdmission.ReservationExpired, false,outerShort);
                try
                {
                    await WaitForQueuedRequest(gate, pending);
                    Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 2, 2, 2, 2 }));
                    // Keep active permit held and don't cancel; the real SQL expiry
                    // (sooner than gate's max wait) must end the waiting request.
                    await pending;
                    using (var db = Open(cs))
                    {
                        int sqlRemainingMs = await db.Database.SqlQuery<int>(@"SELECT DATEDIFF(millisecond,SYSUTCDATETIME(),ExpiresAtUtc)
                            FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", burst).SingleAsync();
                        TestContext.WriteLine("Queued expiry: SQL milliseconds remaining at denied result={0}", sqlRemainingMs);
                        Assert.That(sqlRemainingMs, Is.LessThanOrEqualTo(250), "same-runner SQL clock tolerance; no stale proof allowed");
                    }
                    Assert.That(queuedAttempt.PasswordWorkOutcome, Is.EqualTo(PasswordWorkAdmission.ReservationExpired));
                    Assert.That(queuedAttempt.PasswordProofStarted, Is.False);
                    Assert.That(await ReadBurstExpiry(cs, burst), Is.EqualTo(expiry));
                    Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 1, 1, 1, 1 }));
                    Assert.That(gate.Outstanding, Is.EqualTo(1));
                    await CheckUnchanged(cs, fixture.Item1, fixture.Item2, fixture.Item3);
                }
                finally
                {
                    cancellation.Cancel();
                    try { await pending; } catch { }
                }
            }
            Assert.That(gate.Outstanding, Is.Zero);
            // Ensure a subsequent real wrong proof starts a new burst generation.
            // Allow the SQL clock to catch up only inside the bounded 250ms test tolerance.
            await Task.Delay(300);
            using (var db=Open(cs))
                Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.LocalLoginThrottleBuckets
                    WHERE BucketKey=@p0 AND ExpiresAtUtc<=SYSUTCDATETIME()",burst).SingleAsync(),Is.EqualTo(1));
            await Denied(cs, independentGate, new LoginDeviceAttempt { IpAddress=peer },
                Guid.NewGuid().ToString("N"), PasswordWorkAdmission.Acquired, true);
            Assert.That(await ReadEdgeCounts(cs, fixture.Item1, name, peer), Is.EqualTo(new[] { 2, 2, 2, 1 }));
            Assert.That(await ReadBurstExpiry(cs, burst), Is.GreaterThan(expiry));
            await CheckUnchanged(cs, fixture.Item1, fixture.Item2, fixture.Item3);
            TestContext.WriteLine("Actual SQL burst expiry: admitted=2,2,2,2; unused-refund=1,1,1,1; next wrong after rollover=2,2,2,1; no proof/session mutation for expired waiter.");
        }

        [TestCase("correct")]
        [TestCase("wrong")]
        [TestCase("unknown")]
        [TestCase("disabled")]
        [TestCase("alias")]
        [TestCase("cancel")]
        [TestCase("quota")]
        [TestCase("uncertain")]
        [TestCase("second-expiry")]
        [TestCase("deadline-lock")]
        public async Task FreshReservationAfterRealRolloverIsBoundedAndGenerationSafe(string scenario)
        {
            string cs=EdgeConnection("_Rollover"+scenario.Replace("-",""));
            const string name="hs_khoi6",peer="192.0.2.215";
            string password=Guid.NewGuid().ToString("N");
            var fixture=await SeedEdgeUser(cs,name,password);
            string identifier=scenario=="unknown"?"synthetic_missing_user":name;
            int id=scenario=="unknown"?0:fixture.Item1;
            var keys=LocalLoginThrottle.BucketKeys(id,identifier,peer);
            var seedCpu=new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromSeconds(5));
            using(var db=Open(cs))
            {
                var session=new TestSession();
                var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),new AuthVerificationService(db,session),null,seedCpu);
                var prior=await service.SignInLocalAsync(new LoginViewModel{UsernameOrEmail=identifier,Password=password+"-wrong"},new LoginDeviceAttempt{IpAddress=peer});
                Assert.That(prior.IsSuccess,Is.False);
                Assert.That(prior.Message,Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
            }
            Assert.That(await ReadEdgeCounts(cs,id,identifier,peer),Is.EqualTo(new[]{1,1,1,1}));
            if(scenario=="disabled")
                using(var db=Open(cs))
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.Users SET IsActive=0 WHERE Id=@p0",fixture.Item1);
            // Genuine stored SQL expiry, not a simulated application timer.
            await SetBurstExpiry(cs,keys[3],3);
            DateTime oldExpiry=await ReadBurstExpiry(cs,keys[3]);
            var gate=new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromSeconds(15));
            var ingress=new LocalLoginAdmissionGate(1,2,TimeSpan.FromSeconds(scenario=="deadline-lock"?7:20));
            using(var cancellation=new CancellationTokenSource())
            using(var held=await gate.TryEnterAsync(CancellationToken.None))
            {
                var attempt=new LoginDeviceAttempt{IpAddress=peer,PasswordWorkCancellation=cancellation.Token};
                var session=new TestSession();
                var observer=new RolloverObserver(cs,scenario,fixture.Item1,keys,cancellation);
                DbInterception.Add(observer);
                try
                {
                    using(var db=Open(cs))
                    {
                        var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),new AuthVerificationService(db,session),null,gate,ingress);
                        string supplied=scenario=="wrong"?password+"-wrong":password;
                        var pending=service.SignInLocalAsync(new LoginViewModel{UsernameOrEmail=identifier,Password=supplied},attempt);
                        try
                        {
                            await WaitForQueuedRequest(gate,pending);
                            Assert.That(await ReadEdgeCounts(cs,id,identifier,peer),Is.EqualTo(new[]{2,2,2,2}));
                            bool expectProof=scenario=="correct" || scenario=="wrong" || scenario=="unknown" || scenario=="disabled" || scenario=="deadline-lock";
                            if(expectProof)
                            {
                                var timer=System.Diagnostics.Stopwatch.StartNew();
                                while(!(attempt.FreshReservationRetryCount==1 && gate.Outstanding==2) &&
                                    !pending.IsCompleted && timer.Elapsed<TimeSpan.FromSeconds(8)) await Task.Delay(10);
                                Assert.That(pending.IsCompleted,Is.False,"fresh normal reservation should wait for CPU");
                                Assert.That(attempt.FreshReservationRetryCount,Is.EqualTo(1));
                                Assert.That(observer.Reserves,Is.EqualTo(2));
                                Assert.That(observer.ConfirmedRefunds,Is.EqualTo(1));
                                Assert.That(await ReadBurstExpiry(cs,keys[3]),Is.GreaterThan(oldExpiry));
                                if(scenario=="deadline-lock")
                                {
                                    // Hold a real independent SQL UPDLOCK after the
                                    // new reservation has been admitted, before KDF.
                                    // Allow proof to start, then cross original outer
                                    // deadline while the service awaits its user lock.
                                    using(var cn=new SqlConnection(cs))
                                    {
                                        cn.Open();
                                        using(var tx=cn.BeginTransaction())
                                        {
                                            using(var lockCommand=new SqlCommand("SELECT Id FROM dbo.Users WITH (UPDLOCK,ROWLOCK) WHERE Id=@id",cn,tx))
                                            {
                                                lockCommand.Parameters.AddWithValue("@id",fixture.Item1);
                                                Assert.That((int)lockCommand.ExecuteScalar(),Is.EqualTo(fixture.Item1));
                                            }
                                            held.Dispose();
                                            var lockTimer=System.Diagnostics.Stopwatch.StartNew();
                                            while(observer.UserLocks==0 && !pending.IsCompleted && lockTimer.Elapsed<TimeSpan.FromSeconds(3))
                                                await Task.Delay(10);
                                            Assert.That(observer.UserLocks,Is.EqualTo(1),"service must await actual user row lock");
                                            Assert.That(attempt.PasswordProofStarted,Is.True);
                                            Assert.That(pending.IsCompleted,Is.False);
                                            await Task.Delay(TimeSpan.FromSeconds(7));
                                            Assert.That(pending.IsCompleted,Is.False);
                                            tx.Commit();
                                        }
                                    }
                                }
                                else held.Dispose();
                            }
                            var result=await pending;
                            Assert.That(result.IsSuccess,Is.EqualTo(scenario=="correct"));
                            if(scenario=="disabled") Assert.That(result.Message,Does.Contain("đã bị khóa"));
                            else if(scenario!="correct") Assert.That(result.Message,Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
                            Assert.That(attempt.PasswordProofStarted,Is.EqualTo(expectProof));
                            Assert.That(session.GetCurrentSession()!=null,Is.EqualTo(scenario=="correct"));
                            Assert.That(observer.ConfirmedRefunds,Is.EqualTo(1),"old unused refund sent exactly once");
                            bool second=expectProof || scenario=="quota" || scenario=="second-expiry";
                            Assert.That(observer.Reserves,Is.EqualTo(second?2:1),"never third reserve");
                            Assert.That(attempt.FreshReservationRetryCount,Is.EqualTo(second?1:0));
                            int expectedOrdinaryRelease=scenario=="correct" || scenario=="disabled" || scenario=="second-expiry"?1:0;
                            Assert.That(observer.OrdinaryReleases,Is.EqualTo(expectedOrdinaryRelease),"no duplicate old decrement");
                            int[] expected;
                            if(scenario=="correct" || scenario=="disabled") expected=new[]{1,1,1,0};
                            else if(scenario=="wrong" || scenario=="unknown" || scenario=="deadline-lock") expected=new[]{2,2,2,1};
                            else if(scenario=="quota") expected=new[]{LocalLoginThrottle.AccountLimit,1,1,1};
                            else if(scenario=="uncertain") expected=new[]{0,2,2,2};
                            else if(scenario=="second-expiry") expected=new[]{1,1,1,0};
                            else expected=new[]{1,1,1,1};
                            Assert.That(await ReadEdgeCounts(cs,id,identifier,peer),Is.EqualTo(expected));
                            if(scenario!="correct") await CheckUnchanged(cs,fixture.Item1,fixture.Item2,fixture.Item3);
                            else using(var check=Open(cs))
                            {
                                var user=await check.Users.AsNoTracking().SingleAsync(u=>u.Id==fixture.Item1);
                                Assert.That(user.PasswordHash,Does.StartWith(PasswordHasherHelper.CurrentIterations+"."));
                                Assert.That(user.ActiveSessionStamp,Is.EqualTo(user.SecurityStamp));
                            }
                            TestContext.WriteLine("Rollover scenario="+scenario+" reserve="+observer.Reserves+
                                " verified-unused-refund="+observer.ConfirmedRefunds+" ordinary-release="+observer.OrdinaryReleases+
                                " actual-proof="+attempt.PasswordProofStarted+" fresh-retries="+attempt.FreshReservationRetryCount);
                        }
                        finally
                        {
                            cancellation.Cancel();held.Dispose();
                            try { await pending; } catch {}
                        }
                    }
                }
                finally {DbInterception.Remove(observer);}
            }
            Assert.That(gate.Outstanding,Is.Zero);
            Assert.That(ingress.Outstanding,Is.Zero);
        }

        private sealed class RolloverObserver:DbCommandInterceptor
        {
            private readonly string _cs,_scenario;
            private readonly int _id;
            private readonly string[] _keys;
            private readonly CancellationTokenSource _cancel;
            private int _reserves,_confirmed,_ordinary,_clockReads,_userLocks;
            internal int Reserves=>Volatile.Read(ref _reserves);
            internal int ConfirmedRefunds=>Volatile.Read(ref _confirmed);
            internal int OrdinaryReleases=>Volatile.Read(ref _ordinary);
            internal int UserLocks=>Volatile.Read(ref _userLocks);
            internal RolloverObserver(string cs,string scenario,int id,string[] keys,CancellationTokenSource cancel)
            {_cs=cs;_scenario=scenario;_id=id;_keys=keys;_cancel=cancel;}

            public override void ReaderExecuting(DbCommand command,DbCommandInterceptionContext<DbDataReader> context)
            {
                if(command.CommandText.Contains("SELECT Id FROM dbo.Users WITH (UPDLOCK, ROWLOCK)"))
                    Interlocked.Increment(ref _userLocks);
                if(command.CommandText==LocalLoginThrottle.ReserveSql)
                {
                    int n=Interlocked.Increment(ref _reserves);
                    if(n==2 && _scenario=="second-expiry")
                        Execute("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=0,ExpiresAtUtc=DATEADD(second,2,SYSUTCDATETIME()) WHERE BucketKey=@key",_keys[3]);
                }
                else if(command.CommandText==LocalLoginThrottle.ConfirmedUnusedRefundSql)
                {
                    Interlocked.Increment(ref _confirmed);
                    if(_scenario=="uncertain")
                        Execute("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=0 WHERE BucketKey=@key",_keys[0]);
                }
                else if(command.CommandText==LocalLoginThrottle.GenerationRemainingSql && Interlocked.Increment(ref _clockReads)==1)
                {
                    if(_scenario=="alias")
                        Execute("UPDATE dbo.Users SET Username=N'synthetic_renamed_rollover' WHERE Id=@id",null);
                    else if(_scenario=="cancel") _cancel.Cancel();
                    else if(_scenario=="quota")
                        Execute("UPDATE dbo.LocalLoginThrottleBuckets SET AttemptCount=30 WHERE BucketKey=@key",_keys[0]);
                }
            }
            public override void NonQueryExecuting(DbCommand command,DbCommandInterceptionContext<int> context)
            {
                if(command.CommandText==LocalLoginThrottle.ReleaseSql) Interlocked.Increment(ref _ordinary);
            }
            private void Execute(string sql,string key)
            {
                using(var cn=new SqlConnection(_cs))
                using(var cmd=new SqlCommand(sql,cn))
                {
                    cn.Open();
                    cmd.Parameters.AddWithValue("@id",_id);
                    if(key!=null) cmd.Parameters.AddWithValue("@key",key);
                    Assert.That(cmd.ExecuteNonQuery(),Is.EqualTo(1));
                }
            }
        }

        [TestCase("replaced")]
        [TestCase("lost-ack")]
        public async Task StrictRolloverConfirmsOnlyOldGenerationsAndNeverRetriesLostAck(string scenario)
        {
            string cs=EdgeConnection("_StrictRollover"+scenario.Replace("-",""));
            const string name="hs_khoi6",peer="192.0.2.216";
            string password=Guid.NewGuid().ToString("N");
            var fixture=await SeedEdgeUser(cs,name,password);
            var keys=LocalLoginThrottle.BucketKeys(fixture.Item1,name,peer);
            var seedCpu=new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromSeconds(5));
            // Prior actual wrong proof is an independent charge, never refundable by
            // either the queued old admission or its eventual fresh admission.
            await Denied(cs,seedCpu,new LoginDeviceAttempt{IpAddress=peer},password+"-wrong",PasswordWorkAdmission.Acquired,true);
            Assert.That(await ReadEdgeCounts(cs,fixture.Item1,name,peer),Is.EqualTo(new[]{1,1,1,1}));
            await SetBurstExpiry(cs,keys[3],3);
            DateTime oldExpiry=await ReadBurstExpiry(cs,keys[3]);
            var gate=new LocalLoginPasswordWorkGate(1,2,TimeSpan.FromSeconds(15));
            var ingress=new LocalLoginAdmissionGate(1,2,TimeSpan.FromSeconds(20));
            using(var cancellation=new CancellationTokenSource())
            using(var held=await gate.TryEnterAsync(CancellationToken.None))
            {
                var attempt=new LoginDeviceAttempt{IpAddress=peer,PasswordWorkCancellation=cancellation.Token};
                var session=new TestSession();
                var observer=new StrictRolloverObserver(cs,scenario,fixture.Item1,name,peer,keys,oldExpiry);
                DbInterception.Add(observer);
                try
                {
                    using(var db=Open(cs))
                    {
                        var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),new AuthVerificationService(db,session),null,gate,ingress);
                        var pending=service.SignInLocalAsync(new LoginViewModel{UsernameOrEmail=name,Password=password},attempt);
                        try
                        {
                            await WaitForQueuedRequest(gate,pending);
                            Assert.That(await ReadEdgeCounts(cs,fixture.Item1,name,peer),Is.EqualTo(new[]{2,2,2,2}));
                            bool replaced=scenario=="replaced";
                            if(replaced)
                            {
                                var timer=System.Diagnostics.Stopwatch.StartNew();
                                while(!(attempt.FreshReservationRetryCount==1 && gate.Outstanding==2) &&
                                    !pending.IsCompleted && timer.Elapsed<TimeSpan.FromSeconds(10)) await Task.Delay(10);
                                Assert.That(pending.IsCompleted,Is.False);
                                Assert.That(attempt.FreshReservationRetryCount,Is.EqualTo(1));
                                Assert.That(observer.ConfirmedRefunds,Is.EqualTo(1));
                                Assert.That(observer.OrdinaryReleases,Is.Zero);
                                Assert.That(observer.Reserves,Is.EqualTo(2));
                                Assert.That(observer.RawReplacementReserves,Is.EqualTo(1));
                                Assert.That(observer.StrictNoOpObserved,Is.True);
                                Assert.That(await ReadBurstExpiry(cs,keys[3]),Is.EqualTo(observer.FreshExpiry));
                                // The second normal reservation is now in-flight as well.
                                Assert.That(await ReadEdgeCounts(cs,fixture.Item1,name,peer),Is.EqualTo(new[]{3,3,3,2}));
                                held.Dispose();
                            }
                            var result=await pending;
                            Assert.That(result.IsSuccess,Is.EqualTo(replaced));
                            Assert.That(attempt.PasswordProofStarted,Is.EqualTo(replaced));
                            Assert.That(session.GetCurrentSession()!=null,Is.EqualTo(replaced));
                            Assert.That(observer.ConfirmedRefunds,Is.EqualTo(1));
                            Assert.That(observer.Reserves,Is.EqualTo(replaced?2:1));
                            Assert.That(observer.OrdinaryReleases,Is.EqualTo(replaced?1:0));
                            Assert.That(attempt.FreshReservationRetryCount,Is.EqualTo(replaced?1:0));
                            if(replaced)
                            {
                                Assert.That(observer.AckLostInjected,Is.False);
                                Assert.That(await ReadEdgeCounts(cs,fixture.Item1,name,peer),Is.EqualTo(new[]{2,2,2,1}));
                                Assert.That(await ReadBurstExpiry(cs,keys[3]),Is.EqualTo(observer.FreshExpiry));
                                using(var check=Open(cs))
                                {
                                    var user=await check.Users.AsNoTracking().SingleAsync(u=>u.Id==fixture.Item1);
                                    Assert.That(user.ActiveSessionStamp,Is.EqualTo(user.SecurityStamp));
                                    Assert.That(user.PasswordHash,Does.StartWith(PasswordHasherHelper.CurrentIterations+"."));
                                }
                                TestContext.WriteLine("Strict expired replacement: unrelated raw normal admission=1, confirmed no-op fresh burst, independent charge preserved [2,2,2,1], second proof once.");
                            }
                            else
                            {
                                Assert.That(observer.AckLostInjected,Is.True);
                                Assert.That(result.Message,Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
                                Assert.That(await ReadEdgeCounts(cs,fixture.Item1,name,peer),Is.EqualTo(new[]{1,1,1,1}));
                                await CheckUnchanged(cs,fixture.Item1,fixture.Item2,fixture.Item3);
                                TestContext.WriteLine("Strict lost post-COMMIT ACK: independently observed [1,1,1,1], old refund once, no fallback/re-reserve/proof/session.");
                            }
                        }
                        finally
                        {
                            cancellation.Cancel(); held.Dispose();
                            try { await pending; } catch {}
                        }
                    }
                }
                finally { DbInterception.Remove(observer); }
            }
            Assert.That(gate.Outstanding,Is.Zero);
            Assert.That(ingress.Outstanding,Is.Zero);
        }

        private sealed class StrictRolloverObserver:DbCommandInterceptor
        {
            private readonly string _cs,_scenario,_name,_peer;
            private readonly int _id;
            private readonly string[] _keys;
            private readonly DateTime _oldExpiry;
            private int _reserves,_confirmed,_ordinary,_rawReplacement,_strictNoOp,_ackLost;
            internal int Reserves=>Volatile.Read(ref _reserves);
            internal int ConfirmedRefunds=>Volatile.Read(ref _confirmed);
            internal int OrdinaryReleases=>Volatile.Read(ref _ordinary);
            internal int RawReplacementReserves=>Volatile.Read(ref _rawReplacement);
            internal bool StrictNoOpObserved=>Volatile.Read(ref _strictNoOp)==1;
            internal bool AckLostInjected=>Volatile.Read(ref _ackLost)==1;
            internal DateTime FreshExpiry { get; private set; }

            internal StrictRolloverObserver(string cs,string scenario,int id,string name,string peer,string[] keys,DateTime expiry)
            {_cs=cs;_scenario=scenario;_id=id;_name=name;_peer=peer;_keys=keys;_oldExpiry=expiry;}

            public override void ReaderExecuting(DbCommand command,DbCommandInterceptionContext<DbDataReader> context)
            {
                if(command.CommandText==LocalLoginThrottle.ReserveSql)
                    Interlocked.Increment(ref _reserves);
                else if(command.CommandText==LocalLoginThrottle.ConfirmedUnusedRefundSql)
                {
                    Interlocked.Increment(ref _confirmed);
                    if(_scenario=="replaced") ReserveIntoAlreadyExpiredBurst();
                }
                else if(command.CommandText==LocalLoginThrottle.GenerationRemainingSql && _scenario=="replaced")
                {
                    // This SQL clock call only occurs after the confirmed old refund
                    // finished. Read its committed effects independently before the
                    // next normal reserve takes place.
                    Assert.That(RawCounts(),Is.EqualTo(new[]{2,2,2,1}));
                    Assert.That(RawBurstExpiry(),Is.EqualTo(FreshExpiry));
                    Interlocked.Exchange(ref _strictNoOp,1);
                }
            }

            public override void ReaderExecuted(DbCommand command,DbCommandInterceptionContext<DbDataReader> context)
            {
                if(command.CommandText!=LocalLoginThrottle.ConfirmedUnusedRefundSql || _scenario!="lost-ack") return;
                // The SQL batch emits its positive bit only after COMMIT. Observe
                // that output plus independently visible committed counts, then
                // simulate a client/application-layer acknowledgment loss BEFORE
                // EF materializes the bit. This is not an actual network outage.
                Assert.That(context.Exception,Is.Null);
                var reader=context.Result;
                Assert.That(reader,Is.Not.Null);
                try
                {
                    Assert.That(reader.Read(),Is.True);
                    Assert.That(reader.GetBoolean(0),Is.True);
                    Assert.That(RawCounts(),Is.EqualTo(new[]{1,1,1,1}));
                }
                finally { reader.Dispose(); }
                Interlocked.Exchange(ref _ackLost,1);
                throw new InvalidOperationException("Synthetic loss of already-committed unused refund acknowledgment.");
            }

            public override void NonQueryExecuting(DbCommand command,DbCommandInterceptionContext<int> context)
            {
                if(command.CommandText==LocalLoginThrottle.ReleaseSql) Interlocked.Increment(ref _ordinary);
            }

            private void ReserveIntoAlreadyExpiredBurst()
            {
                // Models another in-flight admitted request. Run exactly the normal
                // production parameterized SQL reserve on a separate private connection
                // after actual SQL-clock expiry (rather than writing counters directly).
                using(var cn=new SqlConnection(_cs))
                {
                    cn.Open();
                    using(var clock=new SqlCommand("SELECT DATEDIFF(millisecond,SYSUTCDATETIME(),@expiry)",cn))
                    {
                        clock.Parameters.Add(new SqlParameter("@expiry",System.Data.SqlDbType.DateTime2){Scale=3,Value=_oldExpiry});
                        int remaining=Convert.ToInt32(clock.ExecuteScalar());
                        Assert.That(remaining,Is.LessThan(1000),"fixture conservatively bounded SQL-clock catch-up");
                        if(remaining>=0) Thread.Sleep(remaining+10);
                        Assert.That(Convert.ToInt32(clock.ExecuteScalar()),Is.LessThanOrEqualTo(0));
                    }
                    using(var reserve=new SqlCommand(LocalLoginThrottle.ReserveSql,cn))
                    {
                        reserve.CommandTimeout=15;
                        reserve.Parameters.AddRange(LocalLoginThrottle.ReserveParameters(_id,_name,_peer));
                        int rows=0;
                        using(var reader=reserve.ExecuteReader())
                        {
                            while(reader.Read())
                            {
                                rows++;
                                if(reader.GetInt32(2)==1) FreshExpiry=reader.GetDateTime(1);
                            }
                        }
                        Assert.That(rows,Is.EqualTo(4));
                        Assert.That(FreshExpiry,Is.GreaterThan(_oldExpiry));
                        Interlocked.Increment(ref _rawReplacement);
                    }
                }
                Assert.That(RawCounts(),Is.EqualTo(new[]{3,3,3,1}));
            }

            private int[] RawCounts()
            {
                var counts=new int[_keys.Length];
                using(var cn=new SqlConnection(_cs))
                {
                    cn.Open();
                    for(int i=0;i<_keys.Length;i++)
                        using(var cmd=new SqlCommand(@"SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@key),0)",cn))
                        {
                            cmd.Parameters.Add(new SqlParameter("@key",System.Data.SqlDbType.Char,64){Value=_keys[i]});
                            counts[i]=Convert.ToInt32(cmd.ExecuteScalar());
                        }
                }
                return counts;
            }

            private DateTime RawBurstExpiry()
            {
                using(var cn=new SqlConnection(_cs))
                using(var cmd=new SqlCommand("SELECT ExpiresAtUtc FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@key",cn))
                {
                    cn.Open();
                    cmd.Parameters.Add(new SqlParameter("@key",System.Data.SqlDbType.Char,64){Value=_keys[3]});
                    return (DateTime)cmd.ExecuteScalar();
                }
            }
        }

        private static string EdgeConnection(string suffix)
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty);
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += suffix;
            string cs=sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase=new DbConnectionInfo(cs,"System.Data.SqlClient") }).Update();
            return cs;
        }

        private static async Task<Tuple<int,string,string>> SeedEdgeUser(string cs, string name, string password)
        {
            string legacy = PasswordHasherHelper.HashSecret(password,10000);
            using (var db = Open(cs))
            {
                var user=await db.Users.SingleAsync(u=>u.Username==name);
                user.PasswordHash=legacy;
                user.ActivationCodeHash=null;
                user.IsActive=true;
                LoginDeviceGuardService.EndSession(user);
                await db.SaveChangesAsync();
                return Tuple.Create(user.Id, legacy, user.SecurityStamp);
            }
        }

        private static async Task WaitForQueuedRequest(LocalLoginPasswordWorkGate gate, Task pending)
        {
            var timer=System.Diagnostics.Stopwatch.StartNew();
            while (gate.Outstanding != 2 && !pending.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(10);
            Assert.That(pending.IsCompleted, Is.False, "request must still wait without CPU proof");
            Assert.That(gate.Outstanding, Is.EqualTo(2), "one held permit plus one waiter");
        }

        private static async Task<int[]> ReadEdgeCounts(string cs, int id, string name, string peer)
        {
            using (var db=Open(cs))
            {
                var keys = LocalLoginThrottle.BucketKeys(id,name,peer);
                var counts = new int[keys.Length];
                for(int i=0;i<keys.Length;i++)
                    counts[i]=await db.Database.SqlQuery<int>("SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0),0)",keys[i]).SingleAsync();
                return counts;
            }
        }

        private static async Task<DateTime> ReadBurstExpiry(string cs, string burst)
        {
            using (var db=Open(cs))
                return await db.Database.SqlQuery<DateTime>("SELECT ExpiresAtUtc FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0",burst).SingleAsync();
        }

        private static async Task SetBurstExpiry(string cs, string burst, int seconds)
        {
            using (var db=Open(cs))
                Assert.That(await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.LocalLoginThrottleBuckets SET ExpiresAtUtc=DATEADD(second,@p0,SYSUTCDATETIME()) WHERE BucketKey=@p1",seconds,burst),Is.EqualTo(1));
        }

        private sealed class CancelAtUserRowLock : DbCommandInterceptor
        {
            private readonly CancellationTokenSource _cancellation;
            internal bool Fired;
            internal CancelAtUserRowLock(CancellationTokenSource cancellation) { _cancellation=cancellation; }
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if (Fired || !command.CommandText.Contains("SELECT Id FROM dbo.Users WITH (UPDLOCK, ROWLOCK)")) return;
                Fired=true;
                _cancellation.Cancel();
            }
        }

        private static async Task Denied(string cs,LocalLoginPasswordWorkGate gate,LoginDeviceAttempt attempt,
            string password,PasswordWorkAdmission outcome,bool started,LocalLoginAdmissionGate ingress=null)
        {
            using(var db=Open(cs))
            {
                var session=new TestSession();
                var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),
                    new AuthVerificationService(db,session),null,gate,ingress);
                var result=await service.SignInLocalAsync(new LoginViewModel
                    {UsernameOrEmail="hs_khoi6",Password=password},attempt);
                Assert.That(result.IsSuccess,Is.False);
                Assert.That(result.Message,Is.EqualTo(LocalLoginThrottle.InvalidCredentials));
                Assert.That(session.GetCurrentSession(),Is.Null);
                Assert.That(attempt.PasswordWorkOutcome,Is.EqualTo(outcome));
                Assert.That(attempt.PasswordProofStarted,Is.EqualTo(started));
            }
        }
        private static async Task CheckUnchanged(string cs,int id,string hash,string stamp)
        {
            using(var db=Open(cs))
            {
                var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==id);
                Assert.That(user.PasswordHash,Is.EqualTo(hash));
                Assert.That(user.SecurityStamp,Is.EqualTo(stamp));
                Assert.That(user.ActiveSessionStamp,Is.Null);
            }
        }
        private static async Task CheckBuckets(string cs,int id,string name,string peer,int count)
        {
            using(var db=Open(cs))
                foreach(string key in LocalLoginThrottle.BucketKeys(id,name,peer))
                    Assert.That(await db.Database.SqlQuery<int>(
                        "SELECT COALESCE((SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0),0)",key)
                        .SingleAsync(),Is.EqualTo(count));
        }
        private static ItExamDbContext Open(string cs)
        {var db=new ItExamDbContext();db.Database.Connection.ConnectionString=cs;return db;}

        private sealed class TestSession:ISessionHelper
        {
            private UserSessionModel _session;
            public UserSessionModel GetCurrentSession()=>_session;
            public void SetSession(UserSessionModel session)=>_session=session;
            public void SetAuthCookie(UserSessionModel session){}
            public void RenewAuthCookie(string username,TimeSpan minimumLifetime){}
            public void ClearSession()=>_session=null;
        }
    }
}
