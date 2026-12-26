using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Configuration;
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
    [TestFixture, NonParallelizable]
    public sealed class AdminStudentImportLedgerTests
    {
        private static byte[] Hash(string value)=>AdminStudentImportEnvelopeProtector.Digest(Encoding.UTF8.GetBytes(value));
        [Test]
        public void DurableImportProtectorRequiresExplicitKeyAndBindsExactScope()
        {
            string key=new string('A',64); // pure validation shape only, never used by MachineKey
            Assert.That(AdminStudentImportEnvelopeProtector.IsExplicitKeyConfiguration(key,key,"AES",MachineKeyValidation.HMACSHA256),Is.True);
            Assert.That(AdminStudentImportEnvelopeProtector.IsExplicitKeyConfiguration("AutoGenerate,IsolateApps",key,"AES",MachineKeyValidation.HMACSHA256),Is.False);
            Assert.That(AdminStudentImportEnvelopeProtector.IsExplicitKeyConfiguration(key,key,"3DES",MachineKeyValidation.HMACSHA256),Is.False);
            Assert.That(AdminStudentImportEnvelopeProtector.IsExplicitKeyConfiguration(key,key,"AES",MachineKeyValidation.SHA1),Is.False);
            var id=Guid.NewGuid(); var scope=new ImportEnvelopeScope(id,123,456,1,ImportEnvelopeKind.Input);
            byte[] plain=Encoding.UTF8.GetBytes("synthetic protected envelope");
            Assert.That(AdminStudentImportEnvelopeProtector.TryProtect(scope,plain,out var cipher),Is.True,
                "Private CI must supply a generated explicit MachineKey; no default fallback.");
            Assert.That(cipher.SequenceEqual(plain),Is.False);
            Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(scope,cipher,out var decoded),Is.True);
            Assert.That(decoded.SequenceEqual(plain),Is.True);
            foreach(var wrong in new[]{
                new ImportEnvelopeScope(Guid.NewGuid(),123,456,1,ImportEnvelopeKind.Input),
                new ImportEnvelopeScope(id,124,456,1,ImportEnvelopeKind.Input),
                new ImportEnvelopeScope(id,123,457,1,ImportEnvelopeKind.Input),
                new ImportEnvelopeScope(id,123,456,2,ImportEnvelopeKind.Input),
                new ImportEnvelopeScope(id,123,456,1,ImportEnvelopeKind.Result)})
            {
                Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(wrong,cipher,out var bad),Is.False);
                Assert.That(bad,Is.Null);
            }
            var tamper=(byte[])cipher.Clone();tamper[tamper.Length/2]^=1;
            Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(scope,tamper,out var corrupted),Is.False);
            Assert.That(corrupted,Is.Null);
            Assert.That(AdminStudentImportEnvelopeProtector.TryProtect(scope,new byte[16385],out _),Is.False);
            Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(scope,new byte[24577],out _),Is.False);
            Assert.That(AdminStudentImportEnvelopeProtector.TryProtect(scope,new byte[16384],out var maximal),Is.True);
            Assert.That(maximal.Length,Is.LessThanOrEqualTo(24576));
        }

        private static ItExamDbContext Open(string cs)
        { var db=new ItExamDbContext(); db.Database.Connection.ConnectionString=cs; return db; }
        private static string Fixture()
        {
            string raw=Environment.GetEnvironmentVariable("ITEXAM_USER_IMPORT_TEST_SQL");
            Assert.That(raw,Is.Not.Null.And.Not.Empty);
            var sql=new SqlConnectionStringBuilder(raw);
            Assert.That(sql.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity,Is.True);
            Assert.That(sql.InitialCatalog,Does.StartWith("ITExam_UserImport_"));
            Assert.That(sql.AttachDBFilename,Is.Empty);Assert.That(sql.FailoverPartner,Is.Empty);
            sql.InitialCatalog+="_LedgerPhase2";
            new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(sql.ConnectionString,"System.Data.SqlClient")}).Update();
            return sql.ConnectionString;
        }
        private static ImportLedgerAuthority Owner(string cs,int school,string year)
        {
            using(var db=Open(cs))
            {
                var stamp=Guid.NewGuid().ToString("N");var username="ledger.qa."+Guid.NewGuid().ToString("N");
                var owner=new AppUser{Username=username,FullName="Synthetic ledger owner",Email=username+"@example.test",
                    Role=UserRole.Admin,SchoolId=school,SecurityStamp=stamp,ActiveSessionStamp=stamp,
                    ActiveSessionLastActivityAt=DateTime.UtcNow.AddHours(-3)};
                db.Users.Add(owner);db.SaveChanges();
                return new ImportLedgerAuthority(owner.Id,school,school,year,Hash(Guid.NewGuid().ToString("N")),Hash(stamp));
            }
        }
        private static ImportLedgerInput Input(Guid job,ImportLedgerAuthority a,int ordinal,int reservation=512)
        {
            byte[] plain=Encoding.UTF8.GetBytes("synthetic input "+ordinal);
            Assert.That(AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(job,ordinal,ImportEnvelopeKind.Input),plain,out var cipher),Is.True);
            return new ImportLedgerInput(ordinal,cipher,reservation);
        }
        private static void Prepared(int school,int classId,int ordinal,out AppUser account,out AdminImportRowResult receipt)
        {
            string username="ledger.pupil."+Guid.NewGuid().ToString("N");string code=AccountActivation.GenerateCode();
            account=new AppUser{Username=username,FullName="Synthetic ledger pupil",Email=username+"@example.test",
                Role=UserRole.Student,SchoolId=school,ClassId=classId,PasswordHash=PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword),
                ActivationCodeHash=AccountActivation.HashCode(code)};
            receipt=new AdminImportRowResult{RowNumber=ordinal+1,Role="Học sinh",Username=username,FullName=account.FullName,
                ClassOrSubject="Synthetic class",Status="created",Message="Synthetic receipt",ActivationCode=code};
        }
        private static int CountUsers(string cs,string username)
        {using(var db=Open(cs))return db.Users.Count(u=>u.Username==username);}
        private static void Execute(string cs,string text)
        {using(var c=new SqlConnection(cs)){c.Open();using(var cmd=c.CreateCommand()){cmd.CommandText=text;cmd.ExecuteNonQuery();}}}
        private static AdminStudentImportLedgerStore Store(ItExamDbContext db)=>new AdminStudentImportLedgerStore(db);

        [Test]
        public async Task DurableImportLedgerAtomicallyCommitsReceiptAndEnforcesAdmissionBudget()
        {
            string cs=Fixture();int school,classId;string year;
            using(var db=Open(cs))
            {
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero,"Fresh private ledger fixture.");
                school=db.Schools.Single().Id;var cls=db.Classes.First(c=>c.SchoolId==school&&c.IsActive);classId=cls.Id;year=cls.SchoolYear;
            }
            var a=Owner(cs,school,year);var id=Guid.NewGuid();var nonce=Guid.NewGuid();var workbook=Hash("synthetic workbook");
            var first=Input(id,a,1);var second=Input(id,a,2);
            Guid lease;
            using(var db=Open(cs))
            {
                var store=Store(db);
                Assert.That(store.Admit(id,nonce,a,workbook,new[]{first,second}).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
                var replay=store.Admit(id,nonce,a,workbook,new[]{first,second});
                Assert.That(replay.Decision,Is.EqualTo(ImportLedgerDecision.Existing));Assert.That(replay.JobId,Is.EqualTo(id));
                Assert.That(store.Admit(id,nonce,a,Hash("not identical"),new[]{first,second}).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(store.Admit(id,Guid.NewGuid(),a,workbook,new[]{first,second}).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                lease=store.Claim(id,a).Value;
                Assert.That(store.Claim(id,a),Is.Null);
            }
            Prepared(school,classId,1,out var u1,out var r1);
            Prepared(school,classId,2,out var u2,out var r2);
            var digest1=AdminStudentImportEnvelopeProtector.Digest(first.Cipher);
            var digest2=AdminStudentImportEnvelopeProtector.Digest(second.Cipher);
            // Private SQL-only fault, after account INSERT but before ledger ACK,
            // proves the same transaction rollback. No injectable runtime hook.
            Execute(cs,@"CREATE TRIGGER dbo.QA_ImportLedgerReceiptFault ON dbo.AdminStudentImportRows AFTER UPDATE AS
BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE Outcome=1) THROW 51090,'Synthetic ledger receipt fault',1; END;");
            try
            {
                using(var db=Open(cs))
                    Assert.That(Store(db).CommitCreated(id,lease,a,1,digest1,u1,r1),Is.EqualTo(ImportLedgerDecision.Unknown));
                Assert.That(CountUsers(cs,u1.Username),Is.Zero);
                using(var db=Open(cs))
                    Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=0",id).Single(),Is.EqualTo(2));
            }
            finally{Execute(cs,"DROP TRIGGER dbo.QA_ImportLedgerReceiptFault;");}
            using(var db=Open(cs))
            {
                var store=Store(db);
                Assert.That(store.CommitCreated(id,Guid.NewGuid(),a,1,digest1,u1,r1),Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(store.CommitCreated(id,lease,a,1,digest2,u1,r1),Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(store.CommitCreated(id,lease,a,1,digest1,u1,r1),Is.EqualTo(ImportLedgerDecision.Accepted));
                Assert.That(store.ReadReceipt(id,a,1),Is.Null,"No sensitive result until terminal.");
            }
            using(var db=Open(cs))
            {
                var store=Store(db);
                Assert.That(store.CommitCreated(id,lease,a,1,digest1,u1,r1),Is.EqualTo(ImportLedgerDecision.Existing));
                Assert.That(store.CommitCreated(id,lease,a,2,digest2,u2,r2),Is.EqualTo(ImportLedgerDecision.Accepted));
            }
            // Fresh process-equivalent context after final committed reply lost. Same
            // ledger receipt recovers original code, and stale claim cannot insert.
            using(var db=Open(cs))
            {
                var store=Store(db);var firstReceipt=store.ReadReceipt(id,a,1);
                Assert.That(firstReceipt,Is.Not.Null);
                Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(id,1,ImportEnvelopeKind.Result),firstReceipt.Cipher,out var firstBytes),Is.True);
                var recoveredFirst=JsonConvert.DeserializeObject<AdminImportRowResult>(Encoding.UTF8.GetString(firstBytes));Array.Clear(firstBytes,0,firstBytes.Length);
                Assert.That(recoveredFirst.ActivationCode==r1.ActivationCode,Is.True);
                var receipt=store.ReadReceipt(id,a,2);
                Assert.That(receipt,Is.Not.Null);
                Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(id,2,ImportEnvelopeKind.Result),receipt.Cipher,out var bytes),Is.True);
                var original=JsonConvert.DeserializeObject<AdminImportRowResult>(Encoding.UTF8.GetString(bytes));Array.Clear(bytes,0,bytes.Length);
                Assert.That(original.ActivationCode==r2.ActivationCode,Is.True);
                var account=db.Users.Single(x=>x.Id==receipt.CreatedUserId);
                Assert.That(account.Username==u2.Username&&account.PasswordHash==u2.PasswordHash&&account.ActivationCodeHash==u2.ActivationCodeHash,Is.True);
                Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(original.ActivationCode),account.ActivationCodeHash),Is.True);
                Assert.That(store.CommitCreated(id,lease,a,2,digest2,u2,r2),Is.EqualTo(ImportLedgerDecision.Denied));
                var wrong=new ImportLedgerAuthority(a.OwnerId,a.OwnerSchoolId,a.DestinationSchoolId,a.SchoolYear,Hash("different session"),a.StampDigest);
                Assert.That(store.ReadReceipt(id,wrong,2),Is.Null);
                Assert.That(db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=1 AND InputCipher IS NULL AND ResultCipher IS NOT NULL",id).Single(),Is.EqualTo(2));
                // Shift only this synthetic fixture's entire terminal timeline to test expiry without waiting.
                db.Database.ExecuteSqlCommand(@"UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-2,CreatedAtUtc),\nDeadlineUtc=DATEADD(hour,-2,DeadlineUtc),CompletedAtUtc=DATEADD(hour,-2,CompletedAtUtc),\nReceiptExpiresAtUtc=DATEADD(hour,-2,ReceiptExpiresAtUtc),MetadataExpiresAtUtc=DATEADD(hour,-2,MetadataExpiresAtUtc) WHERE JobId=@p0",id);
                Assert.That(store.ReadReceipt(id,a,2),Is.Null);
            }
            Assert.That(CountUsers(cs,u1.Username),Is.EqualTo(1));Assert.That(CountUsers(cs,u2.Username),Is.EqualTo(1));
            // Another job: explicit owner stamp rotation before commit blocks all new rows.
            var revoked=Owner(cs,school,year);var revokedId=Guid.NewGuid();var pending=Input(revokedId,revoked,1);
            Prepared(school,classId,1,out var u3,out var r3);Guid revokedLease;
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.Admit(revokedId,Guid.NewGuid(),revoked,workbook,new[]{pending}).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
                revokedLease=store.Claim(revokedId,revoked).Value;
                db.Database.ExecuteSqlCommand("UPDATE dbo.Users SET SecurityStamp=@p0,ActiveSessionStamp=NULL WHERE Id=@p1",Guid.NewGuid().ToString("N"),revoked.OwnerId);
            }
            using(var db=Open(cs))
                Assert.That(Store(db).CommitCreated(revokedId,revokedLease,revoked,1,AdminStudentImportEnvelopeProtector.Digest(pending.Cipher),u3,r3),Is.EqualTo(ImportLedgerDecision.Denied));
            Assert.That(CountUsers(cs,u3.Username),Is.Zero);
            await VerifyBudgets(cs,school,year,workbook);
        }

        private static async Task VerifyBudgets(string cs,int school,string year,byte[] workbook)
        {
            var a=Owner(cs,school,year);var b=Owner(cs,school,year);
            var ja=Guid.NewGuid();var jb=Guid.NewGuid();var ra=Input(ja,a,1);var rb=Input(jb,b,1);
            Assert.That(ra.Cipher.Length,Is.EqualTo(rb.Cipher.Length));
            long each=ra.Cipher.Length+ra.ResultReservation;
            // Exact terminal cancelled fixture reservations, no result/raw PII.
            // Leave room for precisely one actual new admission. This is a test of
            // the actual store's global lock/check, not a 64 MiB workload benchmark.
            using(var db=Open(cs))
            {
                long used=db.Database.SqlQuery<long>("SELECT COALESCE(SUM(ReservedCipherBytes),0) FROM dbo.AdminStudentImportJobs").Single();
                long need=AdminStudentImportLedgerStore.MaxGlobalBytes-used-each;
                while(need>0)
                {
                    long take=Math.Min(need,AdminStudentImportLedgerStore.MaxJobBytes);
                    SeedRetained(db,a,take,false);need-=take;
                }
            }
            var gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<ImportLedgerDecision> Admit(ImportLedgerAuthority owner,Guid job,ImportLedgerInput row)
            {
                await gate.Task;
                using(var db=Open(cs))return Store(db).Admit(job,Guid.NewGuid(),owner,workbook,new[]{row}).Decision;
            }
            var x=Admit(a,ja,ra);var y=Admit(b,jb,rb);gate.SetResult(true);
            var results=await Task.WhenAll(x,y);
            Assert.That(results.Count(x1=>x1==ImportLedgerDecision.Accepted),Is.EqualTo(1));
            Assert.That(results.Count(x1=>x1==ImportLedgerDecision.Denied),Is.EqualTo(1));
            using(var db=Open(cs))
            {
                Assert.That(db.Database.SqlQuery<long>("SELECT SUM(ReservedCipherBytes) FROM dbo.AdminStudentImportJobs").Single(),Is.EqualTo(AdminStudentImportLedgerStore.MaxGlobalBytes));
                // Only expired fixture-cancelled terminal reservations are released.
                db.Database.ExecuteSqlCommand("UPDATE dbo.AdminStudentImportJobs SET ReservedCipherBytes=0,PurgedAtUtc=SYSUTCDATETIME() WHERE State=3 AND ReceiptExpiresAtUtc<=SYSUTCDATETIME()");
            }
            // Actual owner admissions reach exact 16 active jobs (including the held
            // revoked fixture and winning previous job); the next owner is denied.
            while(true)
            {
                int active;using(var db=Open(cs))active=db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0").Single();
                if(active>=AdminStudentImportLedgerStore.MaxActive)break;
                var owner=Owner(cs,school,year);var job=Guid.NewGuid();var row=Input(job,owner,1);
                using(var db=Open(cs))Assert.That(Store(db).Admit(job,Guid.NewGuid(),owner,workbook,new[]{row}).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
            }
            var last=Owner(cs,school,year);var lastId=Guid.NewGuid();var lastRow=Input(lastId,last,1);
            using(var db=Open(cs))
            {
                Assert.That(Store(db).Admit(lastId,Guid.NewGuid(),last,workbook,new[]{lastRow}).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0").Single(),Is.EqualTo(16));
                // Synthetic fixture teardown only: stop pending rows without deleting accounts,
                // retain all metadata, then test 128 retained limit independently.
                db.Database.ExecuteSqlCommand(@"DECLARE @done datetime2=SYSUTCDATETIME();
UPDATE r SET Outcome=3,InputCipher=NULL,CompletedAtUtc=@done FROM dbo.AdminStudentImportRows r
JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId WHERE j.IsTerminal=0 AND r.Outcome=0;
UPDATE dbo.AdminStudentImportJobs SET State=3,IsTerminal=1,StoppedRows=TotalRows-ProcessedRows,InputCipherBytes=0,AvailableAtUtc=NULL,
LeaseToken=NULL,LeaseUntilUtc=NULL,CompletedAtUtc=@done,ReceiptExpiresAtUtc=DATEADD(minute,30,@done),
MetadataExpiresAtUtc=DATEADD(day,7,@done),ReasonCode='cancelled' WHERE IsTerminal=0;");
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0").Single(),Is.Zero);
                Assert.That(db.Database.SqlQuery<long>("SELECT SUM(ReservedCipherBytes) FROM dbo.AdminStudentImportJobs").Single(),Is.LessThan(AdminStudentImportLedgerStore.MaxGlobalBytes));
                int count=db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single();
                for(int i=count;i<AdminStudentImportLedgerStore.MaxRetained;i++)SeedRetained(db,last,0,true);
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.EqualTo(128));
                Assert.That(Store(db).Admit(lastId,Guid.NewGuid(),last,workbook,new[]{lastRow}).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.AdminStudentImportJobs j CROSS APPLY(
SELECT COUNT(*) AS Total,COALESCE(SUM(CASE WHEN Outcome=1 THEN 1 ELSE 0 END),0) AS Created,
COALESCE(SUM(CASE WHEN Outcome=2 THEN 1 ELSE 0 END),0) AS Errors,COALESCE(SUM(CASE WHEN Outcome=3 THEN 1 ELSE 0 END),0) AS Stopped,
COALESCE(SUM(DATALENGTH(InputCipher)),0) AS InputBytes,COALESCE(SUM(DATALENGTH(ResultCipher)),0) AS ResultBytes
FROM dbo.AdminStudentImportRows WHERE JobId=j.JobId) a
WHERE j.TotalRows<>a.Total OR j.CreatedRows<>a.Created OR j.ErrorRows<>a.Errors OR j.StoppedRows<>a.Stopped
OR j.ProcessedRows<>a.Created+a.Errors OR j.InputCipherBytes<>a.InputBytes OR j.ResultCipherBytes<>a.ResultBytes").Single(),Is.Zero);
            }
        }

        private static void SeedRetained(ItExamDbContext db,ImportLedgerAuthority a,long reserved,bool purged)
        {
            // Safe synthetic terminal metadata fixture, no actual account or row content.
            db.Database.ExecuteSqlCommand(@"DECLARE @job uniqueidentifier=NEWID(), @done datetime2=DATEADD(hour,-2,SYSUTCDATETIME());
INSERT dbo.AdminStudentImportJobs(JobId,RequestNonce,OwnerUserId,OwnerRole,OwnerSchoolId,DestinationSchoolId,SchoolYear,
WorkbookSha256,SessionSha256,StampSha256,ProtectorVersion,State,IsTerminal,TotalRows,StoppedRows,ReservedCipherBytes,InputCipherBytes,
CreatedAtUtc,DeadlineUtc,CompletedAtUtc,ReceiptExpiresAtUtc,MetadataExpiresAtUtc,PurgedAtUtc,ReasonCode)
VALUES(@job,NEWID(),@p0,1,@p1,@p1,@p2,@p3,@p4,@p5,1,3,1,1,1,@p6,0,DATEADD(minute,-5,@done),DATEADD(hour,1,@done),@done,
DATEADD(minute,30,@done),DATEADD(day,7,@done),CASE WHEN @p7=1 THEN SYSUTCDATETIME() ELSE NULL END,'cancelled');
INSERT dbo.AdminStudentImportRows(JobId,RowOrdinal,InputCipherSha256,ReservedResultBytes,Outcome,CompletedAtUtc)
VALUES(@job,1,@p3,1,3,@done);",a.OwnerId,a.DestinationSchoolId,a.SchoolYear,Hash("synthetic fixture"),a.SessionDigest,a.StampDigest,reserved,purged);
        }
    }
}
