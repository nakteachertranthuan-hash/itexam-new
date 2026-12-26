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
        private static ImportCanonicalRow Canonical(ImportLedgerAuthority a,int ordinal,int classId,string username=null,int? display=null)
        {
            var row=new AdminImportRow{RowNumber=display??ordinal+1,Role=UserRole.Student,Username=username??("ledger.pupil."+Guid.NewGuid().ToString("N")),
                FullName="Synthetic ledger pupil",ClassId=classId,ClassName="Synthetic class"};
            Assert.That(ImportCanonicalRow.TryCreate(row,ordinal,a.DestinationSchoolId,a.SchoolYear,out var canonical),Is.True);
            return canonical;
        }
        private static PreparedImportAdmission Prepare(ImportLedgerAuthority a,byte[] workbook,IReadOnlyList<ImportCanonicalRow> rows,out byte[] ticket)
        {
            var t=DateTime.UtcNow.AddSeconds(-1);
            Assert.That(PreparedImportAdmission.TryIssue(a,workbook,rows,t,out ticket),Is.True);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,rows,DateTime.UtcNow,out var prepared),Is.True);
            return prepared;
        }

        [Test]
        public void DurableImportPreviewTicketBindsExactCanonicalRowsAndExpires()
        {
            var a=new ImportLedgerAuthority(123,456,456,"2026-2027",Hash("synthetic session"),Hash("synthetic stamp"));
            var workbook=Hash("synthetic exact workbook");var now=DateTime.UtcNow;
            var row=Canonical(a,1,789,"ledger.pupil.A");
            Assert.That(PreparedImportAdmission.TryIssue(a,workbook,new[]{row},now,out var ticket),Is.True);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{row},now,out var one),Is.True);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{row},now.AddMinutes(14),out var replay),Is.True);
            Assert.That(replay.Nonce,Is.EqualTo(one.Nonce));Assert.That(replay.JobId,Is.Not.EqualTo(one.JobId));
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{Canonical(a,1,789,"ledger.pupil.B")},now,out _),Is.False);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{Canonical(a,1,790,"ledger.pupil.A")},now,out _),Is.False);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{Canonical(a,1,789,"ledger.pupil.A",3)},now,out _),Is.False);
            var teacherRow=new AdminImportRow{RowNumber=2,Role=UserRole.Teacher,Username="ledger.pupil.A",FullName="Synthetic ledger pupil",
                SubjectId=789,SubjectCode="Synthetic class"};
            Assert.That(ImportCanonicalRow.TryCreate(teacherRow,1,456,a.SchoolYear,out var teacher),Is.True);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{teacher},now,out _),Is.False);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,Hash("different workbook"),new[]{row},now,out _),Is.False);
            var foreign=new ImportLedgerAuthority(123,456,456,"2026-2027",Hash("different session"),a.StampDigest);
            Assert.That(PreparedImportAdmission.TryPrepare(foreign,ticket,workbook,new[]{row},now,out _),Is.False);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{row},now.AddMinutes(15),out _),Is.False);
            Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,new[]{row},now.AddTicks(-1),out _),Is.False);
            var tamper=(byte[])ticket.Clone();tamper[tamper.Length/2]^=1;
            Assert.That(PreparedImportAdmission.TryPrepare(a,tamper,workbook,new[]{row},now,out _),Is.False);
            var encoded=row.Encode();var trailing=encoded.Concat(new byte[]{0}).ToArray();
            Assert.That(ImportCanonicalRow.TryDecode(trailing,out _),Is.False);
            Assert.That(ImportCanonicalRow.TryDecode(encoded,out var decoded),Is.True);
            Assert.That(decoded.Username,Is.EqualTo(row.Username));
            // Exact 1,000 bounded canonical rows and protector reservation, not an actual XLSX or 999/29 workload.
            var rows=new List<ImportCanonicalRow>();
            for(int i=1;i<=1000;i++)
            {
                var r=new AdminImportRow{RowNumber=i+1,Role=UserRole.Student,Username="ledger.max."+i,
                    FullName=new string('ậ',150),ClassId=789,ClassName=new string('ậ',256)};
                Assert.That(ImportCanonicalRow.TryCreate(r,i,456,a.SchoolYear,out var c),Is.True);rows.Add(c);
            }
            Assert.That(PreparedImportAdmission.TryIssue(a,workbook,rows,now,out var maxTicket),Is.True);
            Assert.That(PreparedImportAdmission.TryPrepare(a,maxTicket,workbook,rows,now,out var max),Is.True);
            Assert.That(max.Rows.Count,Is.EqualTo(1000));Assert.That(max.ReservedBytes,Is.LessThanOrEqualTo(AdminStudentImportLedgerStore.MaxJobBytes));
        }
        private static int CountUsers(string cs,string username)
        {using(var db=Open(cs))return db.Users.Count(u=>u.Username==username);}
        private static void Execute(string cs,string text)
        {using(var c=new SqlConnection(cs)){c.Open();using(var cmd=c.CreateCommand()){cmd.CommandText=text;cmd.ExecuteNonQuery();}}}
        private static AdminStudentImportLedgerStore Store(ItExamDbContext db)=>new AdminStudentImportLedgerStore(db);

        [Test]
        public async Task DurableImportLedgerAtomicallyCommitsReceiptAndEnforcesAdmissionBudget()
        {
            string cs=Fixture();int school,classId,otherClassId,subjectId;string year;
            using(var db=Open(cs))
            {
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero,"Fresh private ledger fixture.");
                school=db.Schools.Single().Id;var cls=db.Classes.First(c=>c.SchoolId==school&&c.IsActive);classId=cls.Id;year=cls.SchoolYear;
                otherClassId=db.Classes.First(c=>c.SchoolId==school&&c.IsActive&&c.Id!=classId&&c.SchoolYear==year).Id;
                subjectId=db.Subjects.First(x=>x.IsActive).Id;
            }
            var a=Owner(cs,school,year);var workbook=Hash("synthetic workbook");
            var first=Canonical(a,1,classId);var second=Canonical(a,2,classId);
            var rows=new[]{first,second};var admission=Prepare(a,workbook,rows,out var ticket);var id=admission.JobId;
            Guid lease;PendingImportRow p1,p2;
            using(var db=Open(cs))
            {
                var store=Store(db);
                // Even a previously valid prepared ticket cannot start a new job after expiry.
                var past=DateTime.UtcNow.AddMinutes(-16);
                Assert.That(PreparedImportAdmission.TryIssue(a,workbook,rows,past,out var expiredTicket),Is.True);
                Assert.That(PreparedImportAdmission.TryPrepare(a,expiredTicket,workbook,rows,past.AddMinutes(1),out var expired),Is.True);
                Assert.That(store.Admit(expired).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs").Single(),Is.Zero);
                Assert.That(store.Admit(admission).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
                Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,workbook,rows,DateTime.UtcNow,out var repeat),Is.True);
                var replay=store.Admit(repeat);Assert.That(replay.Decision,Is.EqualTo(ImportLedgerDecision.Existing));Assert.That(replay.JobId,Is.EqualTo(id));
                var different=Prepare(a,workbook,rows,out _);Assert.That(store.Admit(different).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(PreparedImportAdmission.TryPrepare(a,ticket,Hash("not identical"),rows,DateTime.UtcNow,out _),Is.False);
                lease=store.Claim(id,a).Value;Assert.That(store.Claim(id,a),Is.Null);
                p1=store.ReadPending(id,lease,a,1);p2=store.ReadPending(id,lease,a,2);
                Assert.That(p1,Is.Not.Null);Assert.That(p2,Is.Not.Null);
            }
            Assert.That(PreparedImportRow.TryCreate(p1,out var prepared1),Is.True);
            Assert.That(PreparedImportRow.TryCreate(p2,out var prepared2),Is.True);
            var u1=prepared1.Account;var u2=prepared2.Account;
            Assert.That(u1.Username==first.Username&&u2.Username==second.Username,Is.True);
            var changed=prepared1.Account;changed.Username="ledger.forged."+Guid.NewGuid().ToString("N");
            changed.ClassId=null;changed.Role=UserRole.Admin; // independent copy cannot change immutable preparation
            Assert.That(PreparedImportRow.TryCreate(new PendingImportRow(id,lease,a,2,p1.Cipher,p1.Digest),out _),Is.False);
            Assert.That(PreparedImportRow.TryCreate(new PendingImportRow(id,lease,a,1,p1.Cipher,p2.Digest),out _),Is.False);
            Assert.That(PreparedImportRow.TryCreate(new PendingImportRow(id,Guid.NewGuid(),a,1,p1.Cipher,p1.Digest),out var stale),Is.True);
            // An internally minted authenticated envelope for a different identity
            // still cannot match the exact stored pending ciphertext digest.
            var forgedName=Canonical(a,1,classId,"ledger.forged.other");
            var forgedClass=Canonical(a,1,otherClassId,first.Username);
            var teacherRow=new AdminImportRow{RowNumber=first.DisplayRow,Role=UserRole.Teacher,Username=first.Username,
                FullName=first.FullName,SubjectId=subjectId,SubjectCode="Synthetic subject"};
            Assert.That(ImportCanonicalRow.TryCreate(teacherRow,1,school,year,out var forgedRole),Is.True);
            using(var db=Open(cs))Assert.That(Store(db).CommitPrepared(stale),Is.EqualTo(ImportLedgerDecision.Denied));
            foreach(var forged in new[]{forgedName,forgedClass,forgedRole})
            {
                var forgedBytes=ImportPendingFrame.Encode(forged,PasswordHasherHelper.HashPassword(AdminUserImport.DefaultPassword));
                Assert.That(AdminStudentImportEnvelopeProtector.TryProtect(a.Scope(id,1,ImportEnvelopeKind.Input),forgedBytes,out var forgedCipher),Is.True);
                Array.Clear(forgedBytes,0,forgedBytes.Length);
                Assert.That(PreparedImportRow.TryCreate(new PendingImportRow(id,lease,a,1,forgedCipher,
                    AdminStudentImportEnvelopeProtector.Digest(forgedCipher)),out var forgedPrepared),Is.True);
                using(var db=Open(cs))Assert.That(Store(db).CommitPrepared(forgedPrepared),Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(CountUsers(cs,forgedPrepared.Account.Username),Is.Zero);
            }
            Assert.That(CountUsers(cs,changed.Username),Is.Zero);
            // Private fault after user INSERT, before ledger ACK, no runtime hook.
            Execute(cs,@"CREATE TRIGGER dbo.QA_ImportLedgerReceiptFault ON dbo.AdminStudentImportRows AFTER UPDATE AS
BEGIN IF EXISTS(SELECT 1 FROM inserted WHERE Outcome=1) THROW 51090,'Synthetic ledger receipt fault',1; END;");
            try
            {
                using(var db=Open(cs))Assert.That(Store(db).CommitPrepared(prepared1),Is.EqualTo(ImportLedgerDecision.Unknown));
                Assert.That(CountUsers(cs,u1.Username),Is.Zero);
                using(var db=Open(cs))
                    Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=0",id).Single(),Is.EqualTo(2));
            }
            finally{Execute(cs,"DROP TRIGGER dbo.QA_ImportLedgerReceiptFault;");}
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.CommitPrepared(prepared1),Is.EqualTo(ImportLedgerDecision.Accepted));
                Assert.That(store.ReadReceipt(id,a,1),Is.Null,"No sensitive result until terminal.");
                Assert.That(store.ReadPending(id,lease,a,1),Is.Null,"Committed row cannot be prepared twice.");
            }
            using(var db=Open(cs))
            {
                var store=Store(db);
                Assert.That(store.CommitPrepared(prepared1),Is.EqualTo(ImportLedgerDecision.Existing));
                Assert.That(store.CommitPrepared(prepared2),Is.EqualTo(ImportLedgerDecision.Accepted));
            }
            using(var db=Open(cs))
            {
                var store=Store(db);var firstReceipt=store.ReadReceipt(id,a,1);var receipt=store.ReadReceipt(id,a,2);
                Assert.That(firstReceipt,Is.Not.Null);Assert.That(receipt,Is.Not.Null);
                Assert.That(firstReceipt.Cipher.SequenceEqual(prepared1.ReceiptCipher),Is.True);
                Assert.That(receipt.Cipher.SequenceEqual(prepared2.ReceiptCipher),Is.True);
                foreach(var item in new[]{new{Ordinal=1,Receipt=firstReceipt,User=u1},new{Ordinal=2,Receipt=receipt,User=u2}})
                {
                    Assert.That(AdminStudentImportEnvelopeProtector.TryUnprotect(a.Scope(id,item.Ordinal,ImportEnvelopeKind.Result),item.Receipt.Cipher,out var bytes),Is.True);
                    var original=JsonConvert.DeserializeObject<AdminImportRowResult>(Encoding.UTF8.GetString(bytes));Array.Clear(bytes,0,bytes.Length);
                    var account=db.Users.Single(x=>x.Id==item.Receipt.CreatedUserId);
                    Assert.That(account.Username==item.User.Username&&account.PasswordHash==item.User.PasswordHash&&account.ActivationCodeHash==item.User.ActivationCodeHash,Is.True);
                    Assert.That(PasswordHasherHelper.VerifyPassword(AccountActivation.Normalize(original.ActivationCode),account.ActivationCodeHash),Is.True);
                }
                Assert.That(store.CommitPrepared(prepared2),Is.EqualTo(ImportLedgerDecision.Denied));
                var wrong=new ImportLedgerAuthority(a.OwnerId,a.OwnerSchoolId,a.DestinationSchoolId,a.SchoolYear,Hash("different session"),a.StampDigest);
                Assert.That(store.ReadReceipt(id,wrong,2),Is.Null);
                Assert.That(db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@p0 AND Outcome=1 AND InputCipher IS NULL AND ResultCipher IS NOT NULL",id).Single(),Is.EqualTo(2));
                db.Database.ExecuteSqlCommand(@"UPDATE dbo.AdminStudentImportJobs SET CreatedAtUtc=DATEADD(hour,-2,CreatedAtUtc),
DeadlineUtc=DATEADD(hour,-2,DeadlineUtc),CompletedAtUtc=DATEADD(hour,-2,CompletedAtUtc),
ReceiptExpiresAtUtc=DATEADD(hour,-2,ReceiptExpiresAtUtc),MetadataExpiresAtUtc=DATEADD(hour,-2,MetadataExpiresAtUtc) WHERE JobId=@p0",id);
                Assert.That(store.ReadReceipt(id,a,2),Is.Null);
            }
            Assert.That(CountUsers(cs,u1.Username),Is.EqualTo(1));Assert.That(CountUsers(cs,u2.Username),Is.EqualTo(1));
            Assert.That(CountUsers(cs,changed.Username),Is.Zero);
            // Another exact prepared row: owner stamp rotation before commit blocks it.
            var revoked=Owner(cs,school,year);var revokedAdmission=Prepare(revoked,workbook,new[]{Canonical(revoked,1,classId)},out _);
            PreparedImportRow revokedRow;
            using(var db=Open(cs))
            {
                var store=Store(db);Assert.That(store.Admit(revokedAdmission).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
                var revokedLease=store.Claim(revokedAdmission.JobId,revoked).Value;
                Assert.That(PreparedImportRow.TryCreate(store.ReadPending(revokedAdmission.JobId,revokedLease,revoked,1),out revokedRow),Is.True);
                db.Database.ExecuteSqlCommand("UPDATE dbo.Users SET SecurityStamp=@p0,ActiveSessionStamp=NULL WHERE Id=@p1",Guid.NewGuid().ToString("N"),revoked.OwnerId);
            }
            using(var db=Open(cs))Assert.That(Store(db).CommitPrepared(revokedRow),Is.EqualTo(ImportLedgerDecision.Denied));
            Assert.That(CountUsers(cs,revokedRow.Account.Username),Is.Zero);
            await VerifyBudgets(cs,school,classId,year,workbook);
        }

        private static async Task VerifyBudgets(string cs,int school,int classId,string year,byte[] workbook)
        {
            var a=Owner(cs,school,year);var b=Owner(cs,school,year);
            var pa=Prepare(a,workbook,new[]{Canonical(a,1,classId)},out _);
            var pb=Prepare(b,workbook,new[]{Canonical(b,1,classId)},out _);
            Assert.That(pa.ReservedBytes,Is.EqualTo(pb.ReservedBytes));long each=pa.ReservedBytes;
            using(var db=Open(cs))
            {
                long used=db.Database.SqlQuery<long>("SELECT COALESCE(SUM(ReservedCipherBytes),0) FROM dbo.AdminStudentImportJobs").Single();
                long need=AdminStudentImportLedgerStore.MaxGlobalBytes-used-each;
                while(need>0){long take=Math.Min(need,AdminStudentImportLedgerStore.MaxJobBytes);SeedRetained(db,a,take,false);need-=take;}
            }
            var gate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<ImportLedgerDecision> Admit(PreparedImportAdmission p)
            {await gate.Task;using(var db=Open(cs))return Store(db).Admit(p).Decision;}
            var x=Admit(pa);var y=Admit(pb);gate.SetResult(true);var results=await Task.WhenAll(x,y);
            Assert.That(results.Count(x1=>x1==ImportLedgerDecision.Accepted),Is.EqualTo(1));
            Assert.That(results.Count(x1=>x1==ImportLedgerDecision.Denied),Is.EqualTo(1));
            using(var db=Open(cs))
            {
                Assert.That(db.Database.SqlQuery<long>("SELECT SUM(ReservedCipherBytes) FROM dbo.AdminStudentImportJobs").Single(),Is.EqualTo(AdminStudentImportLedgerStore.MaxGlobalBytes));
                db.Database.ExecuteSqlCommand("UPDATE dbo.AdminStudentImportJobs SET ReservedCipherBytes=0,PurgedAtUtc=SYSUTCDATETIME() WHERE State=3 AND ReceiptExpiresAtUtc<=SYSUTCDATETIME()");
            }
            while(true)
            {
                int active;using(var db=Open(cs))active=db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0").Single();
                if(active>=AdminStudentImportLedgerStore.MaxActive)break;
                var owner=Owner(cs,school,year);var p=Prepare(owner,workbook,new[]{Canonical(owner,1,classId)},out _);
                using(var db=Open(cs))Assert.That(Store(db).Admit(p).Decision,Is.EqualTo(ImportLedgerDecision.Accepted));
            }
            var last=Owner(cs,school,year);var lastPrepared=Prepare(last,workbook,new[]{Canonical(last,1,classId)},out _);
            using(var db=Open(cs))
            {
                Assert.That(Store(db).Admit(lastPrepared).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
                Assert.That(db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.AdminStudentImportJobs WHERE IsTerminal=0").Single(),Is.EqualTo(16));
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
                Assert.That(Store(db).Admit(lastPrepared).Decision,Is.EqualTo(ImportLedgerDecision.Denied));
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
