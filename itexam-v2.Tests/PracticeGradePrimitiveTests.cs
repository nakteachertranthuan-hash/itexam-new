using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Google;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture,NonParallelizable]
    public class PracticeGradePrimitiveTests
    {
        private static readonly CancellationToken Stop=CancellationToken.None;
        private static readonly DateTime PriorClose=new DateTime(2026,12,20,9,0,0);
        private static readonly DateTime PriorGrade=new DateTime(2026,12,20,10,0,0);

        private sealed class FakeDrive : IPracticeFileStorage,IPracticeWriterRecoveryStorage
        {
            internal int Published,Contained;
            internal Func<Task> Before,After;
            internal Exception Fail,FailAfter;
            internal bool ContainmentResult=true;
            public async Task SetSubmittedPracticeViewerAsync(string fileId,string permissionId,WorkspaceAppType appType,bool allowPrivateDrawing=false)
            {
                Assert.That(fileId,Does.StartWith("synthetic-grade-"));
                if(Before!=null)await Before();
                // Simulates exact provider's fresh check before new public-reader effect.
                await PracticeClosurePublicationWindow.CheckAsync(Stop);
                if(Fail is GoogleApiException||Fail is DriveBusyException){var ex=Fail;Fail=null;throw ex;}
                Published++;
                if(After!=null)await After();
                if(Fail!=null){var ex=Fail;Fail=null;throw ex;}
                if(FailAfter!=null){var ex=FailAfter;FailAfter=null;throw ex;}
            }
            public Task<bool> ContainWriterIntentAsync(string requestKey,string fileId,WorkspaceAppType appType,
                string knownPermissionId,string studentEmailHash,bool preserveSubmittedReader,CancellationToken token)
            {
                Assert.That(fileId,Does.StartWith("synthetic-grade-"));
                Assert.That(preserveSubmittedReader,Is.False);
                Contained++;return Task.FromResult(ContainmentResult);
            }
            public Task<string> ResolveWriterIntentFileAsync(string requestKey,string knownFileId,WorkspaceAppType appType,CancellationToken token)=>throw Unexpected();
            static Exception Unexpected()=>new AssertionException("Unexpected fake Drive method; no real provider.");
            public Task<(CloudFileMetadata File,string PermissionId)> CreatePracticeFileAsync(string templateFileId,string fileName,CloudNativeDocType docType,string studentEmail,string parentFolderId=null)=>throw Unexpected();
            public Task<(CloudFileMetadata File,string PermissionId)> CreatePracticeFileOnceAsync(string requestKey,string templateFileId,string fileName,CloudNativeDocType docType,string studentEmail,string parentFolderId=null)=>throw Unexpected();
            public Task<string> OpenPracticeFileAsync(string cloudFileId,string permissionId,string studentEmail)=>throw Unexpected();
            public Task<string> CreatePracticeFolderAsync(string parentFolderId,string name)=>throw Unexpected();
            public Task<string> SavePrivateImageAsync(string existingFileId,string parentFolderId,string fileName,byte[] content)=>throw Unexpected();
            public Task<byte[]> DownloadPrivateImageAsync(string fileId)=>throw Unexpected();
            public Task DeletePrivateItemAsync(string fileId)=>throw Unexpected();
            public Task<string> GetPrivateItemParentAsync(string fileId)=>throw Unexpected();
            public Task SetPracticeFileEditableAsync(string cloudFileId,string permissionId,bool editable,string studentEmail=null)=>throw Unexpected();
            public Task<string> GrantPracticeViewerAsync(string cloudFileId,string studentPermissionId,string teacherEmail,DateTime? cutoffLocal=null,DateTime? expiresAtUtc=null)=>throw Unexpected();
            public Task RevokePracticeViewerAsync(string cloudFileId,string drivePermissionId)=>throw Unexpected();
            public Task<Stream> ExportPracticePdfAsync(string cloudFileId,bool usesPrivateStorage)=>throw Unexpected();
            public Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId,DateTime cutoffLocal)=>throw Unexpected();
        }

        private sealed class Fixture
        {
            internal Func<ItExamDbContext> Open;
            internal UserSessionModel Teacher,Student;
            internal int TopicId,AssignmentId,ClassId,UnassignedStudentId;
            internal readonly List<int> Ids=new List<int>();
            internal readonly List<Guid> WriterIds=new List<Guid>();
            internal readonly List<Guid> OldClosureIds=new List<Guid>();
        }

        private static ItExamDbContext Open(string cs)
        {
            var db=new ItExamDbContext();db.Database.Connection.ConnectionString=cs;return db;
        }
        private static async Task<int> ScalarInt(Fixture f,string sql,params object[] args)
        { using(var db=f.Open())return await db.Database.SqlQuery<int>(sql,args).SingleAsync(); }
        private static async Task<long> Revision(Fixture f,int id)
        { using(var db=f.Open())return await db.Database.SqlQuery<long>("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@p0",id).SingleAsync(); }
        private static async Task<PracticeGradeIntent.Intent> Receipt(Fixture f,Guid nonce)
        { using(var db=f.Open())return await PracticeGradeIntent.ReadAsync(db,nonce); }
        private static Task<PracticeGradeContext> Context(Fixture f,int id)=>PracticeGradeIntent.ReadContextAsync(f.Open,id,f.Teacher);
        private static Task<PracticeGradeReceipt> Accept(Fixture f,PracticeGradeContext context,Guid nonce,string score="8,255",string feedback="  new grade  ")=>
            PracticeGradeIntent.AcceptAsync(f.Open,context,nonce,score,feedback,f.Teacher);
        private static async Task Due(Fixture f,Guid nonce)
        { using(var db=f.Open())Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE RequestId=@p0 AND Operation=3 AND State=0",nonce),Is.EqualTo(1)); }
        private static async Task AssertPrior(Fixture f,int id,long revision=0)
        {
            using(var db=f.Open())
            {
                var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                Assert.That(row.Score,Is.EqualTo(2.5m));Assert.That(row.TeacherFeedback,Is.EqualTo("prior  "));
                Assert.That(row.GradedAt,Is.EqualTo(PriorGrade));Assert.That(row.ClosedOrSubmittedAt,Is.EqualTo(PriorClose));
                Assert.That(row.GradedByUserId,Is.EqualTo(f.Teacher.UserId));
            }
            Assert.That(await Revision(f,id),Is.EqualTo(revision));
        }
        private static async Task<int> NewPractice(Fixture f,bool closed=false,int? student=null)
        {
            using(var db=f.Open())
            {
                var gen=Guid.NewGuid();
                var user=await db.Users.SingleAsync(u=>u.Id==(student??f.Student.UserId));
                var row=new StudentPractice {
                    StudentId=user.Id,ClassId=user.ClassId,TopicId=f.TopicId, PracticeTitle="QA dormant grade primitive",
                    AppType=WorkspaceAppType.GoogleDocs,StorageVersion=PracticeStorageVersions.V2,
                    CloudFileId="synthetic-grade-"+gen.ToString("N"),PermissionId="u:link:synthetic",
                    FileUrl="https://example.invalid/edit",EmbedUrl="https://example.invalid/embed",WorkspaceOpenId=gen,
                    Status=closed?PracticeStatus.Submitted:PracticeStatus.InProgress,
                    AccessMode=closed?WorkspaceAccessMode.AnyoneViewOnly:WorkspaceAccessMode.AnyoneCanEdit,
                    Score=2.5m,TeacherFeedback="prior  ",GradedAt=PriorGrade,GradedByUserId=f.Teacher.UserId,ClosedOrSubmittedAt=PriorClose,
                    EditExpiresAt=closed?(DateTime?)null:DateTime.Now.AddMinutes(30)
                };
                db.StudentPractices.Add(row);await db.SaveChangesAsync();f.Ids.Add(row.Id);return row.Id;
            }
        }
        private static async Task<Fixture> Seed(Func<ItExamDbContext> open)
        {
            var f=new Fixture{Open=open};
            using(var db=open())
            {
                int school=(await db.Schools.FirstAsync(schoolRow=>schoolRow.IsActive)).Id, subject=(await db.Subjects.FirstAsync(subjectRow=>subjectRow.IsActive)).Id;
                string suffix=Guid.NewGuid().ToString("N").Substring(0,8);
                var cls=new SchoolClass{SchoolId=school,ClassName="QA-grade-"+suffix,Grade=GradeLevel.Grade6,SchoolYear="2026-2027",IsActive=true};
                var unassigned=new SchoolClass{SchoolId=school,ClassName="QA-other-"+suffix,Grade=GradeLevel.Grade6,SchoolYear="2026-2027",IsActive=true};
                db.Classes.AddRange(new[]{cls,unassigned});await db.SaveChangesAsync();
                var t=new AppUser{Username="qa-grade-t-"+suffix,Email="qa-grade-t-"+suffix+"@example.invalid",FullName="QA teacher",Role=UserRole.Teacher,
                    SchoolId=school,SubjectId=subject,IsActive=true,SecurityStamp=Guid.NewGuid().ToString("N")};
                var s=new AppUser{Username="qa-grade-s-"+suffix,Email="qa-grade-s-"+suffix+"@example.invalid",FullName="QA student",Role=UserRole.Student,
                    SchoolId=school,ClassId=cls.Id,IsActive=true,SecurityStamp=Guid.NewGuid().ToString("N")};
                var other=new AppUser{Username="qa-grade-o-"+suffix,Email="qa-grade-o-"+suffix+"@example.invalid",FullName="QA other class",Role=UserRole.Student,
                    SchoolId=school,ClassId=unassigned.Id,IsActive=true,SecurityStamp=Guid.NewGuid().ToString("N")};
                db.Users.AddRange(new[]{t,s,other});await db.SaveChangesAsync();
                var assignment=new TeacherClassAssignment{TeacherId=t.Id,ClassId=cls.Id,SubjectId=subject,SchoolYear=cls.SchoolYear,IsActive=true};
                var topic=new PracticeTopic{Title="QA grade primitive",SchoolId=school,SubjectId=subject,Grade=cls.Grade,
                    AppType=WorkspaceAppType.GoogleDocs,CreatedByUserId=t.Id,IsPublished=true};
                db.TeacherClassAssignments.Add(assignment);db.PracticeTopics.Add(topic);await db.SaveChangesAsync();
                f.Teacher=new UserSessionModel{UserId=t.Id,Role=t.Role,SchoolId=school,SubjectId=subject};
                f.Student=new UserSessionModel{UserId=s.Id,Role=s.Role,SchoolId=school,ClassId=cls.Id,Grade=cls.Grade};
                f.TopicId=topic.Id;f.AssignmentId=assignment.Id;f.ClassId=cls.Id;f.UnassignedStudentId=other.Id;
                return f;
            }
        }

        [Test]
        public async Task DormantGradePrimitiveExactPrivateSqlAtomicApplyAndFakeRemoteFaults()
        {
            Assert.That(HostingEnvironment.IsHosted,Is.False,"No runtime IIS host.");
            string source=Environment.GetEnvironmentVariable("ITEXAM_MIGRATION_TEST_SQL");
            if(string.IsNullOrWhiteSpace(source))Assert.Ignore("Explicit private migration fixture required.");
            var sql=new SqlConnectionStringBuilder(source);
            Assert.That(sql.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity,Is.True);Assert.That(sql.UserID,Is.Empty);Assert.That(sql.Password,Is.Empty);
            Assert.That(sql.AttachDBFilename,Is.Empty);Assert.That(sql.FailoverPartner,Is.Empty);
            Assert.That(sql.InitialCatalog,Does.StartWith("ITExam_Migration_"));
            string suffix=sql.InitialCatalog.Substring("ITExam_Migration_".Length);
            Assert.That(Regex.IsMatch(suffix,@"\A[A-Za-z0-9_]{1,50}\z"),Is.True);
            string name="ITExam_GradePrimitive_"+suffix+"_"+Guid.NewGuid().ToString("N").Substring(0,12);
            var master=new SqlConnectionStringBuilder(sql.ConnectionString){InitialCatalog="master"};
            using(var conn=new SqlConnection(master.ConnectionString))
            {
                conn.Open();using(var cmd=conn.CreateCommand())
                {cmd.CommandText="SELECT DB_ID(@name)";cmd.Parameters.AddWithValue("@name",name);Assert.That(cmd.ExecuteScalar(),Is.EqualTo(DBNull.Value));}
            }
            sql.InitialCatalog=name;
            string cs=sql.ConnectionString;
            Func<ItExamDbContext> open=()=>Open(cs);
            var migrator=new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(cs,"System.Data.SqlClient")});
            migrator.Update("202612261605000_AddDurableStudentImportJobs");
            using(var prior=open())
                Assert.That(await PracticeGradeActivation.ReadSchemaAsync(prior),Is.EqualTo(GradeSchemaMode.Preactivation));
            migrator.Update("202612261615000_AddPracticeGradeIntents"); // Rehearse exact dormant50, not later raw schemas.
            Guid owner=Guid.NewGuid();bool marked=false,relaxed=false;Fixture f=null;
            try
            {
                using(var db=open())
                {
                    Assert.That(await db.Database.SqlQuery<string>("SELECT DB_NAME()").SingleAsync(),Is.EqualTo(name));
                    Assert.That(await db.Database.SqlQuery<string>("SELECT MAX(MigrationId) FROM dbo.__MigrationHistory").SingleAsync(),Is.EqualTo("202612261615000_AddPracticeGradeIntents"));
                    Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.__MigrationHistory WHERE ContextKey=N'itexam_v2.Migrations.Configuration'").SingleAsync(),Is.EqualTo(50));
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM sys.check_constraints
WHERE name IN('CK_ClosureIntent_Operation','CK_ClosureIntent_GradeDormant','CK_StudentPractice_GradeRevisionDormant') AND is_disabled=0 AND is_not_trusted=0").SingleAsync(),Is.EqualTo(3));
                    await db.Database.ExecuteSqlCommandAsync("CREATE TABLE dbo.GradePrimitiveFixtureOwner(Token uniqueidentifier NOT NULL PRIMARY KEY)");
                    Assert.That(await db.Database.ExecuteSqlCommandAsync("INSERT dbo.GradePrimitiveFixtureOwner(Token) VALUES(@p0)",owner),Is.EqualTo(1));marked=true;
                }
                f=await Seed(open);
                int closed=await NewPractice(f,true);
                // Current true dormant schema: even constructed internal context
                // cannot accept a grade. No Grade row/revision or fake Drive.
                using(var db=open())
                {
                    Assert.That(await PracticeGradeIntent.ActivationAllowedAsync(db),Is.False);
                    Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Dormant));
                    Assert.That(PracticeGradeActivation.Decide(await PracticeGradeActivation.ReadSchemaAsync(db),"false"),Is.EqualTo(GradeAdmissionMode.Legacy));
                    Assert.That(PracticeGradeActivation.Decide(await PracticeGradeActivation.ReadSchemaAsync(db),"true"),Is.EqualTo(GradeAdmissionMode.Unavailable));
                    var priorQa=QaIsolation.ReadSetting;
                    try
                    {
                        QaIsolation.ReadSetting=()=>"true";
                        Assert.That(await PracticeGradeActivation.ModeAsync(db),Is.EqualTo(GradeAdmissionMode.Unavailable));
                        // Old GradePracticeAsync always called the queue cancel gate before
                        // ApplyGradeAsync, even for closed SQL-only and V1 drawing work.
                        Assert.ThrowsAsync<InvalidOperationException>(async()=>await PracticeDriveQueue.CancelPendingAsync(db,PracticeDriveJobKind.ReopenPracticeFile,closed));
                    }
                    finally{QaIsolation.ReadSetting=priorQa;}
                    var row=await PracticeClosureIntent.IncludeScope(db.StudentPractices).SingleAsync(p=>p.Id==closed);
                    var context=new PracticeGradeContext(PracticeGradeSnapshot.From(row,0),f.Teacher.UserId,f.Teacher.SchoolId,f.Teacher.ClassId);
                    Assert.That((await Accept(f,context,Guid.NewGuid())).IsSuccess,Is.False);
                }
                Assert.That(await Context(f,closed),Is.Null);
                Assert.That(await Revision(f,closed),Is.Zero);
                var dormantDrive=new FakeDrive();
                Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,dormantDrive,Stop),Is.False);
                Assert.That(await PracticeGradeIntent.CollectAsync(f.Open,Stop),Is.Zero);
                Assert.That(dormantDrive.Published+dormantDrive.Contained,Is.Zero);
                // Exact owned new isolated catalog only; no runtime activation switch.
                using(var db=open())
                using(var tx=db.Database.BeginTransaction())
                {
                    Assert.That(await db.Database.SqlQuery<Guid>("SELECT Token FROM dbo.GradePrimitiveFixtureOwner").SingleAsync(),Is.EqualTo(owner));
                    await db.Database.ExecuteSqlCommandAsync("ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_Operation,CK_ClosureIntent_GradeDormant");
                    await db.Database.ExecuteSqlCommandAsync("ALTER TABLE dbo.StudentPractices DROP CONSTRAINT CK_StudentPractice_GradeRevisionDormant");
                    Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Unknown),"Missing barriers alone cannot activate transport.");
                    // Test-only exact future shape, not a deployable migration.
                    await db.Database.ExecuteSqlCommandAsync("ALTER TABLE dbo.PracticeClosureIntents WITH CHECK ADD CONSTRAINT CK_ClosureIntent_OperationV1 CHECK(Operation IN(1,2,3))");
                    Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Unknown),"Operation check without marker cannot activate transport.");
                    await db.Database.ExecuteSqlCommandAsync("EXEC sys.sp_addextendedproperty @name=N'ITExam.PracticeGradeActivation',@value=1");
                    Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Active));
                    tx.Commit();relaxed=true;
                }
                using(var db=open())Assert.That(await PracticeGradeIntent.ActivationAllowedAsync(db),Is.True,"Test-only derived catalog barriers relaxed.");
                var drive=new FakeDrive();
                await AssertScopeHistory(f,closed);
                await AssertSharedOldClosureFence(f,drive);
                await AssertWorkerLane(f);
                await AssertSqlOnlyAndReplay(f,closed,drive);
                await AssertDrawingAndPreparing(f,drive);
                await AssertSlowAndLostReply(f,drive);
                await AssertExpiredLease(f,drive);
                await AssertAtomicRollback(f,drive,name);
                await AssertFaults(f,drive);
                await AssertTransport(f,drive);
                TestContext.WriteLine("Private Grade primitive: exact disposable catalog, no host, shared fence/op filters, SQL-only/no remote proof, atomic grade/revision, remote 5s independent SQL, 403/429/lost/stale generation+revision+values+teacher, unknown writer HOLD and exact replay.");
            }
            finally
            {
                if(marked)
                {
                    using(var db=open())
                    using(var tx=db.Database.BeginTransaction())
                    {
                        Assert.That(await db.Database.SqlQuery<string>("SELECT DB_NAME()").SingleAsync(),Is.EqualTo(name));
                        Assert.That(await db.Database.SqlQuery<Guid>("SELECT Token FROM dbo.GradePrimitiveFixtureOwner").SingleAsync(),Is.EqualTo(owner));
                        if(relaxed)
                        {
                            if(f!=null)
                            {
                                foreach(int id in f.Ids)
                                {
                                    await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeClosureIntents WHERE PracticeId=@p0 AND Operation=3",id);
                                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET GradeRevision=0 WHERE Id=@p0",id);
                                }
                                foreach(Guid writer in f.WriterIds)
                                    await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeWriterIntents WHERE GenerationId=@p0",writer);
                                foreach(Guid old in f.OldClosureIds)
                                    await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeClosureIntents WHERE RequestId=@p0 AND Operation IN(1,2)",old);
                            }
                            Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE Operation=3").SingleAsync(),Is.Zero);
                            Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.StudentPractices WHERE GradeRevision<>0").SingleAsync(),Is.Zero);
                            await db.Database.ExecuteSqlCommandAsync("EXEC sys.sp_dropextendedproperty @name=N'ITExam.PracticeGradeActivation'");
                            await db.Database.ExecuteSqlCommandAsync("ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_OperationV1");
                            await db.Database.ExecuteSqlCommandAsync(@"ALTER TABLE dbo.PracticeClosureIntents WITH CHECK ADD
CONSTRAINT CK_ClosureIntent_Operation CHECK (Operation IN(1,2)),
CONSTRAINT CK_ClosureIntent_GradeDormant CHECK (Operation<>3)");
                            await db.Database.ExecuteSqlCommandAsync(@"ALTER TABLE dbo.StudentPractices WITH CHECK ADD
CONSTRAINT CK_StudentPractice_GradeRevisionDormant CHECK (GradeRevision=0)");
                        }
                        Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM sys.check_constraints
WHERE name IN('CK_ClosureIntent_Operation','CK_ClosureIntent_GradeDormant','CK_StudentPractice_GradeRevisionDormant') AND is_disabled=0 AND is_not_trusted=0").SingleAsync(),Is.EqualTo(3));
                        Assert.That(await PracticeGradeIntent.ActivationAllowedAsync(db),Is.False);
                        Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Dormant));
                        Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM sys.extended_properties WHERE class=0 AND name=N'ITExam.PracticeGradeActivation'").SingleAsync(),Is.Zero);
                        tx.Commit();
                    }
                    // No broad database drop/kill. Unique catalog is CI-disposable;
                    // all grade rows/revisions cleaned, exact trusted guards restored.
                    TestContext.WriteLine("Private Grade primitive: exact fixture owner verified; all Grade intents/revisions removed and three trusted dormant barriers restored.");
                }
            }
        }

        private static async Task AssertWorkerLane(Fixture f)
        {
            var drive=new FakeDrive();
            int first=await NewPractice(f),second=await NewPractice(f),blocked=await NewPractice(f);
            var n1=Guid.NewGuid();var n2=Guid.NewGuid();var n3=Guid.NewGuid();
            Assert.That((await Accept(f,await Context(f,first),n1)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            Assert.That((await Accept(f,await Context(f,second),n2)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            Assert.That((await Accept(f,await Context(f,blocked),n3)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            int driveJob;
            using(var db=f.Open())
            {
                Assert.That(await PracticeGradeActivation.ModeAsync(db),Is.EqualTo(GradeAdmissionMode.Paused));
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=DATEADD(second,-60,SYSUTCDATETIME()) WHERE RequestId=@p0",n1);
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=DATEADD(second,-30,SYSUTCDATETIME()) WHERE RequestId=@p0",n2);
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=DATEADD(second,-120,SYSUTCDATETIME()) WHERE RequestId=@p0",n3);
                var conflicting=new PracticeDriveJob{Kind=PracticeDriveJobKind.LockPracticeFile,TargetId=blocked,
                    AvailableAtUtc=DateTime.UtcNow,LeaseToken=Guid.NewGuid(),LeaseUntilUtc=DateTime.UtcNow.AddMinutes(5),
                    CreatedAtUtc=DateTime.UtcNow,DriveRequestKey=Guid.NewGuid().ToString("N")};
                db.PracticeDriveJobs.Add(conflicting);await db.SaveChangesAsync();driveJob=conflicting.Id;
            }
            try
            {
                Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.True);
                Assert.That((await Receipt(f,n1)).State,Is.EqualTo(1));Assert.That((await Receipt(f,n2)).State,Is.Zero);
                Assert.That((await Receipt(f,n3)).Attempts,Is.Zero);Assert.That(drive.Published,Is.EqualTo(1));
                await AssertPrior(f,second);await AssertPrior(f,blocked);
                // A fake lost remote reply consumes only that exact candidate. Next
                // wake retries once after backoff, preserving sticky ambiguity.
                drive.Fail=new IOException("synthetic worker lost reply");
                Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.True);
                var pending=await Receipt(f,n2);
                Assert.That(pending.State,Is.Zero);Assert.That(pending.Indeterminate,Is.True);await AssertPrior(f,second);
                await Due(f,n2);Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.True);
                Assert.That((await Receipt(f,n2)).State,Is.EqualTo(1));Assert.That((await Receipt(f,n2)).Indeterminate,Is.True);
                Assert.That(await Revision(f,second),Is.EqualTo(1L));
                Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.False,"Earlier due conflicting lease is skipped without effect.");
                Assert.That((await Receipt(f,n3)).Attempts,Is.Zero);await AssertPrior(f,blocked);
            }
            finally
            {
                using(var db=f.Open())Assert.That(await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeDriveJobs WHERE Id=@p0 AND TargetId=@p1",driveJob,blocked),Is.EqualTo(1));
            }
            // Two independent wake calls racing the single eligible exact request
            // cannot duplicate remote effect or grade revision.
            int before=drive.Published;
            drive.Before=async()=>await Task.Delay(250);
            try
            {
                var raced=await Task.WhenAll(PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop));
                Assert.That(raced.Count(x=>x),Is.EqualTo(1));Assert.That(drive.Published,Is.EqualTo(before+1));
                Assert.That((await Receipt(f,n3)).State,Is.EqualTo(1));Assert.That(await Revision(f,blocked),Is.EqualTo(1L));
            }
            finally{drive.Before=null;}

            int holdId=await NewPractice(f);var holdContext=await Context(f,holdId);var hold=Guid.NewGuid();var writer=Guid.NewGuid();f.WriterIds.Add(writer);
            using(var db=f.Open())
                await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.PracticeWriterIntents
(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,ExpectedFileId,ExpectedPermissionId,CreatedAtUtc)
VALUES(@p0,-1,1,@p1,@p2,@p3,1,@p4,N'u:link:synthetic',SYSUTCDATETIME())",
                    writer,holdId,f.Student.UserId,f.Teacher.SchoolId.Value,holdContext.Snapshot.Closure.CloudFileId);
            Assert.That((await Accept(f,holdContext,hold)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            before=drive.Published;
            Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.True);
            var held=await Receipt(f,hold);
            Assert.That(held.State,Is.EqualTo(2));Assert.That(held.VerifiedAtUtc,Is.Null);
            Assert.That(drive.Published,Is.EqualTo(before));Assert.That(drive.Contained,Is.EqualTo(1));await AssertPrior(f,holdId);
            Assert.That(await PracticeGradeIntent.ProcessNextAsync(f.Open,drive,Stop),Is.False,"HOLD never auto-rearms on worker wakes.");
            Assert.That((await Receipt(f,hold)).Attempts,Is.EqualTo(held.Attempts));
            int mismatch=await NewPractice(f,true);var mismatchNonce=Guid.NewGuid();
            Assert.That((await Accept(f,await Context(f,mismatch),mismatchNonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));
            int caseMismatch=await NewPractice(f,true);var caseNonce=Guid.NewGuid();
            Assert.That((await Accept(f,await Context(f,caseMismatch),caseNonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));
            int trailingMismatch=await NewPractice(f,true);var trailingNonce=Guid.NewGuid();
            Assert.That((await Accept(f,await Context(f,trailingMismatch),trailingNonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));
            using(var db=f.Open())
            {
                // Native legacy columns are varchar, durable receipts nvarchar.
                // Comparing raw byte counts would incorrectly retain exact ASCII
                // identifiers; compare normalized Unicode bytes and BIN2 instead.
                const string columns="name IN(N'CloudFileId',N'DrawingFileId',N'PermissionId')";
                Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.StudentPractices') AND "+columns+" AND TYPE_NAME(user_type_id)=N'varchar'").SingleAsync(),Is.EqualTo(3));
                Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.PracticeClosureIntents') AND "+columns+" AND TYPE_NAME(user_type_id)=N'nvarchar'").SingleAsync(),Is.EqualTo(3));
                Assert.That(await db.Database.SqlQuery<int>(@"SELECT CASE WHEN
 DATALENGTH(p.CloudFileId)*2=DATALENGTH(c.CloudFileId) AND DATALENGTH(p.PermissionId)*2=DATALENGTH(c.PermissionId)
 AND DATALENGTH(CONVERT(nvarchar(max),p.CloudFileId))=DATALENGTH(CONVERT(nvarchar(max),c.CloudFileId))
 AND DATALENGTH(CONVERT(nvarchar(max),p.PermissionId))=DATALENGTH(CONVERT(nvarchar(max),c.PermissionId))
 THEN 1 ELSE 0 END FROM dbo.StudentPractices p JOIN dbo.PracticeClosureIntents c ON c.PracticeId=p.Id
 WHERE c.RequestId=@p0",n1).SingleAsync(),Is.EqualTo(1),"Exact ASCII identifier lengths differ only by native SQL type.");
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET CloudFileId=@p1 WHERE Id=@p0",mismatch,"synthetic-grade-changed-"+Guid.NewGuid().ToString("N"));
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET CloudFileId=UPPER(CloudFileId) WHERE Id=@p0",caseMismatch);
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PermissionId=PermissionId+' ' WHERE Id=@p0",trailingMismatch);
                Assert.That(await db.Database.SqlQuery<int>(@"SELECT CASE WHEN
 CONVERT(nvarchar(max),p.PermissionId) COLLATE Latin1_General_100_BIN2=c.PermissionId COLLATE Latin1_General_100_BIN2
 AND DATALENGTH(CONVERT(nvarchar(max),p.PermissionId))=DATALENGTH(c.PermissionId)+2 THEN 1 ELSE 0 END
 FROM dbo.StudentPractices p JOIN dbo.PracticeClosureIntents c ON c.PracticeId=p.Id WHERE c.RequestId=@p0",trailingNonce).SingleAsync(),Is.EqualTo(1),"Native SQL trailing space is stored; BIN2 equality alone ignores it.");
                TestContext.WriteLine("Private Grade retention: native varchar/nvarchar width normalized; stored trailing space requires exact Unicode byte length.");
                // Age determinate and sticky completed receipts. Current GradeRevision is
                // independent from retention; active HOLD and old Pause remain untouched.
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET CompletedAtUtc=DATEADD(day,-31,SYSUTCDATETIME()) WHERE RequestId IN(@p0,@p1,@p2,@p3,@p4)",n1,n2,mismatchNonce,caseNonce,trailingNonce);
            }
            Assert.That(await PracticeGradeIntent.CollectAsync(f.Open,Stop),Is.EqualTo(1),"Collect exactly one old determinate Unicode-normalized owned receipt.");
            Assert.That(await Receipt(f,n1),Is.Null);Assert.That(await Receipt(f,n2),Is.Not.Null);
            Assert.That(await Receipt(f,n3),Is.Not.Null,"Recent determinate receipt retained.");
            Assert.That(await Receipt(f,hold),Is.Not.Null);Assert.That(await Receipt(f,mismatchNonce),Is.Not.Null,"Changed exact file scope retains audit receipt.");
            Assert.That(await Receipt(f,caseNonce),Is.Not.Null,"BIN2 case-only mismatch retains audit receipt.");
            Assert.That(await Receipt(f,trailingNonce),Is.Not.Null,"Normalized Unicode length rejects trailing-space mismatch.");
            Assert.That(await Revision(f,first),Is.EqualTo(1L));Assert.That(await Revision(f,mismatch),Is.EqualTo(1L));
            using(var db=f.Open())
            {
                var old=await PracticeClosureIntent.ReadAsync(db,f.OldClosureIds.Last());
                Assert.That(old,Is.Not.Null);Assert.That(old.Operation,Is.EqualTo((byte)PracticeClosureOperation.Pause));Assert.That(old.State,Is.Zero);
            }
            TestContext.WriteLine("Private Grade worker: active-paused exact one-per-wake, conflicting lease skipped, concurrent wake lease CAS once, sticky retry, unknown writer HOLD never rearmed, determinate owned 30-day retention only, old Pause and revisions preserved.");
        }

        private static async Task AssertTransport(Fixture f,FakeDrive drive)
        {
            int closed=await NewPractice(f,true);
            var first=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,closed,f.Teacher,Stop);
            Assert.That(first.Current.Snapshot.Score,Is.EqualTo(2.5m));
            Assert.That(first.Current.Snapshot.Feedback,Is.EqualTo("prior  "));
            Assert.That(first.Current.Snapshot.Revision,Is.Zero);
            Assert.That(first.IssuedAtUtc.Kind,Is.EqualTo(DateTimeKind.Utc));
            Assert.That(first.Recovery,Is.Null);Assert.That(first.OtherActive,Is.False);
            using(var db=f.Open())
            {
                Assert.That(await PracticeGradeActivation.ReadSchemaAsync(db),Is.EqualTo(GradeSchemaMode.Active));
                Assert.That(PracticeGradeActivation.Decide(await PracticeGradeActivation.ReadSchemaAsync(db),"false"),Is.EqualTo(GradeAdmissionMode.Paused));
                Assert.That(PracticeGradeActivation.Decide(await PracticeGradeActivation.ReadSchemaAsync(db),"true"),Is.EqualTo(GradeAdmissionMode.Enabled));
            }
            var ticket=new PracticeGradeTicket{Context=first.Current,Nonce=Guid.NewGuid(),IssuedAtUtc=first.IssuedAtUtc,
                ExpiresAtUtc=first.IssuedAtUtc.AddMinutes(30),Admission=true};
            // Actual runtime gate on default-off active private shape refuses new
            // writes; no configuration override and no actual controller/host.
            var paused=await PracticeGradeIntent.AcceptAsync(f.Open,ticket.Context,ticket.Nonce,"8","new",f.Teacher,Stop,
                admissionExpiresUtc:ticket.ExpiresAtUtc,allowNew:true,requireRuntimeGate:true,admissionIssuedUtc:ticket.IssuedAtUtc);
            Assert.That(paused.IsSuccess,Is.False);Assert.That(paused.ReloadRequired,Is.True);
            Assert.That(await Receipt(f,ticket.Nonce),Is.Null);await AssertPrior(f,closed);
            var applied=await PracticeGradeIntent.AcceptAsync(f.Open,ticket.Context,ticket.Nonce,"8","new",f.Teacher,Stop,
                admissionExpiresUtc:ticket.ExpiresAtUtc,admissionIssuedUtc:ticket.IssuedAtUtc);
            Assert.That(applied.Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));
            // Paused admissions still permit a scoped exact replay/read. Expiry
            // must not erase a committed historical receipt or change revision.
            var replay=await PracticeGradeIntent.AcceptAsync(f.Open,ticket.Context,ticket.Nonce,"8","new",f.Teacher,Stop,
                admissionExpiresUtc:DateTime.UtcNow.AddMinutes(-1),allowNew:false,requireRuntimeGate:true,admissionIssuedUtc:DateTime.UtcNow.AddMinutes(-31));
            Assert.That(replay.Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));Assert.That(await Revision(f,closed),Is.EqualTo(1L));
            var read=await PracticeGradeIntent.ReadReceiptAsync(f.Open,ticket,f.Teacher,Stop);
            Assert.That(read.Status,Is.EqualTo(PracticeGradeReceiptStatus.Applied));
            Assert.That(await PracticeGradeIntent.ReadReceiptAsync(f.Open,ticket,f.Student,Stop),Is.Null);
            var refreshed=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,closed,f.Teacher,Stop);
            Assert.That(refreshed.Current.Snapshot.Score,Is.EqualTo(8m));Assert.That(refreshed.Current.Snapshot.Feedback,Is.EqualTo("new"));
            Assert.That(refreshed.Current.Snapshot.Revision,Is.EqualTo(1L));
            Assert.That(refreshed.Current.Snapshot.SameAs(first.Current.Snapshot),Is.False);
            var stale=await PracticeGradeIntent.AcceptAsync(f.Open,first.Current,Guid.NewGuid(),"9","stale",f.Teacher,Stop);
            Assert.That(stale.IsSuccess,Is.False);Assert.That(await Revision(f,closed),Is.EqualTo(1L));

            int openId=await NewPractice(f);var openContext=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,openId,f.Teacher,Stop);
            var pendingTicket=new PracticeGradeTicket{Context=openContext.Current,Nonce=Guid.NewGuid(),IssuedAtUtc=openContext.IssuedAtUtc,
                ExpiresAtUtc=openContext.IssuedAtUtc.AddMinutes(30),Admission=true};
            int beforeDrive=drive.Published;
            Assert.That((await PracticeGradeIntent.AcceptAsync(f.Open,pendingTicket.Context,pendingTicket.Nonce,"9.5"," frozen ",f.Teacher,Stop)).Status,
                Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            var pending=await PracticeGradeIntent.ReadReceiptAsync(f.Open,pendingTicket,f.Teacher,Stop);
            Assert.That(pending.Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));Assert.That(pending.Score,Is.Null);Assert.That(pending.Feedback,Is.Null);
            var recovery=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,openId,f.Teacher,Stop);
            Assert.That(recovery.Recovery.Snapshot.SameAs(pendingTicket.Context.Snapshot),Is.True);
            Assert.That(recovery.Receipt.RequestId,Is.EqualTo(pendingTicket.Nonce));
            Assert.That(recovery.Requested.Score,Is.EqualTo(9.5m));Assert.That(recovery.Requested.Feedback,Is.EqualTo("frozen"));
            Assert.That(recovery.Current.Snapshot.Score,Is.EqualTo(2.5m));
            UserSessionModel another;
            using(var db=f.Open())
            {
                string suffix=Guid.NewGuid().ToString("N").Substring(0,8);
                var teacher=new AppUser{Username="qa-grade-alt-"+suffix,Email="qa-grade-alt-"+suffix+"@example.invalid",
                    FullName="QA second teacher",Role=UserRole.Teacher,SchoolId=f.Teacher.SchoolId,SubjectId=f.Teacher.SubjectId,
                    IsActive=true,SecurityStamp=Guid.NewGuid().ToString("N")};
                db.Users.Add(teacher);await db.SaveChangesAsync();
                var cls=await db.Classes.FindAsync(f.ClassId);
                db.TeacherClassAssignments.Add(new TeacherClassAssignment{TeacherId=teacher.Id,ClassId=f.ClassId,
                    SubjectId=f.Teacher.SubjectId.Value,SchoolYear=cls.SchoolYear,IsActive=true});
                await db.SaveChangesAsync();
                another=new UserSessionModel{UserId=teacher.Id,Role=teacher.Role,SchoolId=teacher.SchoolId,SubjectId=teacher.SubjectId};
            }
            var other=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,openId,another,Stop);
            Assert.That(other,Is.Not.Null);Assert.That(other.OtherActive,Is.True);Assert.That(other.Recovery,Is.Null);
            Assert.That(other.Receipt,Is.Null);Assert.That(other.Requested,Is.Null);
            Assert.That(await PracticeGradeIntent.ReadReceiptAsync(f.Open,pendingTicket,another,Stop),Is.Null);
            Assert.That(drive.Published,Is.EqualTo(beforeDrive),"Admission and status never invoke Drive.");
            await AssertPrior(f,openId);

            int expiryId=await NewPractice(f,true);
            var exp=await PracticeGradeIntent.ReadAdmissionAsync(f.Open,expiryId,f.Teacher,Stop);
            var nonce=Guid.NewGuid();Task<PracticeGradeReceipt> blocked;
            DateTime cutoff;
            using(var db=f.Open())
            using(var lockTx=db.Database.BeginTransaction(IsolationLevel.Serializable))
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db,expiryId);
                cutoff=DateTime.SpecifyKind(await db.Database.SqlQuery<DateTime>("SELECT SYSUTCDATETIME()").SingleAsync(),DateTimeKind.Utc).AddSeconds(1);
                blocked=Task.Run(()=>PracticeGradeIntent.AcceptAsync(f.Open,exp.Current,nonce,"9","expire while locked",f.Teacher,Stop,
                    admissionExpiresUtc:cutoff,admissionIssuedUtc:cutoff.AddMinutes(-30)));
                await Task.Delay(1800);
                Assert.That(blocked.IsCompleted,Is.False,"Acceptance waits behind same exact target lock.");
                lockTx.Commit();
            }
            var expired=await blocked;
            Assert.That(expired.IsSuccess,Is.False);Assert.That(expired.ReloadRequired,Is.True);
            Assert.That(await Receipt(f,nonce),Is.Null);await AssertPrior(f,expiryId);
            DateTime futureIssued;
            using(var db=f.Open())futureIssued=DateTime.SpecifyKind(await db.Database.SqlQuery<DateTime>("SELECT SYSUTCDATETIME()").SingleAsync(),DateTimeKind.Utc).AddMinutes(5);
            var futureNonce=Guid.NewGuid();
            var future=await PracticeGradeIntent.AcceptAsync(f.Open,exp.Current,futureNonce,"9","future issue",f.Teacher,Stop,
                admissionExpiresUtc:futureIssued.AddMinutes(30),admissionIssuedUtc:futureIssued);
            Assert.That(future.IsSuccess,Is.False);Assert.That(future.ReloadRequired,Is.True);
            Assert.That(await Receipt(f,futureNonce),Is.Null);await AssertPrior(f,expiryId);
            var missing=await PracticeGradeIntent.ReadReceiptAsync(f.Open,new PracticeGradeTicket{
                Context=exp.Current,Nonce=nonce,IssuedAtUtc=cutoff.AddMinutes(-30),ExpiresAtUtc=cutoff,Admission=true},f.Teacher,Stop);
            Assert.That(missing.ReloadRequired,Is.True);Assert.That(missing.DefinitiveNoIntent,Is.False);
            TestContext.WriteLine("Private Grade transport: same locked current context, default-off active pause/no legacy admission, exact expired replay, owner recovery/read-only generic other teacher fence, delayed acceptance crossing SQL UTC expiry and future issue refuse new intent.");
        }

        private static async Task AssertScopeHistory(Fixture f,int closed)
        {
            var teacher=f.Teacher;
            Assert.That(await PracticeGradeIntent.ReadContextAsync(f.Open,closed,
                new UserSessionModel{UserId=teacher.UserId,Role=UserRole.Teacher,SchoolId=teacher.SchoolId+9000,SubjectId=teacher.SubjectId}),Is.Null);
            int movedClass;
            using(var db=f.Open())
                movedClass=(await db.Users.FindAsync(f.UnassignedStudentId)).ClassId.Value;
            // Same-school historical recorded class remains authorized. Null legacy
            // class deliberately follows existing current-class scope fallback.
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.Users SET ClassId=@p1 WHERE Id=@p0",f.Student.UserId,movedClass);
            try
            {
                Assert.That(await Context(f,closed),Is.Not.Null);
                int legacy=await NewPractice(f,true);
                using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET ClassId=NULL WHERE Id=@p0",legacy);
                Assert.That(await Context(f,legacy),Is.Null);
            }
            finally{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.Users SET ClassId=@p1 WHERE Id=@p0",f.Student.UserId,f.ClassId);}
            int alienSubject;
            using(var db=f.Open())
            {
                var subject=new Subject{SubjectCode="qa-grade-"+Guid.NewGuid().ToString("N").Substring(0,10),SubjectName="QA unassigned subject",IsActive=true};
                db.Subjects.Add(subject);await db.SaveChangesAsync();alienSubject=subject.Id;
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",f.TopicId,alienSubject);
            }
            try{Assert.That(await Context(f,closed),Is.Null);}
            finally
            {
                using(var db=f.Open())
                {
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",f.TopicId,teacher.SubjectId.Value);
                    db.Subjects.Remove(await db.Subjects.FindAsync(alienSubject));await db.SaveChangesAsync();
                }
            }
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.Users SET IsActive=0 WHERE Id=@p0",teacher.UserId);
            try{Assert.That(await Context(f,closed),Is.Null);}
            finally{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.Users SET IsActive=1 WHERE Id=@p0",teacher.UserId);}
            Assert.That(await Context(f,closed),Is.Not.Null);
            int stale=await NewPractice(f);
            var staleContext=await Context(f,stale);
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET WorkspaceOpenId=NEWID() WHERE Id=@p0",stale);
            var nonce=Guid.NewGuid();
            Assert.That((await Accept(f,staleContext,nonce)).IsSuccess,Is.False,"Stale pre-accept open generation refuses grade even at same revision.");
            Assert.That(await Receipt(f,nonce),Is.Null);await AssertPrior(f,stale);
            var staleFileContext=await Context(f,stale);
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET CloudFileId=@p1 WHERE Id=@p0",stale,"synthetic-grade-new-file-"+Guid.NewGuid().ToString("N"));
            nonce=Guid.NewGuid();
            Assert.That((await Accept(f,staleFileContext,nonce)).IsSuccess,Is.False,"Stale viewed file refuses grade even at same revision/generation.");
            Assert.That(await Receipt(f,nonce),Is.Null);await AssertPrior(f,stale);
            var sharedContext=await Context(f,stale);int other=await NewPractice(f);
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET CloudFileId=@p1 WHERE Id=@p0",other,sharedContext.Snapshot.Closure.CloudFileId);
            nonce=Guid.NewGuid();
            Assert.That((await Accept(f,sharedContext,nonce)).IsSuccess,Is.False,"Cross-target file reference must not stage a remote mutation.");
            Assert.That(await Receipt(f,nonce),Is.Null);await AssertPrior(f,stale);
        }

        private static async Task AssertSharedOldClosureFence(Fixture f,FakeDrive drive)
        {
            int id=await NewPractice(f);
            var context=await Context(f,id);var snapshot=context.Snapshot.Closure;
            Guid old=Guid.NewGuid();f.OldClosureIds.Add(old);
            using(var db=f.Open())
            {
                Assert.That(await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.PracticeClosureIntents
(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,AppType,StorageVersion,OpenGeneration,CloudFileId,PermissionId,
ExpectedStatus,ExpectedAccessMode,ActorId,ActorRole,ActorSchoolId,ActorClassId,RequestedSubmit,Operation,CreatedAtUtc,AvailableAtUtc)
VALUES(@p0,@p1,@p2,@p3,@p4,@p5,@p6,1,2,@p7,@p8,N'u:link:synthetic',1,1,@p2,3,@p3,@p6,0,1,SYSUTCDATETIME(),SYSUTCDATETIME())",
                    old,id,snapshot.StudentId,snapshot.SchoolId,snapshot.TopicId,snapshot.SubjectId,snapshot.ClassId,
                    snapshot.OpenGeneration,snapshot.CloudFileId),Is.EqualTo(1));
            }
            Assert.That((await Accept(f,context,Guid.NewGuid())).IsSuccess,Is.False,"Old active Pause owns shared fence.");
            Assert.That((await Accept(f,context,old)).IsSuccess,Is.False,"Grade cannot consume old closure nonce.");
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,old,Stop),Is.False);
            using(var db=f.Open())
            {
                Assert.That(await PracticeGradeIntent.ReadAsync(db,old),Is.Null);
                var existing=await PracticeClosureIntent.ReadAsync(db,old);
                Assert.That(existing.Operation,Is.EqualTo((byte)PracticeClosureOperation.Pause));Assert.That(existing.State,Is.Zero);
                Assert.That(await PracticeClosureIntent.HasActiveAsync(db,id),Is.True);
            }
            Assert.That(drive.Published+drive.Contained,Is.Zero);await AssertPrior(f,id);
        }

        private static async Task AssertSqlOnlyAndReplay(Fixture f,int closed,FakeDrive drive)
        {
            var context=await Context(f,closed);Assert.That(context,Is.Not.Null);
            var nonce=Guid.NewGuid();
            var applied=await Accept(f,context,nonce);
            Assert.That(applied.IsSuccess,Is.True,applied.Message);Assert.That(applied.Score,Is.EqualTo(8.26m));Assert.That(applied.Feedback,Is.EqualTo("new grade"));
            Assert.That(applied.ExpectedGradeRevision,Is.EqualTo("0"));Assert.That(applied.AppliedGradeRevision,Is.EqualTo("1"));
            var receipt=await Receipt(f,nonce);
            Assert.That(receipt.RequiresRemote,Is.False);Assert.That(receipt.AttemptStartedAtUtc,Is.Null);
            Assert.That(receipt.ObservedAtUtc,Is.Null);Assert.That(receipt.VerifiedAtUtc,Is.Null);Assert.That(receipt.Attempts,Is.Zero);
            Assert.That(receipt.AppliedAtUtc,Is.Not.Null);Assert.That(drive.Published+drive.Contained,Is.Zero);
            using(var db=f.Open())
            {
                var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==closed);
                Assert.That(row.Score,Is.EqualTo(8.26m));Assert.That(row.TeacherFeedback,Is.EqualTo("new grade"));
                Assert.That(row.ClosedOrSubmittedAt,Is.EqualTo(PriorClose));Assert.That(row.Status,Is.EqualTo(PracticeStatus.Graded));
                var legacyFromReceipt=DateTime.SpecifyKind(receipt.AppliedAtUtc.Value,DateTimeKind.Utc).ToLocalTime();
                Assert.That(row.GradedAt.Value,Is.InRange(legacyFromReceipt.AddMilliseconds(-4),legacyFromReceipt.AddMilliseconds(4)),"Same UTC apply instant projected to legacy SQL datetime rounding.");
                Assert.That(await PracticeClosureIntent.ReadAsync(db,nonce),Is.Null,"Old closure reader cannot return Grade receipt.");
                Assert.ThrowsAsync<InvalidOperationException>(async()=>{await PracticeClosureIntent.FindExistingAsync(db,row,f.Teacher,nonce,false,row.WorkspaceOpenId);});
            }
            Assert.That(await Revision(f,closed),Is.EqualTo(1L));
            Assert.That((await Accept(f,context,nonce,"8.255","new grade")).AppliedGradeRevision,Is.EqualTo("1"));
            Assert.That((await Accept(f,context,nonce,"9","different")).IsSuccess,Is.False);
            Assert.That((await Accept(f,context,Guid.NewGuid(),"9","stale")).IsSuccess,Is.False);
            var next=await Context(f,closed);
            var outcomes=await Task.WhenAll(Accept(f,next,Guid.NewGuid(),"9","one"),Accept(f,next,Guid.NewGuid(),"7","two"));
            Assert.That(outcomes.Count(x=>x.IsSuccess),Is.EqualTo(1),"Two requests with same expected revision cannot both ACK.");
            Assert.That(await Revision(f,closed),Is.EqualTo(2L));
            var historical=await Accept(f,context,nonce);
            Assert.That(historical.IsSuccess,Is.True);Assert.That(historical.AppliedGradeRevision,Is.EqualTo("1"));
            Assert.That(await Revision(f,closed),Is.EqualTo(2L));
            // Old retention path cannot collect Grade receipts as Pause/Submit.
            using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET CompletedAtUtc=DATEADD(day,-8,SYSUTCDATETIME()) WHERE RequestId=@p0",nonce);
            await PracticeClosureIntent.CollectAsync(f.Open,Stop);
            Assert.That(await Receipt(f,nonce),Is.Not.Null);
            Assert.That(drive.Published+drive.Contained,Is.Zero);
            int unassigned=await NewPractice(f,false,f.UnassignedStudentId);
            Assert.That(await Context(f,unassigned),Is.Null);
            Assert.That(await PracticeGradeIntent.ReadContextAsync(f.Open,closed,new UserSessionModel{UserId=f.Teacher.UserId,Role=UserRole.Admin,SchoolId=f.Teacher.SchoolId}),Is.Null);
        }

        private static async Task AssertDrawingAndPreparing(Fixture f,FakeDrive drive)
        {
            foreach(string mode in new[]{"drawing-v1","drawing-v2","preparing"})
            {
                int id=await NewPractice(f);
                using(var db=f.Open())
                {
                    var row=await db.StudentPractices.FindAsync(id);
                    row.CloudFileId="";row.PermissionId=null;
                    if(mode!="preparing")
                    {
                        row.AppType=WorkspaceAppType.DrawIO;
                        row.StorageVersion=mode=="drawing-v1"?PracticeStorageVersions.V1:PracticeStorageVersions.V2;
                        if(mode=="drawing-v2")row.DrawingFileId="synthetic-grade-drawing-"+Guid.NewGuid().ToString("N");
                    }
                    await db.SaveChangesAsync();
                }
                var context=await Context(f,id);var nonce=Guid.NewGuid();
                int remote=drive.Published+drive.Contained;
                var accepted=await Accept(f,context,nonce);
                if(mode=="drawing-v2")
                {
                    Assert.That(accepted.Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));await AssertPrior(f,id);
                    Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
                    Assert.That(drive.Published+drive.Contained,Is.EqualTo(remote+1));
                }
                else
                {
                    Assert.That(accepted.IsSuccess,Is.True,accepted.Message);
                    Assert.That(drive.Published+drive.Contained,Is.EqualTo(remote));
                    var row=await Receipt(f,nonce);
                    Assert.That(row.RequiresRemote,Is.False);Assert.That(row.ObservedAtUtc,Is.Null);Assert.That(row.VerifiedAtUtc,Is.Null);
                }
                Assert.That((await Receipt(f,nonce)).State,Is.EqualTo(1));Assert.That(await Revision(f,id),Is.EqualTo(1L));
            }
            // Avoid assuming a preparing SQL-only proof when writer work is pending.
            int waiting=await NewPractice(f);
            using(var db=f.Open())
            {
                var row=await db.StudentPractices.FindAsync(waiting);row.CloudFileId="";row.PermissionId=null;await db.SaveChangesAsync();
                var writer=Guid.NewGuid();f.WriterIds.Add(writer);
                await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.PracticeWriterIntents
(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,RequestKey,CreatedAtUtc)
VALUES(@p0,-1,1,@p1,@p2,@p3,1,@p4,SYSUTCDATETIME())",writer,waiting,f.Student.UserId,f.Teacher.SchoolId.Value,"synthetic-grade-"+writer.ToString("N"));
            }
            var nonceWaiting=Guid.NewGuid();
            Assert.That((await Accept(f,await Context(f,waiting),nonceWaiting)).IsSuccess,Is.False);
            Assert.That(await Receipt(f,nonceWaiting),Is.Null);await AssertPrior(f,waiting);
        }

        private static async Task AssertSlowAndLostReply(Fixture f,FakeDrive drive)
        {
            int id=await NewPractice(f);var context=await Context(f,id);var nonce=Guid.NewGuid();
            int publishedBefore=drive.Published;
            var pending=await Accept(f,context,nonce);
            Assert.That(pending.Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));Assert.That(pending.IsSuccess,Is.False);
            Assert.That(pending.Score,Is.Null);Assert.That(pending.Feedback,Is.Null);
            await AssertPrior(f,id);
            Assert.That(await PracticeClosureIntent.ProcessNextAsync(f.Open,drive,nonce,Stop),Is.False,"Old closure worker cannot claim Grade operation.");
            Assert.That(drive.Published,Is.EqualTo(publishedBefore));
            drive.Before=async()=>{
                await Task.Delay(5000);
                using(var db=f.Open())
                {
                    db.Database.CommandTimeout=3;
                    Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PracticeTitle=N'QA independent same-row write' WHERE Id=@p0",id),Is.EqualTo(1));
                    Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PracticeTitle=N'QA independent other row write' WHERE Id=@p0",f.Ids[0]),Is.EqualTo(1));
                    Assert.That(await PracticeClosureIntent.HasActiveAsync(db,id),Is.True);
                    var own=(await PracticeClosureIntent.PendingForStudentAsync(db,f.Student)).Single(x=>x.PracticeId==id);
                    Assert.That(own.RequestId,Is.Null,"Student cannot retry teacher grade receipt.");
                }
                Assert.That((await Accept(f,context,Guid.NewGuid(),"9","compete")).IsSuccess,Is.False);
                await AssertPrior(f,id);
            };
            drive.Fail=new IOException("synthetic remote lost reply");
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
            var observed=await Receipt(f,nonce);
            Assert.That(observed.Indeterminate,Is.True);Assert.That(observed.CompletedAtUtc,Is.Null);Assert.That(drive.Published,Is.EqualTo(publishedBefore+1));
            await AssertPrior(f,id);
            drive.Before=null;
            await Due(f,nonce);
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
            var finished=await Receipt(f,nonce);
            Assert.That(finished.State,Is.EqualTo(1));Assert.That(finished.Indeterminate,Is.True);Assert.That(finished.VerifiedAtUtc,Is.Not.Null);
            Assert.That(finished.AttemptStartedAtUtc,Is.Not.Null);Assert.That(finished.ObservedAtUtc,Is.Not.Null);
            Assert.That(await Revision(f,id),Is.EqualTo(1L));
            Assert.That((await Accept(f,context,nonce)).IsSuccess,Is.True);Assert.That(drive.Published,Is.EqualTo(publishedBefore+2));
            using(var db=f.Open())
            {
                var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                Assert.That(row.Score,Is.EqualTo(8.26m));Assert.That(row.TeacherFeedback,Is.EqualTo("new grade"));
                Assert.That(row.Status,Is.EqualTo(PracticeStatus.Graded));Assert.That(row.ClosedOrSubmittedAt,Is.EqualTo(PriorClose));
            }
        }

        private static async Task AssertExpiredLease(Fixture f,FakeDrive drive)
        {
            int id=await NewPractice(f);var context=await Context(f,id);var nonce=Guid.NewGuid();var oldLease=Guid.NewGuid();
            Assert.That((await Accept(f,context,nonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            using(var db=f.Open())
                Assert.That(await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents SET LeaseToken=@p1,
LeaseUntilUtc=DATEADD(second,120,SYSUTCDATETIME()),AttemptStartedAtUtc=SYSUTCDATETIME(),ObservedAtUtc=NULL,Attempts=1
WHERE RequestId=@p0 AND Operation=3 AND State=0",nonce,oldLease),Is.EqualTo(1));
            int before=drive.Published;
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.False,"Live old lease cannot be stolen.");
            Assert.That(drive.Published,Is.EqualTo(before));await AssertPrior(f,id);
            using(var db=f.Open())
                Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET LeaseUntilUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE RequestId=@p0 AND LeaseToken=@p1",nonce,oldLease),Is.EqualTo(1));
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
            var row=await Receipt(f,nonce);
            Assert.That(row.State,Is.EqualTo(1));Assert.That(row.Indeterminate,Is.True);Assert.That(row.Attempts,Is.EqualTo(2));
            Assert.That(await Revision(f,id),Is.EqualTo(1L));Assert.That(drive.Published,Is.EqualTo(before+1));
            using(var db=f.Open())
                Assert.That(await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeClosureIntents SET ErrorCode=N'stale fixture'
WHERE RequestId=@p0 AND Operation=3 AND State=0 AND LeaseToken=@p1",nonce,oldLease),Is.Zero);
            TestContext.WriteLine("Private Grade primitive expired lease: old claimant blocked, successor exact monotonic proof and sticky ambiguity, revision applied once.");
        }

        private sealed class FailGradeReceiptWrite : DbCommandInterceptor
        {
            private readonly string catalog;private readonly Guid nonce;
            internal int Hits;
            internal FailGradeReceiptWrite(string catalog,Guid nonce){this.catalog=catalog;this.nonce=nonce;}
            public override void NonQueryExecuting(DbCommand command,DbCommandInterceptionContext<int> context)
            {
                if(command.Connection.Database==catalog && command.CommandText.IndexOf("AppliedGradeRevision=@revision",StringComparison.Ordinal)>=0 &&
                    command.Parameters.Cast<DbParameter>().Any(p=>p.ParameterName.TrimStart('@')=="id"&&p.Value is Guid g&&g==nonce))
                {
                    Hits++;throw new IOException("synthetic grade receipt write failure after grade CAS");
                }
                base.NonQueryExecuting(command,context);
            }
        }

        private static async Task AssertAtomicRollback(Fixture f,FakeDrive drive,string catalog)
        {
            int id=await NewPractice(f);var context=await Context(f,id);var nonce=Guid.NewGuid();
            Assert.That((await Accept(f,context,nonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending));
            var intercept=new FailGradeReceiptWrite(catalog,nonce);Exception failure=null;
            int before=drive.Published;
            DbInterception.Add(intercept);
            try{await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop);}
            catch(Exception ex){failure=ex;}
            finally{DbInterception.Remove(intercept);}
            Assert.That(intercept.Hits,Is.EqualTo(1),"Failure injected only at exact fixture receipt write after atomic grade/revision update.");
            Assert.That(failure,Is.Not.Null);
            Assert.That(failure.ToString(),Does.Contain("synthetic grade receipt write failure"));
            Assert.That(drive.Published,Is.EqualTo(before+1),"Fake ACL closure happened before SQL rollback.");
            await AssertPrior(f,id);
            var pending=await Receipt(f,nonce);
            Assert.That(pending.State,Is.Zero);Assert.That(pending.CompletedAtUtc,Is.Null);Assert.That(pending.AttemptStartedAtUtc,Is.Not.Null);
            Assert.That(pending.AppliedGradeRevision,Is.Null);Assert.That(pending.LeaseToken,Is.Not.Null);
            using(var db=f.Open())
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET LeaseUntilUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE RequestId=@p0 AND Operation=3",nonce);
            Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
            var applied=await Receipt(f,nonce);
            Assert.That(applied.State,Is.EqualTo(1));Assert.That(applied.Indeterminate,Is.True);Assert.That(await Revision(f,id),Is.EqualTo(1L));
            Assert.That(drive.Published,Is.EqualTo(before+2));
            TestContext.WriteLine("Private Grade primitive atomic rollback: injected receipt failure after grade CAS rolled back grade/revision, durable accepted lease survived remote effect, exact successor applied once.");
        }

        private static async Task AssertFaults(Fixture f,FakeDrive drive)
        {
            foreach(string scenario in new[]{"quota","forbidden","quota-after-effect","forbidden-after-effect","validation-after-effect","stale-generation","stale-revision","stale-values","stale-payload","revoked-teacher","revoked-after-effect","unknown-writer","unknown-writer-false","revoked-before-containment","observed-writer"})
            {
                int id=await NewPractice(f);var context=await Context(f,id);var nonce=Guid.NewGuid();
                if(scenario.StartsWith("unknown-writer",StringComparison.Ordinal)||scenario=="observed-writer")
                {
                    var writer=Guid.NewGuid();f.WriterIds.Add(writer);
                    using(var db=f.Open())
                    {
                        string file=context.Snapshot.Closure.CloudFileId;
                        await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.PracticeWriterIntents
(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,ExpectedFileId,ExpectedPermissionId,CreatedAtUtc)
VALUES(@p0,-1,1,@p1,@p2,@p3,1,@p4,N'u:link:synthetic',SYSUTCDATETIME())",
                            writer,id,f.Student.UserId,f.Teacher.SchoolId.Value,file);
                        if(scenario=="observed-writer")
                            await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET ObservedFileId=@p1,ObservedPermissionId=N'u:link:synthetic',
ObservedAtUtc=SYSUTCDATETIME(),AppliedAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0",writer,file);
                    }
                }
                Assert.That((await Accept(f,context,nonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Pending),scenario);
                int published=drive.Published,contained=drive.Contained;
                if(scenario=="quota")drive.Fail=new DriveBusyException(new GoogleApiException("drive","synthetic quota"){HttpStatusCode=(HttpStatusCode)429});
                if(scenario=="forbidden")drive.Fail=new GoogleApiException("drive","synthetic forbidden"){HttpStatusCode=HttpStatusCode.Forbidden};
                if(scenario=="quota-after-effect")drive.FailAfter=new DriveBusyException(new GoogleApiException("drive","synthetic quota after substep"){HttpStatusCode=(HttpStatusCode)429});
                if(scenario=="forbidden-after-effect")drive.FailAfter=new GoogleApiException("drive","synthetic forbidden after substep"){HttpStatusCode=HttpStatusCode.Forbidden};
                if(scenario=="validation-after-effect")drive.FailAfter=new InvalidOperationException("synthetic validation after substep");
                if(scenario=="unknown-writer-false")drive.ContainmentResult=false;
                if(scenario=="revoked-before-containment")
                    using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.TeacherClassAssignments SET IsActive=0 WHERE Id=@p0",f.AssignmentId);
                if(scenario=="stale-generation")drive.After=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET WorkspaceOpenId=NEWID() WHERE Id=@p0",id);};
                if(scenario=="stale-revision")drive.After=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET GradeRevision=1 WHERE Id=@p0",id);};
                if(scenario=="stale-values")drive.After=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET Score=6,TeacherFeedback=N'newer synthetic' WHERE Id=@p0",id);};
                if(scenario=="stale-payload")drive.After=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET RequestedScore=9 WHERE RequestId=@p0 AND Operation=3",nonce);};
                if(scenario=="revoked-teacher")drive.Before=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.TeacherClassAssignments SET IsActive=0 WHERE Id=@p0",f.AssignmentId);};
                if(scenario=="revoked-after-effect")drive.After=async()=>{using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.TeacherClassAssignments SET IsActive=0 WHERE Id=@p0",f.AssignmentId);};
                try{Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True,scenario);}
                finally
                {
                    drive.Before=null;drive.After=null;drive.Fail=null;drive.FailAfter=null;drive.ContainmentResult=true;
                    if(scenario=="revoked-teacher"||scenario=="revoked-after-effect"||scenario=="revoked-before-containment")using(var db=f.Open())await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.TeacherClassAssignments SET IsActive=1 WHERE Id=@p0",f.AssignmentId);
                }
                var row=await Receipt(f,nonce);
                if(scenario=="quota"||scenario=="forbidden"||scenario.EndsWith("-after-effect",StringComparison.Ordinal)&&scenario!="revoked-after-effect")
                {
                    Assert.That(row.State,Is.Zero,scenario);Assert.That(row.Indeterminate,Is.True);
                    Assert.That(row.ObservedAtUtc,Is.Null);Assert.That(row.VerifiedAtUtc,Is.Null);
                    Assert.That(drive.Published,Is.EqualTo(published+(scenario.EndsWith("-after-effect",StringComparison.Ordinal)?1:0)));
                    await AssertPrior(f,id);
                    await Due(f,nonce);Assert.That(await PracticeGradeIntent.ProcessExactAsync(f.Open,drive,nonce,Stop),Is.True);
                    var recovered=await Receipt(f,nonce);
                    Assert.That(recovered.State,Is.EqualTo(1));Assert.That(recovered.Indeterminate,Is.True);
                    Assert.That(recovered.ObservedAtUtc,Is.Not.Null);Assert.That(recovered.VerifiedAtUtc,Is.Not.Null);
                    Assert.That(await Revision(f,id),Is.EqualTo(1L));
                }
                else if(scenario=="observed-writer")
                {
                    Assert.That(row.State,Is.EqualTo(1));Assert.That(await Revision(f,id),Is.EqualTo(1L));
                    Assert.That(await ScalarInt(f,"SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE TargetId=@p0 AND CompletedAtUtc IS NOT NULL",id),Is.EqualTo(1));
                }
                else
                {
                    Assert.That(row.State,Is.EqualTo(2),scenario);Assert.That(row.AppliedGradeRevision,Is.Null);Assert.That(row.CompletedAtUtc,Is.Null);
                    if(scenario=="revoked-teacher")
                    {
                        Assert.That(drive.Published,Is.EqualTo(published),"Fresh pre-publication scope blocks new reader.");
                        Assert.That(row.ObservedAtUtc,Is.Null);Assert.That(row.VerifiedAtUtc,Is.Null);Assert.That(row.Indeterminate,Is.True);
                    }
                    if(scenario=="revoked-after-effect")Assert.That(drive.Published,Is.EqualTo(published+1),"Remote effect does not authorize grade after scope revocation.");
                    if(scenario.StartsWith("unknown-writer",StringComparison.Ordinal)||scenario=="revoked-before-containment")
                    {
                        Assert.That(drive.Published,Is.EqualTo(published));Assert.That(drive.Contained,Is.EqualTo(contained+1));
                        Assert.That(row.VerifiedAtUtc,Is.Null,"Containment never proves submitted viewer policy.");
                        if(scenario=="unknown-writer-false"){Assert.That(row.ObservedAtUtc,Is.Null);Assert.That(row.Indeterminate,Is.True);}
                        else{Assert.That(row.ObservedAtUtc,Is.Not.Null);Assert.That(row.Indeterminate,Is.False);}
                    }
                    if(scenario.StartsWith("unknown-writer",StringComparison.Ordinal))
                    {
                        Assert.That(await ScalarInt(f,"SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE TargetId=@p0 AND CompletedAtUtc IS NULL AND ObservedAtUtc IS NULL",id),Is.EqualTo(1));
                        Assert.That((await Accept(f,context,nonce)).Status,Is.EqualTo(PracticeGradeReceiptStatus.Hold));
                    }
                    if(scenario=="stale-values")
                    {
                        using(var db=f.Open())
                        {
                            var actual=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                            Assert.That(actual.Score,Is.EqualTo(6m));Assert.That(actual.TeacherFeedback,Is.EqualTo("newer synthetic"));
                            Assert.That(actual.Status,Is.EqualTo(PracticeStatus.InProgress));
                        }
                        Assert.That(await Revision(f,id),Is.Zero);
                    }
                    else await AssertPrior(f,id,scenario=="stale-revision"?1:0);
                }
                TestContext.WriteLine("Private Grade primitive fault PASS: "+scenario);
            }
        }
    }
}
