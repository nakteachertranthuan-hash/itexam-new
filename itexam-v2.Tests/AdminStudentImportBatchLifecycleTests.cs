using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture,NonParallelizable]
    public sealed partial class AdminStudentImportBatchLifecycleTests
    {
        private static byte[] Hash(string value)=>AdminStudentImportEnvelopeProtector.Digest(Encoding.UTF8.GetBytes(value));
        private static ItExamDbContext Open(string cs){var db=new ItExamDbContext();db.Database.Connection.ConnectionString=cs;return db;}
        private static string Fixture()
        {
            string raw=Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL");Assert.That(raw,Is.Not.Null.And.Not.Empty);
            var sql=new SqlConnectionStringBuilder(raw);
            Assert.That(sql.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);Assert.That(sql.IntegratedSecurity,Is.True);
            Assert.That(sql.InitialCatalog,Does.StartWith("ITExam_UserImport_"));Assert.That(sql.AttachDBFilename,Is.Empty);Assert.That(sql.FailoverPartner,Is.Empty);
            sql.InitialCatalog+="_BatchLifecycle";
            new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();
            return sql.ConnectionString;
        }
        private static AdminStudentImportLedgerStore Store(ItExamDbContext db)=>new AdminStudentImportLedgerStore(db);
        private static ImportLedgerAuthority Owner(string cs,int school,string year)
        {
            using(var db=Open(cs))
            {
                var stamp=Guid.NewGuid().ToString("N");var name="batch.qa."+Guid.NewGuid().ToString("N");
                var u=new AppUser{Username=name,FullName="Synthetic batch owner",Email=name+"@example.test",Role=UserRole.Admin,SchoolId=school,
                    SecurityStamp=stamp,ActiveSessionStamp=stamp,ActiveSessionLastActivityAt=DateTime.UtcNow.AddHours(-3)};
                db.Users.Add(u);db.SaveChanges();return new ImportLedgerAuthority(u.Id,school,school,year,Hash(Guid.NewGuid().ToString("N")),Hash(stamp));
            }
        }
        private static byte[] Workbook(IReadOnlyList<string[]> rows)
        {
            using(var wb=new XLWorkbook())
            {
                var ws=wb.Worksheets.Add(AdminUserImport.DataSheet);
                for(int i=0;i<AdminUserImport.Headers.Length;i++)ws.Cell(1,i+1).Value=AdminUserImport.Headers[i];
                for(int i=0;i<rows.Count;i++)for(int j=0;j<rows[i].Length;j++)ws.Cell(i+2,j+1).SetValue(rows[i][j]??"");
                using(var m=new MemoryStream()){wb.SaveAs(m);return m.ToArray();}
            }
        }
        private static string[][] Rows(int count,string prefix,string[] classes)=>Enumerable.Range(1,count).Select(i=>
            new[]{i.ToString(),"HS",prefix+i,"Synthetic pupil "+i,classes[(i-1)%classes.Length],""}).ToArray();
        private static async Task<PreparedImportAdmission> AdmitWorkbook(string cs,ImportLedgerAuthority a,string[][] rows)
        {
            byte[] bytes=Workbook(rows);
            using(var db=Open(cs))
            {
                var parser=new AdminStudentImportWorkbookPreparation(db);
                byte[] ticket;
                using(var m=new MemoryStream(bytes,false))
                {var preview=await parser.PreviewAsync(m,"synthetic.xlsx",a,CancellationToken.None);Assert.That(preview.IsSuccess,Is.True);ticket=preview.Data.Ticket;}
                using(var m=new MemoryStream(bytes,false))
                {
                    var result=await parser.PrepareAsync(m,"synthetic.xlsx",a,ticket,CancellationToken.None);
                    Assert.That(result.IsSuccess,Is.True);
                    Assert.That(Store(db).Admit(result.Data).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
                    return result.Data;
                }
            }
        }
        private static Guid Claim(string cs,PreparedImportAdmission admission)
        {using(var db=Open(cs)){var lease=Store(db).Claim(admission.JobId,admission.Authority);Assert.That(lease.HasValue,Is.True);return lease.Value;}}
        private static PreparedImportBatch Prepare(string cs,PreparedImportAdmission admission,Guid lease)
        {using(var db=Open(cs)){var batch=Store(db).PreparePendingBatch(admission.JobId,lease,admission.Authority);Assert.That(batch,Is.Not.Null);return batch;}}
        private static int CountUsers(string cs,string username)
        {using(var db=Open(cs))return db.Users.Count(x=>x.Username==username);}
        private static void Execute(string cs,string sql,params SqlParameter[] parameters)
        {using(var c=new SqlConnection(cs)){c.Open();using(var cmd=c.CreateCommand()){cmd.CommandText=sql;cmd.Parameters.AddRange(parameters);cmd.ExecuteNonQuery();}}}
        private static AdminImportRowResult Decode(PreparedImportAdmission admission,int ordinal,byte[] cipher)
        {
            Assert.That(cipher,Is.Not.Null);Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(
                admission.Authority.Scope(admission.JobId,ordinal,ImportEnvelopeKind.Result),cipher,out var plain),Is.True);
            try{return JsonConvert.DeserializeObject<AdminImportRowResult>(Encoding.UTF8.GetString(plain));}
            finally{Array.Clear(plain,0,plain.Length);}
        }
        private static void AssertCounts(string cs,Guid job,int created,int errors,int stopped,int pending)
        {
            using(var db=Open(cs))
            {
                var counts=db.Database.SqlQuery<int>(@"SELECT CreatedRows FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",job).Single();
                Assert.That(counts,Is.EqualTo(created));
                Assert.That(db.Database.SqlQuery<int>("SELECT ErrorRows FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",job).Single(),Is.EqualTo(errors));
                Assert.That(db.Database.SqlQuery<int>("SELECT StoppedRows FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",job).Single(),Is.EqualTo(stopped));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=0",job).Single(),Is.EqualTo(pending));
            }
        }
        private static void AddConflict(string cs,AppUser wanted,bool usernameCollision)
        {
            using(var db=Open(cs))
            {
                string marker="batch.conflict."+Guid.NewGuid().ToString("N");
                db.Users.Add(new AppUser{Username=usernameCollision?wanted.Username:marker,FullName="Synthetic preexisting conflict",
                    Email=usernameCollision?marker+"@example.test":wanted.Email,Role=UserRole.Student,SchoolId=wanted.SchoolId,ClassId=wanted.ClassId});
                db.SaveChanges();
            }
        }
        private sealed class LedgerProofRow
        {
            public int Ordinal{get;set;} public byte Outcome{get;set;} public int? UserId{get;set;}
            public byte[] Cipher{get;set;} public string Username{get;set;} public string PasswordHash{get;set;} public string ActivationCodeHash{get;set;}
        }

        [Test]
        public async Task DurableMixedBatchRollbackFallbackLeaseCancelAndRetentionAreExact()
        {
            string cs=Fixture();int school;string year,cls;string prefix="batch.qa."+Guid.NewGuid().ToString("N")+".";
            using(var db=Open(cs))
            {school=db.Schools.Single().Id;var x=db.Classes.First(c=>c.SchoolId==school&&c.IsActive);year=x.SchoolYear;cls=x.ClassName;}
            var a=Owner(cs,school,year);
            var rows=Rows(4,prefix+"atomic.",new[]{cls});rows[1][4]=""; // exact invalid/error row
            var admission=await AdmitWorkbook(cs,a,rows);var lease=Claim(cs,admission);var batch=Prepare(cs,admission,lease);
            Assert.That(batch.Items.Count,Is.EqualTo(4));Assert.That(batch.Items.Count(x=>x.Error!=null),Is.EqualTo(1));
            // Known synthetic receipt trigger failure AFTER all user INSERTs;
            // Unknown must never cause automatic fallback or duplicate account.
            Execute(cs,@"CREATE TRIGGER dbo.QA_ImportBatchReceiptFault ON dbo.AdminStudentImportRows AFTER UPDATE AS
BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE Outcome IN(1,2)) THROW 51091,'Synthetic batch receipt fault',1; END;");
            try
            {
                using(var db=Open(cs))Assert.That(Store(db).CommitBatchWithKnownFallback(batch).Decision,Is.EqualTo(ImportBatchDecision.Unknown));
                AssertCounts(cs,admission.JobId,0,0,0,4);
                foreach(var item in batch.Items.Where(x=>x.Created!=null))Assert.That(CountUsers(cs,item.Created.Account.Username),Is.Zero);
            }
            finally{Execute(cs,"DROP TRIGGER dbo.QA_ImportBatchReceiptFault;");}
            // Authoritative reread after unknown confirms all exact original rows pending.
            using(var db=Open(cs))
            {
                var pending=Store(db).ReadPendingBatch(admission.JobId,lease,a);
                Assert.That(pending.Count,Is.EqualTo(4));
                for(int i=0;i<pending.Count;i++)Assert.That(AdminStudentImportEnvelopeProtector.SameDigest(pending[i].Digest,batch.Items[i].Pending.Digest),Is.True);
            }
            // Real post-preview collisions. Atomic batch must fully roll back on known
            // unique constraint before any fallback; preserve existing user and code.
            var usernameItem=batch.Items[0];var emailItem=batch.Items[2];var unchanged=batch.Items[3];
            AddConflict(cs,usernameItem.Created.Account,true);AddConflict(cs,emailItem.Created.Account,false);
            using(var db=Open(cs))
            {
                var result=Store(db).CommitBatch(batch);
                Assert.That(result.Decision,Is.EqualTo(ImportBatchDecision.ConstraintRolledBack));
                Assert.That(result.Constraint,Is.EqualTo(ImportBatchConstraint.Unique));
            }
            AssertCounts(cs,admission.JobId,0,0,0,4);
            Assert.That(CountUsers(cs,usernameItem.Created.Account.Username),Is.EqualTo(1));
            Assert.That(CountUsers(cs,emailItem.Created.Account.Username),Is.Zero);
            Assert.That(CountUsers(cs,unchanged.Created.Account.Username),Is.Zero);
            using(var db=Open(cs))Assert.That(Store(db).CommitBatchWithKnownFallback(batch).Decision,Is.EqualTo(ImportBatchDecision.Accepted));
            AssertCounts(cs,admission.JobId,2,2,0,0);
            using(var db=Open(cs))
            {
                var store=Store(db);var e1=Decode(admission,1,store.ReadErrorReceipt(admission.JobId,a,1));
                var e2=Decode(admission,2,store.ReadErrorReceipt(admission.JobId,a,2));
                Assert.That(e1.Status=="error"&&e1.ActivationCode==null&&e1.Message=="Tên đăng nhập \""+usernameItem.Created.Account.Username+"\" đã tồn tại.",Is.True);
                Assert.That(e2.Status=="error"&&e2.ActivationCode==null&&e2.Message=="Học sinh phải có lớp.",Is.True);
                Assert.That(store.ReadReceipt(admission.JobId,a,1),Is.Null);
                foreach(var item in new[]{emailItem,unchanged})
                {
                    var receipt=store.ReadReceipt(admission.JobId,a,item.Ordinal);Assert.That(receipt,Is.Not.Null);
                    Assert.That(receipt.Cipher.SequenceEqual(item.Created.ReceiptCipher),Is.True,"Original code receipt preserved after known email collision.");
                    var decoded=Decode(admission,item.Ordinal,receipt.Cipher);
                    var user=db.Users.Single(u=>u.Id==receipt.CreatedUserId);
                    Assert.That(user.Username==item.Created.Account.Username&&user.PasswordHash==item.Created.Account.PasswordHash&&
                        user.ActivationCodeHash==item.Created.Account.ActivationCodeHash,Is.True);
                    Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(decoded.ActivationCode),user.ActivationCodeHash),Is.True);
                    if(item==emailItem)Assert.That(user.Email!=item.Created.Account.Email,Is.True);
                    Assert.That(CountUsers(cs,user.Username),Is.EqualTo(1));
                }
                Assert.That(store.CommitBatch(batch).Decision,Is.EqualTo(ImportBatchDecision.Denied));
            }
            // Exact lease renewal/reclaim and cancellation race with a committed prefix.
            var cancel=await AdmitWorkbook(cs,a,Rows(3,prefix+"cancel.",new[]{cls}));
            var oldLease=Claim(cs,cancel);
            using(var db=Open(cs))
            {
                Assert.That(Store(db).RenewLease(cancel.JobId,oldLease,a),Is.True);
                Assert.That(Store(db).RenewLease(cancel.JobId,Guid.NewGuid(),a),Is.False);
                db.Database.ExecuteSqlCommand("UPDATE dbo.AdminStudentImportJobs SET LeaseUntilUtc=CreatedAtUtc WHERE JobId=@p0",cancel.JobId);
            }
            var newLease=Claim(cs,cancel);Assert.That(newLease,Is.Not.EqualTo(oldLease));
            using(var db=Open(cs))Assert.That(Store(db).RenewLease(cancel.JobId,oldLease,a),Is.False);
            var cb=Prepare(cs,cancel,newLease);
            using(var db=Open(cs))Assert.That(Store(db).CommitBatch(cb.Single(cb.Items[0])).Decision,Is.EqualTo(ImportBatchDecision.Accepted));
            var gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> Cancel(){await gate.Task;using(var db=Open(cs))return Store(db).RequestCancel(cancel.JobId,a);}
            async Task<ImportBatchDecision> Save(){await gate.Task;using(var db=Open(cs))return Store(db).CommitBatch(cb.Single(cb.Items[1])).Decision;}
            var cancelTask=Cancel();var saveTask=Save();gate.SetResult(true);await Task.WhenAll(cancelTask,saveTask);
            Assert.That(cancelTask.Result,Is.True);Assert.That(saveTask.Result==ImportBatchDecision.Accepted||saveTask.Result==ImportBatchDecision.Denied,Is.True);
            int completed=saveTask.Result==ImportBatchDecision.Accepted?2:1;
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.RenewLease(cancel.JobId,newLease,a),Is.False);
                Assert.That(store.CommitBatch(cb.Single(cb.Items[2])).Decision,Is.EqualTo(ImportBatchDecision.Denied));
                Assert.That(store.StopPending(cancel.JobId,oldLease,a,ImportStopReason.Cancelled),Is.False);
                Assert.That(store.StopPending(cancel.JobId,newLease,a,ImportStopReason.Cancelled),Is.True);
                Assert.That(store.ReadReceipt(cancel.JobId,a,1),Is.Not.Null);
                Assert.That(store.PurgeExpiredReceipt(cancel.JobId),Is.False);Assert.That(store.DeleteExpiredMetadata(cancel.JobId),Is.False);
            }
            AssertCounts(cs,cancel.JobId,completed,0,3-completed,0);
            foreach(var item in cb.Items)
                Assert.That(CountUsers(cs,item.Created.Account.Username),Is.EqualTo(item.Ordinal<=completed?1:0));
            // Shift only exact synthetic fixture's entire terminal timeline to
            // exercise real SQL TTL predicates without waiting 30min+7days.
            using(var db=Open(cs))
            {
                var store=Store(db);db.Database.ExecuteSqlCommand(@"UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-2,CreatedAtUtc),
DeadlineUtc=DATEADD(hour,-2,DeadlineUtc),CancelRequestedAtUtc=DATEADD(hour,-2,CancelRequestedAtUtc),CompletedAtUtc=DATEADD(hour,-2,CompletedAtUtc),
ReceiptExpiresAtUtc=DATEADD(hour,-2,ReceiptExpiresAtUtc),MetadataExpiresAtUtc=DATEADD(hour,-2,MetadataExpiresAtUtc) WHERE JobId=@p0",cancel.JobId);
                Assert.That(store.PurgeExpiredReceipt(cancel.JobId),Is.True);
                Assert.That(store.PurgeExpiredReceipt(cancel.JobId),Is.False);Assert.That(store.ReadReceipt(cancel.JobId,a,1),Is.Null);
                Assert.That(db.Database.SqlQuery<long>("SELECT ReservedCipherBytes FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",cancel.JobId).Single(),Is.Zero);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND (InputCipher IS NOT NULL OR ResultCipher IS NOT NULL)",cancel.JobId).Single(),Is.Zero);
                Assert.That(store.DeleteExpiredMetadata(cancel.JobId),Is.False);
                db.Database.ExecuteSqlCommand(@"UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(day,-8,CreatedAtUtc),
DeadlineUtc=DATEADD(day,-8,DeadlineUtc),CancelRequestedAtUtc=DATEADD(day,-8,CancelRequestedAtUtc),CompletedAtUtc=DATEADD(day,-8,CompletedAtUtc),
ReceiptExpiresAtUtc=DATEADD(day,-8,ReceiptExpiresAtUtc),MetadataExpiresAtUtc=DATEADD(day,-8,MetadataExpiresAtUtc) WHERE JobId=@p0",cancel.JobId);
                Assert.That(store.DeleteExpiredMetadata(cancel.JobId),Is.True);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",cancel.JobId).Single(),Is.Zero);
            }
            foreach(var item in cb.Items)Assert.That(CountUsers(cs,item.Created.Account.Username),Is.EqualTo(item.Ordinal<=completed?1:0));
            // Owner revocation preserves an already committed account and protected receipt,
            // denies the next batch and old sensitive read, stops only remaining row.
            var revoked=Owner(cs,school,year);var rev=await AdmitWorkbook(cs,revoked,Rows(2,prefix+"revoke.",new[]{cls}));
            var rl=Claim(cs,rev);var rb=Prepare(cs,rev,rl);
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.CommitBatch(rb.Single(rb.Items[0])).Decision,Is.EqualTo(ImportBatchDecision.Accepted));
                db.Database.ExecuteSqlCommand("UPDATE dbo.Users SET SecurityStamp=@p0,ActiveSessionStamp=NULL WHERE Id=@p1",Guid.NewGuid().ToString("N"),revoked.OwnerId);
            }
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.CommitBatch(rb.Single(rb.Items[1])).Decision,Is.EqualTo(ImportBatchDecision.Denied));
                Assert.That(store.StopPending(rev.JobId,rl,revoked,ImportStopReason.OwnerRevoked),Is.True);
                Assert.That(store.ReadReceipt(rev.JobId,revoked,1),Is.Null);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=1 AND ResultCipher IS NOT NULL",rev.JobId).Single(),Is.EqualTo(1));
            }
            AssertCounts(cs,rev.JobId,1,0,1,0);
            // Expired queued job has no live lease and can be stopped by exact maintenance identity.
            var deadline=await AdmitWorkbook(cs,a,Rows(1,prefix+"deadline.",new[]{cls}));
            using(var db=Open(cs))
            {
                db.Database.ExecuteSqlCommand(@"UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-25,CreatedAtUtc),
AvailableAtUtc=DATEADD(hour,-25,AvailableAtUtc),DeadlineUtc=DATEADD(hour,-25,DeadlineUtc) WHERE JobId=@p0",deadline.JobId);
                Assert.That(Store(db).Claim(deadline.JobId,a),Is.Null);
                Assert.That(Store(db).StopPending(deadline.JobId,null,a,ImportStopReason.Deadline),Is.True);
            }
            AssertCounts(cs,deadline.JobId,0,0,1,0);
            // A live claimant can place unreadable protected input on terminal HOLD
            // (actual cross-process wrong-key proof remains a separate gate).
            var hold=await AdmitWorkbook(cs,a,Rows(1,prefix+"protector.",new[]{cls}));var hl=Claim(cs,hold);
            var hb=Prepare(cs,hold,hl);
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.StopPending(hold.JobId,Guid.NewGuid(),a,ImportStopReason.ProtectorHold),Is.False);
                Assert.That(store.StopPending(hold.JobId,hl,a,ImportStopReason.ProtectorHold),Is.True);
                Assert.That(store.CommitBatch(hb).Decision,Is.EqualTo(ImportBatchDecision.Denied));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE JobId=@p0 AND State=6 AND ReasonCode='protector-hold'",hold.JobId).Single(),Is.EqualTo(1));
            }
            AssertCounts(cs,hold.JobId,0,0,1,0);Assert.That(CountUsers(cs,hb.Items[0].Created.Account.Username),Is.Zero);
            // Current class scope checked again at commit; synthetic class changes
            // cannot create account from earlier valid preview.
            string scopedClass="Batch scope "+Guid.NewGuid().ToString("N").Substring(0,8);int scopedId;
            using(var db=Open(cs)){var c=new SchoolClass{SchoolId=school,SchoolYear=year,ClassName=scopedClass,Grade=GradeLevel.Grade6,IsActive=true};db.Classes.Add(c);db.SaveChanges();scopedId=c.Id;}
            var scoped=await AdmitWorkbook(cs,a,Rows(1,prefix+"scope.",new[]{scopedClass}));var sl=Claim(cs,scoped);var sb=Prepare(cs,scoped,sl);
            using(var db=Open(cs))
            {
                db.Database.ExecuteSqlCommand("UPDATE dbo.Classes SET IsActive=0 WHERE Id=@p0",scopedId);
                var store=Store(db);Assert.That(store.CommitBatch(sb).Decision,Is.EqualTo(ImportBatchDecision.Denied));
                Assert.That(store.StopPending(scoped.JobId,sl,a,ImportStopReason.FaultHold),Is.True);
            }
            AssertCounts(cs,scoped.JobId,0,0,1,0);Assert.That(CountUsers(cs,sb.Items[0].Created.Account.Username),Is.Zero);
        }

        [Test]
        public async Task DurableBatchCommitsActualSynthetic999Across29AndMixed1000WithoutDuplicate()
        {
            string cs=Fixture(); // same exact private catalog, unique synthetic owners/classes per test
            int school;string year;string subject;string tag=Guid.NewGuid().ToString("N").Substring(0,8);
            string[] classesA=Enumerable.Range(1,29).Select(i=>"Batch A "+tag+" "+i).ToArray();
            string[] classesB=Enumerable.Range(1,29).Select(i=>"Batch B "+tag+" "+i).ToArray();
            using(var db=Open(cs))
            {
                school=db.Schools.Single().Id;year=db.Classes.First(c=>c.SchoolId==school&&c.IsActive).SchoolYear;subject=db.Subjects.First(x=>x.IsActive).SubjectCode;
                foreach(var name in classesA.Concat(classesB))db.Classes.Add(new SchoolClass{SchoolId=school,ClassName=name,Grade=GradeLevel.Grade6,SchoolYear=year,IsActive=true});
                db.SaveChanges();
            }
            string prefix="batch.mass."+tag+".";
            var a=Owner(cs,school,year);var b=Owner(cs,school,year);
            var all=Rows(999,prefix+"a.",classesA);
            var mixed=Rows(1000,prefix+"b.",classesB);
            mixed[1][4]="";mixed[2][1]="bad";mixed[3][2]=mixed[0][2];mixed[4][3]="";mixed[5][1]="GV";mixed[5][4]="";mixed[5][5]=subject;
            foreach(var f in new[]{new{Owner=a,Rows=all,Errors=0},new{Owner=b,Rows=mixed,Errors=4}})
            {
                var admission=await AdmitWorkbook(cs,f.Owner,f.Rows);var lease=Claim(cs,admission);
                int batches=0,processed=0;
                while(processed<f.Rows.Length)
                {
                    using(var db=Open(cs))Assert.That(Store(db).RenewLease(admission.JobId,lease,f.Owner),Is.True);
                    var batch=Prepare(cs,admission,lease);Assert.That(batch.Items.Count,Is.LessThanOrEqualTo(50));
                    using(var db=Open(cs))Assert.That(Store(db).CommitBatchWithKnownFallback(batch).Decision,Is.EqualTo(ImportBatchDecision.Accepted));
                    processed+=batch.Items.Count;batches++;
                }
                Assert.That(batches,Is.EqualTo(20));AssertCounts(cs,admission.JobId,f.Rows.Length-f.Errors,f.Errors,0,0);
                using(var db=Open(cs))
                {
                    var output=db.Database.SqlQuery<LedgerProofRow>(@"SELECT CONVERT(int,r.RowOrdinal) AS Ordinal,r.Outcome,r.CreatedUserId AS UserId,r.ResultCipher AS Cipher,
u.Username,u.PasswordHash,u.ActivationCodeHash FROM dbo.AdminStudentImportRows r LEFT JOIN dbo.Users u ON u.Id=r.CreatedUserId
WHERE r.JobId=@p0 ORDER BY r.RowOrdinal",admission.JobId).ToList();
                    Assert.That(output.Count,Is.EqualTo(f.Rows.Length));
                    Assert.That(output.Where(x=>x.UserId.HasValue).Select(x=>x.UserId.Value).Distinct().Count(),Is.EqualTo(f.Rows.Length-f.Errors));
                    Assert.That(output.Where(x=>x.UserId.HasValue).Select(x=>x.PasswordHash).Distinct(StringComparer.Ordinal).Count(),Is.EqualTo(1),"Exact legacy one salted default hash per whole job, across batches/contexts.");
                    Assert.That(PasswordHasherHelper.VerifyPassword(AdminUserImport.DefaultPassword,output.First(x=>x.UserId.HasValue).PasswordHash),Is.True);
                    foreach(var r in output)
                    {
                        var receipt=Decode(admission,r.Ordinal,r.Cipher);
                        if(r.Outcome==1)
                        {
                            Assert.That(r.UserId.HasValue&&receipt.Username==r.Username&&receipt.Status=="created"&&
                                r.PasswordHash.StartsWith("10000.",StringComparison.Ordinal),Is.True);
                            Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(receipt.ActivationCode),r.ActivationCodeHash),Is.True);
                        }
                        else Assert.That(r.Outcome==2&&!r.UserId.HasValue&&receipt.Status=="error"&&receipt.ActivationCode==null,Is.True);
                    }
                    long resultBytes=db.Database.SqlQuery<long>("SELECT ResultCipherBytes FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",admission.JobId).Single();
                    Assert.That(resultBytes,Is.EqualTo(output.Sum(x=>(long)x.Cipher.Length)));
                    Assert.That(resultBytes,Is.LessThanOrEqualTo(admission.ReservedBytes));
                    Assert.That(db.Database.SqlQuery<long>("SELECT InputCipherBytes FROM dbo.AdminStudentImportJobs WHERE JobId=@p0",admission.JobId).Single(),Is.Zero);
                    TestContext.Progress.WriteLine("Synthetic actual batch import rows="+f.Rows.Length+"; batches="+batches+"; errors="+f.Errors+
                        "; exact result ciphertext bytes="+resultBytes+"; reserved="+admission.ReservedBytes);
                }
            }
        }
    }
}
