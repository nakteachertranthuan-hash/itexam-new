using System;
using System.Data.Entity;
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
                await Denied(cs,gate,new LoginDeviceAttempt { IpAddress=peer,PasswordWorkCancellation=canceled.Token },
                    password,PasswordWorkAdmission.Cancelled,false);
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
            await CheckBuckets(cs,id,name,peer,1); // prior real wrong proof remains
            using(var db=Open(cs))
            {
                var user=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==id);
                Assert.That(user.PasswordHash,Does.StartWith(PasswordHasherHelper.CurrentIterations+"."));
                Assert.That(user.ActiveSessionStamp,Is.EqualTo(user.SecurityStamp));
            }
        }

        private static async Task Denied(string cs,LocalLoginPasswordWorkGate gate,LoginDeviceAttempt attempt,
            string password,PasswordWorkAdmission outcome,bool started)
        {
            using(var db=Open(cs))
            {
                var session=new TestSession();
                var service=new AccountOrchestratorService(db,session,new AuthProviderFactory(),
                    new AuthVerificationService(db,session),null,gate);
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
