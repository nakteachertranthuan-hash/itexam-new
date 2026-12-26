using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Practices;
using itexam_v2.Services.Practices;
using itexam_v2.Services.CloudStorage;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture,NonParallelizable]
    public sealed class PracticeTopicPdfPrimitiveTests
    {
        private const string Latest="202612261625000_AddPracticeTopicPdfIntents";
        private static int Exec(string cs,string sql,params SqlParameter[] args)
        {
            using(var c=new SqlConnection(cs))
            {c.Open();using(var command=new SqlCommand(sql,c){CommandTimeout=5}){command.Parameters.AddRange(args);return command.ExecuteNonQuery();}}
        }
        private static void CatalogExec(string cs,string sql)
        {using(var c=new SqlConnection(cs)){c.Open();using(var command=new SqlCommand(sql,c){CommandTimeout=120})command.ExecuteNonQuery();}}
        private static T Scalar<T>(string cs,string sql,params SqlParameter[] args)
        {
            using(var c=new SqlConnection(cs))
            {c.Open();using(var command=new SqlCommand(sql,c){CommandTimeout=5}){command.Parameters.AddRange(args);return (T)command.ExecuteScalar();}}
        }
        private static SqlParameter P(string n,object v)=>new SqlParameter(n,v);
        private static ItExamDbContext Context(string cs){var db=new ItExamDbContext();db.Database.Connection.ConnectionString=cs;return db;}
        private static string OldFile(int topic)=>"synthetic-old-pdf";
        private static string Pointer(string cs,int topic)=>Scalar<string>(cs,"SELECT InstructionFileId FROM dbo.PracticeTopics WHERE Id=@topic",P("@topic",topic));
        private static byte[] Version(string cs,int topic)=>Scalar<byte[]>(cs,"SELECT AuthoringVersion FROM dbo.PracticeTopics WHERE Id=@topic",P("@topic",topic));
        private static int Started(string cs,Guid request)=>Scalar<int>(cs,"SELECT Attempts FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r",P("@r",request));
        private static int State(string cs,Guid request)=>Scalar<int>(cs,"SELECT CONVERT(int,State) FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r",P("@r",request));
        private static bool Sticky(string cs,Guid request)=>Scalar<bool>(cs,"SELECT Indeterminate FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r",P("@r",request));
        private static bool Unverified(string cs,Guid request)=>Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r AND VerifiedAtUtc IS NULL",P("@r",request))==1;

        private sealed class Fake : ITopicPdfStaging
        {
            internal int FolderCalls,AllocateCalls,CreateCalls,ReadCalls;
            internal bool MissingFolder,InvalidFolder,InvalidId,HideRead;
            internal Func<Task> DuringCreate;
            internal Action DuringFolder,DuringAllocate;
            internal Action<TopicPdfCreate> AtDispatch;
            internal Exception AfterCreate,BeforeEffect;
            internal Action<TopicPdfFileProof> Damage;
            internal readonly Dictionary<string,TopicPdfCreate> Stored=new Dictionary<string,TopicPdfCreate>(StringComparer.Ordinal);
            public Task<TopicPdfFolderProof> FindExistingFolderAsync(int schoolId,string schoolCode)
            {
                FolderCalls++;DuringFolder?.Invoke();
                return Task.FromResult(MissingFolder?null:new TopicPdfFolderProof{SchoolId=schoolId,SchoolCode=schoolCode,Id="synthetic-folder-"+schoolId,
                    ExactSchoolPath=true,NativeFolder=true,OwnedByMe=true,OwnerOnly=!InvalidFolder,NonShared=true,NotTrashed=true,WritersCannotShare=true});
            }
            public Task<string> AllocateIdAsync(){AllocateCalls++;DuringAllocate?.Invoke();return Task.FromResult(InvalidId?"not a valid identity":"synthetic-pdf-"+Guid.NewGuid().ToString("N"));}
            public async Task CreateIfAbsentAsync(TopicPdfCreate request)
            {
                CreateCalls++;
                AtDispatch?.Invoke(request);
                if(BeforeEffect!=null)throw BeforeEffect;
                Assert.That(request.MimeType,Is.EqualTo("application/pdf"));
                Assert.That(request.MarkerRole,Is.EqualTo("topic-instruction-pdf"));
                Assert.That(request.Name,Is.EqualTo("[p"+request.TopicId+"] new.pdf"));
                Assert.That(Stored.ContainsKey(request.Id),Is.False,"No second create or overwrite for same allocated identity.");
                Stored.Add(request.Id,request);
                if(DuringCreate!=null)await DuringCreate();
                if(AfterCreate!=null)throw AfterCreate;
            }
            public Task<TopicPdfFileProof> ReadExactAsync(TopicPdfRead expected)
            {
                ReadCalls++;
                string id=expected.Id;
                if(HideRead||!Stored.TryGetValue(id,out var x))return Task.FromResult<TopicPdfFileProof>(null);
                var p=new TopicPdfFileProof{RequestId=x.RequestId,TopicId=x.TopicId,SchoolId=x.SchoolId,Length=x.Bytes.Length,
                    Id=x.Id,FolderId=x.FolderId,MimeType=x.MimeType,MarkerRole=x.MarkerRole,Sha256=TopicPdfPolicy.Digest(x.Bytes),
                    ExactParent=true,OwnedByMe=true,OwnerOnly=true,NonShared=true,NotTrashed=true,WritersCannotShare=true};
                Damage?.Invoke(p);return Task.FromResult(p);
            }
        }

        private sealed class Fixture
        {
            internal string Cs;
            internal int School,OtherSchool,Subject,Secondary,Teacher,Assigned,OtherTeacher,Admin,Inactive,NoSchool,Class,Assignment,Fallback;
            internal int CreateTopic(int? subject=null)
            {
                using(var db=Context(Cs))
                {
                    var t=new PracticeTopic{Title="QA old title ",InstructionsHtml="<p>old HTML </p>",InstructionFileId="synthetic-old-pdf",
                        InstructionFileName="old.pdf ",TemplateFileId="synthetic-legacy-template",UploadedTemplateName="legacy.docx ",
                        SchoolId=School,SubjectId=subject??Subject,Grade=GradeLevel.Grade6,AppType=WorkspaceAppType.GoogleDocs,
                        CreatedByUserId=Teacher,CreatedAt=new DateTime(2026,12,25,18,30,0),DefaultDurationMinutes=45,IsPublished=true};
                    db.PracticeTopics.Add(t);db.SaveChanges();return t.Id;
                }
            }
        }
        private static Fixture Seed(string cs)
        {
            using(var db=Context(cs))
            {
                var f=new Fixture{Cs=cs};
                var school=new School{SchoolCode="PDF-SYNTHETIC-1",SchoolName="Synthetic PDF QA school"};
                var other=new School{SchoolCode="PDF-SYNTHETIC-2",SchoolName="Synthetic PDF QA other school"};
                var primary=new Subject{SubjectCode="PDF-P1",SubjectName="PDF primary"};
                var secondary=new Subject{SubjectCode="PDF-P2",SubjectName="PDF secondary"};
                db.Schools.AddRange(new[]{school,other});db.Subjects.AddRange(new[]{primary,secondary});db.SaveChanges();
                f.School=school.Id;f.OtherSchool=other.Id;f.Subject=primary.Id;f.Secondary=secondary.Id;
                AppUser User(string label,UserRole role,int? schoolId,int? subjectId,bool active=true)=>
                    new AppUser{Username="qa_pdf_"+label,Email=label+"@example.invalid",FullName="Synthetic "+label,Role=role,SchoolId=schoolId,SubjectId=subjectId,IsActive=active};
                var teacher=User("teacher",UserRole.Teacher,school.Id,primary.Id);
                var assigned=User("assigned",UserRole.Teacher,school.Id,secondary.Id);
                var otherTeacher=User("other",UserRole.Teacher,other.Id,primary.Id);
                var admin=User("admin",UserRole.Admin,school.Id,primary.Id);
                var inactive=User("inactive",UserRole.Teacher,school.Id,primary.Id,false);
                var noSchool=User("noschool",UserRole.Teacher,null,primary.Id);
                var fallback=User("fallback",UserRole.Teacher,school.Id,null);
                db.Users.AddRange(new[]{teacher,assigned,otherTeacher,admin,inactive,noSchool,fallback});db.SaveChanges();
                f.Teacher=teacher.Id;f.Assigned=assigned.Id;f.OtherTeacher=otherTeacher.Id;f.Admin=admin.Id;f.Inactive=inactive.Id;f.NoSchool=noSchool.Id;f.Fallback=fallback.Id;
                var cls=new SchoolClass{SchoolId=school.Id,ClassName="PDF synthetic class",Grade=GradeLevel.Grade6,SchoolYear="2026-2027",IsActive=true};
                db.Classes.Add(cls);db.SaveChanges();f.Class=cls.Id;
                var assignment=new TeacherClassAssignment{TeacherId=assigned.Id,ClassId=cls.Id,SubjectId=primary.Id,SchoolYear="2026-2027",IsActive=true};
                db.TeacherClassAssignments.Add(assignment);db.SaveChanges();f.Assignment=assignment.Id;
                return f;
            }
        }
        private static PracticeTopicUpsertViewModel Model(TopicPdfSnapshot p,string title="  new PDF topic  ")=>new PracticeTopicUpsertViewModel{
            Id=p.TopicId,SchoolId=p.SchoolId,SubjectId=p.SubjectId,AppType=(WorkspaceAppType)p.AppType,Title=title,
            Grade=GradeLevel.Grade7,DefaultDurationMinutes=55,InstructionsHtml="<p>new HTML</p><script>alert(1)</script>"};
        private static PreparedTopicPdf Prepare(TopicPdfSnapshot p,string title="  new PDF topic  ",string binary="synthetic")
        {
            using(var input=new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n"+binary+"\n%%EOF")))return TopicPdfPolicy.Prepare(p,Model(p,title),"new.pdf",input);
        }
        private static Guid Admit(PracticeTopicPdfIntent svc,int actor,PreparedTopicPdf p)
        {
            Guid nonce=Guid.NewGuid();Assert.That(svc.Admit(actor,nonce,p).State,Is.EqualTo(TopicPdfState.Pending));return nonce;
        }
        private static void BeforePointer(string cs,int topic,byte[] version)
        {
            Assert.That(Pointer(cs,topic),Is.EqualTo(OldFile(topic)));
            Assert.That(Version(cs,topic),Is.EqualTo(version));
        }
        private static void AssertHold(string cs,int topic,Guid nonce,byte[] version,bool unverified=true)
        {
            Assert.That(State(cs,nonce),Is.EqualTo(2));Assert.That(Sticky(cs,nonce),Is.True);
            Assert.That(Started(cs,nonce),Is.EqualTo(1));
            Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r AND Payload IS NOT NULL AND CompletedAtUtc IS NULL AND LeaseToken IS NULL",P("@r",nonce)),Is.EqualTo(1));
            if(unverified)Assert.That(Unverified(cs,nonce),Is.True);
            BeforePointer(cs,topic,version);
        }

        private static async Task AssertReadOnlyFolderLookup(string cs)
        {
            var lookup=new SqlTopicPdfFolderLookup(cs);
            void Map(string key,string id)=>Exec(cs,"INSERT dbo.PracticeDriveFolders(FolderKey,FolderId,CreatedAt) VALUES(@k,@id,GETDATE())",P("@k",key),P("@id",id));
            Assert.That(await lookup.FindExactAsync(100001),Is.Null);
            Map("s100001","synthetic-school-1");Assert.That(await lookup.FindExactAsync(100001),Is.Null);
            Map("s100001/template","synthetic-template-1");
            var exact=await lookup.FindExactAsync(100001);
            Assert.That(exact.SchoolFolder,Is.EqualTo("synthetic-school-1"));Assert.That(exact.TemplateFolder,Is.EqualTo("synthetic-template-1"));
            Map("synthetic-other-key","SYNTHETIC-TEMPLATE-1 "); // case/trailing reverse alias is ambiguous
            Assert.That(await lookup.FindExactAsync(100001),Is.Null);
            Map("s100002","synthetic-school-2");Map("s100002/template","synthetic-school-2");
            Assert.That(await lookup.FindExactAsync(100002),Is.Null);
            Map("S100003","synthetic-school-3");Map("s100003/template","synthetic-template-3");
            Assert.That(await lookup.FindExactAsync(100003),Is.Null);
            Map("s100004","root");Map("s100004/template","synthetic-template-4");
            Assert.That(await lookup.FindExactAsync(100004),Is.Null);
            Map("s100005","synthetic-school-5");Map("s100005/template ","synthetic-template-5");
            Assert.That(await lookup.FindExactAsync(100005),Is.Null);
            Map("s100006","synthetic-school-6");Map("s100006/template","synthetic-template-6");
            Assert.That((await lookup.FindExactAsync(100006)).SchoolId,Is.EqualTo(100006));
            TestContext.WriteLine("Private PDF folder lookup exact stable keys, missing/root/case/trailing and reverse alias refused; read-only SQL, synthetic catalog only.");
        }

        [Test]
        public async Task DormantTopicPdfPrimitiveExactPrivateSqlFakeRemoteAndCleanup()
        {
            var configured=Environment.GetEnvironmentVariable("ITEXAM_MIGRATION_TEST_SQL");
            if(string.IsNullOrWhiteSpace(configured))Assert.Ignore("Requires exact private LocalDB migration environment.");
            var source=new SqlConnectionStringBuilder(configured);
            Assert.That(source.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(source.IntegratedSecurity,Is.True);Assert.That(source.InitialCatalog,Does.StartWith("ITExam_Migration_"));
            Assert.That(source.AttachDBFilename,Is.Empty);Assert.That(source.FailoverPartner,Is.Empty);
            var name="ITExam_Migration_PdfPrimitive_"+Guid.NewGuid().ToString("N");
            string master=new SqlConnectionStringBuilder(configured){InitialCatalog="master",Pooling=false}.ConnectionString;
            string cs=new SqlConnectionStringBuilder(configured){InitialCatalog=name,Pooling=false}.ConnectionString;
            Assert.That(Scalar<int>(master,"SELECT CONVERT(int,SERVERPROPERTY('IsLocalDB'))"),Is.EqualTo(1));
            Assert.That(Scalar<int>(master,"SELECT COUNT(*) FROM sys.databases WHERE name=@n",P("@n",name)),Is.Zero);
            bool owned=false;
            try
            {
                CatalogExec(master,"CREATE DATABASE ["+name+"]");owned=true;
                new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(cs,"System.Data.SqlClient")}).Update(Latest);
                Assert.That(Scalar<string>(cs,"SELECT DB_NAME()"),Is.EqualTo(name));
                Exec(cs,"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL=130");
                Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.__MigrationHistory"),Is.EqualTo(51));
                Assert.That(Scalar<string>(cs,"SELECT MAX(MigrationId) FROM dbo.__MigrationHistory"),Is.EqualTo(Latest));
                Exec(cs,AddPracticeTopicPdfIntents.RollbackGuardSql);
                await AssertReadOnlyFolderLookup(cs);
                var f=Seed(cs);
                int topic=f.CreateTopic();
                var fake=new Fake();var svc=new PracticeTopicPdfIntent(cs,fake);
                var snapshot=svc.Capture(f.Teacher,topic);Assert.That(snapshot,Is.Not.Null);
                Assert.That(svc.Capture(f.Assigned,topic),Is.Not.Null);
                foreach(var actor in new[]{f.Admin,f.OtherTeacher,f.Inactive,f.NoSchool,f.Fallback})
                    Assert.That(svc.Capture(actor,topic),Is.Null,"Exact resolved teacher subject/school only.");
                int fallbackTopic=f.CreateTopic(1);Assert.That(svc.Capture(f.Fallback,fallbackTopic),Is.Not.Null);
                Exec(cs,"UPDATE dbo.Classes SET IsActive=0 WHERE Id=@id",P("@id",f.Class));Assert.That(svc.Capture(f.Assigned,topic),Is.Null);
                Exec(cs,"UPDATE dbo.Classes SET IsActive=1 WHERE Id=@id",P("@id",f.Class));
                var p=Prepare(snapshot);
                Assert.That(p.Title,Is.EqualTo("new PDF topic"));Assert.That(p.Html,Does.Not.Contain("script"));
                Assert.That(p.PdfName,Is.EqualTo("new.pdf"));
                var bytes=p.Bytes;bytes[0]=0;Assert.That(p.Bytes[0],Is.EqualTo((byte)'%'));
                var copy=p.Prior;copy.Title="tampered";Assert.That(p.Prior.Title,Is.EqualTo(snapshot.Title));
                using(var bad=new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4 fake")))
                    Assert.Throws<InvalidDataException>(()=>TopicPdfPolicy.Prepare(snapshot,Model(snapshot),"bad.pdf",bad));
                using(var bad=new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF")))
                    Assert.Throws<InvalidDataException>(()=>TopicPdfPolicy.Prepare(snapshot,Model(snapshot),"bad.docx",bad));
                var changedModel=Model(snapshot);changedModel.RemoveTemplate=true;
                using(var bad=new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF")))
                    Assert.Throws<InvalidDataException>(()=>TopicPdfPolicy.Prepare(snapshot,changedModel,"bad.pdf",bad));
                Assert.That(svc.Admit(f.Teacher,Guid.NewGuid(),p).State,Is.EqualTo(TopicPdfState.Denied),"Trusted dormant table refuses invocation.");
                Assert.That(fake.FolderCalls+fake.CreateCalls+fake.ReadCalls,Is.Zero);
                Exec(cs,AddPracticeTopicPdfIntents.RollbackGuardSql);
                // Exactly this uniquely owned test catalog; no marker, no host, no real provider.
                Exec(cs,@"ALTER TABLE dbo.PracticeTopicPdfIntents DROP CONSTRAINT CK_TopicPdf_Dormant;
ALTER TABLE dbo.PracticeTopicPdfBudget DROP CONSTRAINT CK_TopicPdfBudget_Dormant;");
                var wrong=snapshot.Copy();wrong.InstructionName=wrong.InstructionName.TrimEnd();
                Assert.That(svc.Admit(f.Teacher,Guid.NewGuid(),Prepare(wrong)).State,Is.EqualTo(TopicPdfState.Denied),"Same rowversion but prior trailing byte mismatch refuses.");
                wrong=snapshot.Copy();wrong.InstructionId=wrong.InstructionId.ToUpperInvariant();
                Assert.That(svc.Admit(f.Teacher,Guid.NewGuid(),Prepare(wrong)).State,Is.EqualTo(TopicPdfState.Denied),"Same rowversion but prior case mismatch refuses.");
                var nonce=Admit(svc,f.Teacher,p);
                Assert.That(svc.Admit(f.Teacher,nonce,p).State,Is.EqualTo(TopicPdfState.Pending));
                Assert.That(svc.Admit(f.Teacher,nonce,Prepare(snapshot,binary:"different")).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(svc.Admit(f.Teacher,nonce,Prepare(snapshot,"different title")).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(svc.Admit(f.Assigned,nonce,p).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(svc.Admit(f.Teacher,Guid.NewGuid(),p).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(svc.Receipt(f.OtherTeacher,topic,nonce).State,Is.EqualTo(TopicPdfState.Denied));
                var enter=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var release=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.AtDispatch=x=>{
                    Assert.That(Started(cs,x.RequestId),Is.EqualTo(1));
                    Assert.That(Scalar<string>(cs,"SELECT AllocatedFileId FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r",P("@r",x.RequestId)),Is.EqualTo(x.Id));
                    Assert.That(Pointer(cs,x.TopicId),Is.EqualTo("synthetic-old-pdf"));
                };
                fake.DuringCreate=()=>{enter.TrySetResult(true);return release.Task;};
                var processing=svc.ProcessExactAsync(f.Teacher,topic,nonce);
                Assert.That(await Task.WhenAny(enter.Task,Task.Delay(10000)),Is.SameAs(enter.Task));
                try
                {
                    BeforePointer(cs,topic,snapshot.Version);
                    int unrelated=f.CreateTopic();
                    Assert.That(Exec(cs,"UPDATE dbo.PracticeTopics SET Title=N'independent write' WHERE Id=@id",P("@id",unrelated)),Is.EqualTo(1));
                    Assert.That(svc.Receipt(f.Teacher,topic,nonce).State,Is.EqualTo(TopicPdfState.Pending));
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Pending));
                    await Task.Delay(5000);
                }
                finally{release.TrySetResult(true);}
                var applied=await processing;
                Assert.That(applied.State,Is.EqualTo(TopicPdfState.Applied));
                Assert.That(fake.CreateCalls,Is.EqualTo(1));Assert.That(fake.Stored.Count,Is.EqualTo(1));
                var current=svc.Capture(f.Teacher,topic);
                Assert.That(current.Title,Is.EqualTo(p.Title));Assert.That(current.Html,Is.EqualTo(p.Html));
                Assert.That(current.Grade,Is.EqualTo(p.Grade));Assert.That(current.Duration,Is.EqualTo(p.Duration));
                Assert.That(current.TemplateId,Is.EqualTo(snapshot.TemplateId));Assert.That(current.TemplateName,Is.EqualTo(snapshot.TemplateName));
                Assert.That(current.CreatedAt,Is.EqualTo(snapshot.CreatedAt));Assert.That(current.CreatedBy,Is.EqualTo(snapshot.CreatedBy));
                Assert.That(current.Published,Is.EqualTo(snapshot.Published));Assert.That(current.AppType,Is.EqualTo(snapshot.AppType));
                Assert.That(current.SubjectId,Is.EqualTo(snapshot.SubjectId));Assert.That(current.SchoolId,Is.EqualTo(snapshot.SchoolId));
                Assert.That(current.InstructionId,Is.EqualTo(fake.Stored.Keys.Single()));Assert.That(current.InstructionName,Is.EqualTo("new.pdf"));
                Assert.That(applied.AppliedVersion,Is.EqualTo(current.Version));Assert.That(current.Version,Is.Not.EqualTo(snapshot.Version));
                Assert.That(svc.Admit(f.Teacher,nonce,p).State,Is.EqualTo(TopicPdfState.Applied));
                Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r AND Payload IS NULL AND VerifiedFileId=AllocatedFileId AND AppliedAtUtc=CompletedAtUtc",P("@r",nonce)),Is.EqualTo(1));
                Exec(cs,"UPDATE dbo.PracticeTopics SET Title=N'later current title' WHERE Id=@id",P("@id",topic));
                Assert.That(svc.Admit(f.Teacher,nonce,p).AppliedVersion,Is.EqualTo(applied.AppliedVersion));
                Assert.That(svc.Capture(f.Teacher,topic).Title,Is.EqualTo("later current title"));
                Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Applied));Assert.That(fake.CreateCalls,Is.EqualTo(1));

                // Slow create must not hold a SQL lock even on the same topic. A
                // newer independently committed value wins; remote object retained.
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                enter=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.DuringCreate=()=>{enter.TrySetResult(true);return release.Task;};
                processing=svc.ProcessExactAsync(f.Teacher,topic,nonce);
                Assert.That(await Task.WhenAny(enter.Task,Task.Delay(10000)),Is.SameAs(enter.Task));
                try
                {
                    Assert.That(Exec(cs,"UPDATE dbo.PracticeTopics SET Title=N'newer independent topic title' WHERE Id=@id",P("@id",topic)),Is.EqualTo(1));
                    Assert.That(Pointer(cs,topic),Is.EqualTo(OldFile(topic)));
                    await Task.Delay(5000);
                }
                finally{release.TrySetResult(true);}
                Assert.That((await processing).State,Is.EqualTo(TopicPdfState.Hold));Assert.That(fake.Stored.Count,Is.EqualTo(1));
                Assert.That(svc.Capture(f.Teacher,topic).Title,Is.EqualTo("newer independent topic title"));
                Assert.That(Pointer(cs,topic),Is.EqualTo(OldFile(topic)));Assert.That(Sticky(cs,nonce),Is.True);
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));Assert.That(fake.CreateCalls,Is.EqualTo(1));
                TestContext.WriteLine("Private PDF primitive remote 5s: independent unrelated and same-topic SQL writes; old pointer visible; stale CAS held, no deletion.");

                // Lost create reply: positive exact readback can recover only through
                // explicit two-read reconciliation, never normal claim/duplicate create.
                topic=f.CreateTopic();fake=new Fake{AfterCreate=new IOException("synthetic lost reply")};svc=new PracticeTopicPdfIntent(cs,fake);
                snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                AssertHold(cs,topic,nonce,snapshot.Version);Assert.That(fake.CreateCalls,Is.EqualTo(1));
                Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                Assert.That(fake.ReadCalls,Is.Zero);fake.HideRead=true;
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                Assert.That(fake.ReadCalls,Is.EqualTo(1));fake.HideRead=false;
                fake.Damage=x=>{if(fake.ReadCalls==3)x.OwnerOnly=false;};
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold),"First affirmative proof cannot substitute second.");
                Assert.That(fake.ReadCalls,Is.EqualTo(3));AssertHold(cs,topic,nonce,snapshot.Version);
                fake.Damage=null;
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Applied));
                Assert.That(fake.ReadCalls,Is.EqualTo(5));Assert.That(fake.CreateCalls,Is.EqualTo(1));Assert.That(Sticky(cs,nonce),Is.True);

                // Post-start quota/forbidden/transport conflict without positive proof.
                foreach(string failure in new[]{"403","429","409","500","timeout"})
                {
                    topic=f.CreateTopic();fake=new Fake{BeforeEffect=new HttpRequestException("synthetic "+failure)};
                    svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                    AssertHold(cs,topic,nonce,snapshot.Version);
                    Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                    Assert.That(fake.CreateCalls,Is.EqualTo(1));Assert.That(fake.Stored,Is.Empty);
                }
                var faults=new Dictionary<string,Action<TopicPdfFileProof>>{
                    {"request",x=>x.RequestId=Guid.NewGuid()},{"school",x=>x.SchoolId++},{"topic",x=>x.TopicId++},
                    {"role",x=>x.MarkerRole="other"},{"mime",x=>x.MimeType="image/png"},{"id",x=>x.Id="unrelated-id"},
                    {"folder",x=>x.FolderId="wrong-folder"},{"parent",x=>x.ExactParent=false},{"length",x=>x.Length++},
                    {"hash",x=>x.Sha256[0]^=1},{"inherited",x=>x.OwnerOnly=false},{"owner",x=>x.OwnedByMe=false},
                    {"shared",x=>x.NonShared=false},{"trashed",x=>x.NotTrashed=false},{"share",x=>x.WritersCannotShare=false}};
                foreach(var fault in faults)
                {
                    topic=f.CreateTopic();fake=new Fake{Damage=fault.Value};svc=new PracticeTopicPdfIntent(cs,fake);
                    snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold),fault.Key);
                    AssertHold(cs,topic,nonce,snapshot.Version);Assert.That(fake.Stored.Count,Is.EqualTo(1));Assert.That(fake.CreateCalls,Is.EqualTo(1));
                }
                TestContext.WriteLine("Private PDF primitive fault matrix: 403/429/409/500/timeout/lost/negative lookup and request/scope/role/MIME/ID/parent/size/hash/effective ACL mismatch HOLD; positive two-read exact reconciliation only.");

                foreach(var pre in new[]{new Fake{MissingFolder=true},new Fake{InvalidFolder=true},new Fake{InvalidId=true}})
                {
                    topic=f.CreateTopic();svc=new PracticeTopicPdfIntent(cs,pre);snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.NoEffect));
                    Assert.That(pre.CreateCalls,Is.Zero);Assert.That(Started(cs,nonce),Is.Zero);BeforePointer(cs,topic,snapshot.Version);
                    Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WHERE RequestId=@r AND AllocatedFileId IS NULL AND Payload IS NULL AND State=3",P("@r",nonce)),Is.EqualTo(1));
                }
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Teacher,topic);p=Prepare(snapshot);
                Exec(cs,"UPDATE dbo.PracticeTopics SET Title=Title WHERE Id=@id",P("@id",topic));
                Assert.That(svc.Admit(f.Teacher,Guid.NewGuid(),p).State,Is.EqualTo(TopicPdfState.Denied));Assert.That(fake.CreateCalls,Is.Zero);
                snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                Exec(cs,"UPDATE dbo.PracticeTopics SET Title=N'newer before dispatch' WHERE Id=@id",P("@id",topic));
                Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.NoEffect));Assert.That(fake.CreateCalls,Is.Zero);

                // Scope lost during a read-only folder lookup, before allocation/dispatch.
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Assigned,topic);nonce=Admit(svc,f.Assigned,Prepare(snapshot));
                fake.DuringFolder=()=>Exec(cs,"UPDATE dbo.TeacherClassAssignments SET IsActive=0 WHERE Id=@id",P("@id",f.Assignment));
                Assert.That((await svc.ProcessExactAsync(f.Assigned,topic,nonce)).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(fake.AllocateCalls+fake.CreateCalls,Is.Zero);
                Assert.That(State(cs,nonce),Is.EqualTo(3));BeforePointer(cs,topic,snapshot.Version);
                Exec(cs,"UPDATE dbo.TeacherClassAssignments SET IsActive=1 WHERE Id=@id",P("@id",f.Assignment));
                // Stale lease during in-flight remote effect; second claimant stops
                // the journal, late old claimant cannot apply or recreate.
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                enter=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);release=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                fake.DuringCreate=()=>{enter.TrySetResult(true);return release.Task;};processing=svc.ProcessExactAsync(f.Teacher,topic,nonce);
                Assert.That(await Task.WhenAny(enter.Task,Task.Delay(10000)),Is.SameAs(enter.Task));
                try
                {
                    Exec(cs,"UPDATE dbo.PracticeTopicPdfIntents SET LeaseUntilUtc=CreatedAtUtc WHERE RequestId=@r",P("@r",nonce));
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                }
                finally{release.TrySetResult(true);}
                Assert.That((await processing).State,Is.EqualTo(TopicPdfState.Hold));AssertHold(cs,topic,nonce,snapshot.Version);
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Applied));Assert.That(fake.CreateCalls,Is.EqualTo(1));

                // Active assignment revocation between durable dispatch and proof.
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Assigned,topic);nonce=Admit(svc,f.Assigned,Prepare(snapshot));
                fake.DuringCreate=()=>{Exec(cs,"UPDATE dbo.TeacherClassAssignments SET IsActive=0 WHERE Id=@id",P("@id",f.Assignment));return Task.CompletedTask;};
                Assert.That((await svc.ProcessExactAsync(f.Assigned,topic,nonce)).State,Is.EqualTo(TopicPdfState.Denied));
                Assert.That(svc.Receipt(f.Assigned,topic,nonce).State,Is.EqualTo(TopicPdfState.Denied));
                AssertHold(cs,topic,nonce,snapshot.Version);
                Exec(cs,"UPDATE dbo.TeacherClassAssignments SET IsActive=1 WHERE Id=@id",P("@id",f.Assignment));
                Assert.That((await svc.ReconcileExactAsync(f.Assigned,topic,nonce)).State,Is.EqualTo(TopicPdfState.Applied));
                Assert.That(fake.CreateCalls,Is.EqualTo(1));

                // Inject failure after exact topic UPDATE, before receipt commit.
                topic=f.CreateTopic();fake=new Fake();svc=new PracticeTopicPdfIntent(cs,fake);snapshot=svc.Capture(f.Teacher,topic);nonce=Admit(svc,f.Teacher,Prepare(snapshot));
                Exec(cs,@"CREATE TRIGGER dbo.TR_QA_PdfReceiptFailure ON dbo.PracticeTopicPdfIntents AFTER UPDATE AS
BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted WHERE State=1) THROW 51097,'Synthetic receipt failure',1; END");
                try
                {
                    Assert.That((await svc.ProcessExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Hold));
                    AssertHold(cs,topic,nonce,snapshot.Version,false);
                    Assert.That(Unverified(cs,nonce),Is.False,"Verified readback was committed independently before rollback.");
                }
                finally{Exec(cs,"DROP TRIGGER dbo.TR_QA_PdfReceiptFailure");}
                Assert.That((await svc.ReconcileExactAsync(f.Teacher,topic,nonce)).State,Is.EqualTo(TopicPdfState.Applied));Assert.That(fake.CreateCalls,Is.EqualTo(1));
                Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM dbo.PracticeTopicPdfIntents WHERE State=4"),Is.Zero,"No fabricated orphan or cleanup.");
                Assert.That(Scalar<long>(cs,@"SELECT [RowCount]-(SELECT COUNT_BIG(*) FROM dbo.PracticeTopicPdfIntents) FROM dbo.PracticeTopicPdfBudget"),Is.Zero);
                Assert.That(Scalar<long>(cs,@"SELECT StoredBytes-(SELECT SUM(StoredBytes) FROM dbo.PracticeTopicPdfIntents) FROM dbo.PracticeTopicPdfBudget"),Is.Zero);
                Assert.That(Scalar<int>(cs,"SELECT COUNT(*) FROM sys.extended_properties WHERE name=N'ITExam.PracticeTopicPdfActivation'"),Is.Zero);
                TestContext.WriteLine("Private PDF primitive: exact scope/nonce/revision, sticky late lease and revoked assignment, injected atomic pointer/receipt rollback and exact positive replay; no terminal orphan, marker, actual Drive or deletion.");
            }
            finally
            {
                if(owned)
                {
                    // Exact disposable catalog only; no deletion of intent rows,
                    // no cleanup API or real source data. Failure to drop fails CI.
                    CatalogExec(master,"ALTER DATABASE ["+name+"] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ["+name+"];");
                    Assert.That(Scalar<int>(master,"SELECT COUNT(*) FROM sys.databases WHERE name=@n",P("@n",name)),Is.Zero);
                }
            }
            TestContext.WriteLine("Private PDF primitive exact owned disposable catalog dropped; no activation marker or real provider.");
        }
    }
}
