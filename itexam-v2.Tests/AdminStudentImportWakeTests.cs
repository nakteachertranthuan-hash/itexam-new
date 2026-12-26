using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    public sealed partial class AdminStudentImportBatchLifecycleTests
    {
        private static string WakeFixture(string suffix)
        {
            if(suffix!="Concurrency"&&suffix!="Unknown"&&suffix!="Stops")throw new InvalidOperationException();
            var sql=new SqlConnectionStringBuilder(HandoffSql());
            sql.InitialCatalog+="_Wake"+suffix;
            new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();
            return sql.ConnectionString;
        }
        private sealed class WakeSeed
        {
            internal int School;internal string Year,Class,Prefix;
            internal WakeSeed(string cs)
            {
                using(var db=Open(cs))
                {School=db.Schools.Single().Id;var c=db.Classes.First(x=>x.SchoolId==School&&x.IsActive);Year=c.SchoolYear;Class=c.ClassName;}
                Prefix="wake.qa."+Guid.NewGuid().ToString("N")+".";
            }
        }
        private static async Task<PreparedImportAdmission> WakeAdmit(string cs,WakeSeed seed,string tag,int amount,string cls=null)
        {
            var a=Owner(cs,seed.School,seed.Year);
            return await AdmitWorkbook(cs,a,Rows(amount,seed.Prefix+tag+".",new[]{cls??seed.Class}));
        }
        private static AdminStudentImportWake Wake(string cs,Func<AdminStudentImportLedgerStore,PreparedImportBatch,ImportBatchResult> commit=null) =>
            new AdminStudentImportWake(()=>Open(cs),commit);

        [Test]
        public async Task DurableWakeClaimsOneBatchAcrossIndependentWorkersAndReleasesExactContinuation()
        {
            string cs=WakeFixture("Concurrency");var seed=new WakeSeed(cs);
            var job=await WakeAdmit(cs,seed,"concurrent",53);
            PreparedImportBatch firstBatch=null;int executions=0;
            using(var entered=new ManualResetEventSlim(false))
            using(var go=new ManualResetEventSlim(false))
            {
                var first=Wake(cs,(store,batch)=>{
                    firstBatch=batch;Interlocked.Increment(ref executions);entered.Set();
                    if(!go.Wait(TimeSpan.FromSeconds(30)))return new ImportBatchResult(ImportBatchDecision.Unknown);
                    return store.CommitBatchWithKnownFallback(batch);
                });
                var running=Task.Run(()=>first.RunOnce(CancellationToken.None));
                ImportWakeReport second;
                try
                {
                    Assert.That(entered.Wait(TimeSpan.FromSeconds(30)),Is.True);
                    Assert.That(first.RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Deferred));
                    second=Wake(cs).RunOnce(CancellationToken.None);
                    Assert.That(second.State==ImportWakeState.Idle&&second.BatchRows==0,Is.True);
                    AssertCounts(cs,job.JobId,0,0,0,53);
                }
                finally{go.Set();}
                var result=await running;
                Assert.That(result.State==ImportWakeState.Progress&&result.BatchRows==50&&executions==1,Is.True);
            }
            AssertCounts(cs,job.JobId,50,0,0,3);
            var firstRows=HandoffRows(cs,job.JobId);var state=HandoffState(cs,job.JobId);
            Assert.That(state.State==0&&!state.Lease.HasValue&&state.Processed==50,Is.True);
            using(var db=Open(cs))Assert.That(Store(db).ReleaseWakeContinuation(firstBatch),Is.False,"Old lease cannot release successor.");
            await Task.Delay(1500); // bounded real SQL continuation delay
            var secondWake=Wake(cs).RunOnce(CancellationToken.None);
            Assert.That(secondWake.State==ImportWakeState.Completed&&secondWake.BatchRows==3,Is.True);
            AssertCounts(cs,job.JobId,53,0,0,0);
            var final=HandoffRows(cs,job.JobId);
            Assert.That(EqualRows(firstRows.Take(50).ToArray(),final.Take(50).ToArray()),Is.True);
            Assert.That(final.Select(x=>x.UserId).Distinct().Count()==53&&HandoffUsers(cs,seed.Prefix)==53,Is.True);
            Assert.That(final.Select(x=>x.PasswordHash).Distinct(StringComparer.Ordinal).Count(),Is.EqualTo(1));
            TestContext.Progress.WriteLine("Dormant wake: two independent SQL claimants, one 50-row batch; exact continuation 3; stale release denied.");
        }

        [Test]
        public async Task DurableWakeUnknownCommitObservesLedgerAndResumesOnlyAfterRealLeaseExpiry()
        {
            string cs=WakeFixture("Unknown");var seed=new WakeSeed(cs);
            var after=await WakeAdmit(cs,seed,"after",53);int commits=0;
            var lostReply=Wake(cs,(store,batch)=>{
                Interlocked.Increment(ref commits);
                if(store.CommitBatchWithKnownFallback(batch).Decision!=ImportBatchDecision.Accepted)return new ImportBatchResult(ImportBatchDecision.Denied);
                throw new InvalidOperationException("Synthetic lost reply after actual commit");
            });
            var first=lostReply.RunOnce(CancellationToken.None);
            Assert.That(first.State==ImportWakeState.Uncertain&&first.Observation==ImportWakeObservation.Committed&&first.BatchRows==50&&commits==1,Is.True);
            var before=HandoffState(cs,after.JobId);var beforeRows=HandoffRows(cs,after.JobId);
            Assert.That(before.State==1&&before.Lease.HasValue&&before.Processed==50,Is.True);
            AssertCounts(cs,after.JobId,50,0,0,3);
            Assert.That(lostReply.RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Idle));
            Assert.That(commits,Is.EqualTo(1));

            var rollback=await WakeAdmit(cs,seed,"rollback",2);
            Execute(cs,@"CREATE TRIGGER dbo.QA_WakeReceiptFault ON dbo.AdminStudentImportRows AFTER UPDATE AS
BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE Outcome IN(1,2)) THROW 51092,'Synthetic wake receipt fault',1; END;");
            try
            {
                var result=Wake(cs).RunOnce(CancellationToken.None);
                Assert.That(result.State==ImportWakeState.Uncertain&&result.Observation==ImportWakeObservation.Pending&&result.BatchRows==2,Is.True);
            }
            finally{Execute(cs,"DROP TRIGGER dbo.QA_WakeReceiptFault;");}
            AssertCounts(cs,rollback.JobId,0,0,0,2);Assert.That(HandoffUsers(cs,seed.Prefix+"rollback."),Is.Zero);
            var rolled=HandoffState(cs,rollback.JobId);Assert.That(rolled.State==1&&rolled.Lease.HasValue,Is.True);
            Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Idle));
            Assert.That(EqualState(before,HandoffState(cs,after.JobId))&&EqualRows(beforeRows,HandoffRows(cs,after.JobId)),Is.True);
            var clock=Stopwatch.StartNew();
            while((!LeaseExpired(cs,after.JobId,before.Lease.Value)||!LeaseExpired(cs,rollback.JobId,rolled.Lease.Value))&&clock.Elapsed<TimeSpan.FromSeconds(130))
                await Task.Delay(300);
            Assert.That(LeaseExpired(cs,after.JobId,before.Lease.Value)&&LeaseExpired(cs,rollback.JobId,rolled.Lease.Value),Is.True);
            var next=Wake(cs);var one=next.RunOnce(CancellationToken.None);var two=next.RunOnce(CancellationToken.None);
            Assert.That(one.State==ImportWakeState.Completed&&two.State==ImportWakeState.Completed&&one.BatchRows+two.BatchRows==5,Is.True);
            AssertCounts(cs,after.JobId,53,0,0,0);AssertCounts(cs,rollback.JobId,2,0,0,0);
            Assert.That(EqualRows(beforeRows.Take(50).ToArray(),HandoffRows(cs,after.JobId).Take(50).ToArray()),Is.True);
            Assert.That(HandoffUsers(cs,seed.Prefix),Is.EqualTo(55));
            TestContext.Progress.WriteLine("Dormant wake lost reply and actual SQL rollback: exact committed/pending observation, no same-wake retry, natural expiry then 5 outstanding rows exactly once.");
        }

        [Test]
        public async Task DurableWakeStopsOnlyProvenScopeAndPreservesUncertainCipherAndFairness()
        {
            string cs=WakeFixture("Stops");var seed=new WakeSeed(cs);
            // Application stop is not explicit user cancel.
            var cancelled=await WakeAdmit(cs,seed,"cancel",53);
            using(var token=new CancellationTokenSource())
            {
                token.Cancel();
                Assert.That(Wake(cs).RunOnce(token.Token).State,Is.EqualTo(ImportWakeState.Deferred));
                AssertCounts(cs,cancelled.JobId,0,0,0,53);
            }
            var cancelWake=Wake(cs,(store,batch)=>{
                var result=store.CommitBatchWithKnownFallback(batch);
                using(var db=Open(cs))if(!Store(db).RequestCancel(cancelled.JobId,cancelled.Authority))return new ImportBatchResult(ImportBatchDecision.Unknown);
                return result;
            });
            var cancel=cancelWake.RunOnce(CancellationToken.None);
            Assert.That(cancel.State==ImportWakeState.Stopped&&cancel.BatchRows==50,Is.True);
            AssertCounts(cs,cancelled.JobId,50,0,3,0);
            Assert.That(HandoffRows(cs,cancelled.JobId).Take(50).All(x=>x.Outcome==1&&x.Result!=null),Is.True);
            var revoked=await WakeAdmit(cs,seed,"revoked",1);
            Execute(cs,"UPDATE dbo.Users SET SecurityStamp=@stamp WHERE Id=@owner;",new SqlParameter("@stamp",Guid.NewGuid().ToString("N")),new SqlParameter("@owner",revoked.Authority.OwnerId));
            Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Stopped));
            AssertCounts(cs,revoked.JobId,0,0,1,0);
            var overdue=await WakeAdmit(cs,seed,"deadline",1);
            // Private synthetic coherent past times only, not a production clock
            // change; actual natural lease-expiry proof runs in a separate case.
            Execute(cs,@"DECLARE @now datetime2=SYSUTCDATETIME();
UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-25,@now),AvailableAtUtc=DATEADD(hour,-25,@now),
DeadlineUtc=DATEADD(hour,-1,@now) WHERE JobId=@id;",new SqlParameter("@id",overdue.JobId));
            Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Stopped));
            AssertCounts(cs,overdue.JobId,0,0,1,0);

            var school=await WakeAdmit(cs,seed,"school",1);
            Execute(cs,"UPDATE dbo.Schools SET IsActive=0 WHERE Id=@id;",new SqlParameter("@id",seed.School));
            try
            {
                Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Stopped));
                AssertCounts(cs,school.JobId,0,0,1,0);
            }
            finally{Execute(cs,"UPDATE dbo.Schools SET IsActive=1 WHERE Id=@id;",new SqlParameter("@id",seed.School));}

            string cls="Wake scope "+Guid.NewGuid().ToString("N").Substring(0,8);int cid;
            using(var db=Open(cs))
            {var c=new SchoolClass{SchoolId=seed.School,SchoolYear=seed.Year,ClassName=cls,Grade=GradeLevel.Grade6,IsActive=true};db.Classes.Add(c);db.SaveChanges();cid=c.Id;}
            var scope=await WakeAdmit(cs,seed,"scope",2,cls);
            Execute(cs,"UPDATE dbo.Classes SET IsActive=0 WHERE Id=@id;",new SqlParameter("@id",cid));
            var scopeResult=Wake(cs).RunOnce(CancellationToken.None);
            Assert.That(scopeResult.State==ImportWakeState.Stopped&&scopeResult.BatchRows==2,Is.True);
            AssertCounts(cs,scope.JobId,0,0,2,0);Assert.That(HandoffUsers(cs,seed.Prefix+"scope."),Is.Zero);

            // One tampered cipher with correct SQL digest models unusable key/
            // ciphertext, not a definitive malformed authenticated frame. It
            // must remain pending, not be silently discarded/marked error.
            var unreadable=await WakeAdmit(cs,seed,"unreadable",1);
            var cipher=HandoffRows(cs,unreadable.JobId).Single().Input;cipher[0]^=1;
            Execute(cs,@"UPDATE dbo.AdminStudentImportRows SET InputCipher=@cipher,InputCipherSha256=HASHBYTES('SHA2_256',@cipher)
WHERE JobId=@id AND RowOrdinal=1;",new SqlParameter("@cipher",System.Data.SqlDbType.VarBinary,-1){Value=cipher},new SqlParameter("@id",unreadable.JobId));
            var unreadableState=HandoffRows(cs,unreadable.JobId);
            Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Uncertain));
            AssertCounts(cs,unreadable.JobId,0,0,0,1);
            Assert.That(EqualRows(unreadableState,HandoffRows(cs,unreadable.JobId)),Is.True);
            Assert.That(HandoffState(cs,unreadable.JobId).State,Is.EqualTo((byte)1));

            // Reconciliation mismatch in one oldest job cannot starve healthy
            // later admission. No attempted repair or mutation of bad metadata.
            var corrupt=await WakeAdmit(cs,seed,"corrupt",2);
            Execute(cs,"UPDATE dbo.AdminStudentImportJobs SET ProcessedRows=1,CreatedRows=1 WHERE JobId=@id;",new SqlParameter("@id",corrupt.JobId));
            var corruptState=HandoffState(cs,corrupt.JobId);var corruptRows=HandoffRows(cs,corrupt.JobId);
            var healthy=await WakeAdmit(cs,seed,"healthy",2);
            Assert.That(Wake(cs).RunOnce(CancellationToken.None).State,Is.EqualTo(ImportWakeState.Completed));
            AssertCounts(cs,healthy.JobId,2,0,0,0);
            Assert.That(EqualState(corruptState,HandoffState(cs,corrupt.JobId))&&EqualRows(corruptRows,HandoffRows(cs,corrupt.JobId)),Is.True);
            Assert.That(HandoffUsers(cs,seed.Prefix+"corrupt."),Is.Zero);

            // Age only two private terminal fixture receipts; one maintenance
            // item per wake, no account or active/unpurged metadata deletion.
            Execute(cs,@"DECLARE @past datetime2=DATEADD(day,-8,SYSUTCDATETIME());
UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-1,@past),DeadlineUtc=DATEADD(hour,23,@past),
CompletedAtUtc=@past,ReceiptExpiresAtUtc=DATEADD(minute,30,@past),MetadataExpiresAtUtc=DATEADD(day,7,@past)
WHERE JobId IN(@a,@b);",new SqlParameter("@a",cancelled.JobId),new SqlParameter("@b",healthy.JobId));
            var maintenance=Wake(cs);int total=HandoffUsers(cs,seed.Prefix);
            for(int i=0;i<4;i++)
            {
                Assert.That(maintenance.RunOnce(CancellationToken.None).MaintenanceChanged,Is.True);
                using(var db=Open(cs))
                {
                    var retained=db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId IN(@p0,@p1)",cancelled.JobId,healthy.JobId).Single();
                    var unpurged=db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId IN(@p0,@p1) AND PurgedAtUtc IS NULL",cancelled.JobId,healthy.JobId).Single();
                    Assert.That(retained+unpurged,Is.EqualTo(3-i),"One exact purge or metadata deletion per wake.");
                }
                Assert.That(HandoffUsers(cs,seed.Prefix),Is.EqualTo(total));
            }
            TestContext.Progress.WriteLine("Dormant wake: cancel after 50, revoked/deadline/stale class hold, unreadable cipher preserved, corrupt oldest skipped, one retention action/wake, no account deletion.");
        }
    }
}
