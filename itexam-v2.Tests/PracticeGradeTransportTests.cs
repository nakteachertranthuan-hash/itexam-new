using System;
using System.Linq;
using System.Configuration;
using System.Reflection;
using System.Web;
using System.Web.Mvc;
using System.Web.Security;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeGradeTransportTests
    {
        private static UserSessionModel Actor(int id=41,int school=5,int? cls=9)=>new UserSessionModel
        { UserId=id,Role=UserRole.Teacher,SchoolId=school,ClassId=cls };

        private static PracticeGradeTicket Ticket()
        {
            var utc=DateTime.UtcNow;
            return new PracticeGradeTicket{Nonce=Guid.NewGuid(),IssuedAtUtc=utc,ExpiresAtUtc=utc.AddMinutes(30),Admission=true,
                Context=new PracticeGradeContext(new PracticeGradeSnapshot(new PracticeClosureSnapshot{
                    PracticeId=71,StudentId=51,SchoolId=5,TopicId=6,SubjectId=7,ClassId=9,AppType=1,StorageVersion=2,
                    OpenGeneration=Guid.NewGuid(),CloudFileId="synthetic-file-not-public",PermissionId="u:link:synthetic",
                    ExpectedEditExpiresAt=new DateTime(2026,12,20,8,0,0),ExpectedClosedAt=new DateTime(2026,12,20,9,0,0),
                    ExpectedGradedAt=new DateTime(2026,12,20,10,0,0),ExpectedStatus=(int)PracticeStatus.Graded,
                    ExpectedAccessMode=(int)WorkspaceAccessMode.AnyoneViewOnly},9007199254740993L,7.25m,
                    "synthetic prior feedback – không công khai  ",41),41,5,9)};
        }

        [TestCase(1,null,1)]
        [TestCase(2,"false",1)]
        [TestCase(2,null,1)]
        [TestCase(1,"true",0)]
        [TestCase(2,"true",0)]
        [TestCase(3,null,2)]
        [TestCase(3,"false",2)]
        [TestCase(3,"true",3)]
        [TestCase(0,"false",0)]
        [TestCase(0,"true",0)]
        [TestCase(3,"",0)]
        [TestCase(2,"invalid",0)]
        public void SchemaAndFlagCannotFallBackAfterActivation(int schema,string setting,int expected)
            => Assert.That((int)PracticeGradeActivation.Decide((GradeSchemaMode)schema,setting),Is.EqualTo(expected));

        [Test]
        public void ProtectedTicketPreservesExactSnapshotAndRejectsTamperPurposeActorTargetNonce()
        {
            var original=Ticket();
            string token=PracticeGradeToken.Issue(original);
            Assert.That(token,Is.Not.Null.And.Not.Empty);
            Assert.That(token,Does.Not.Contain(original.Context.Snapshot.Feedback).And.Not.Contain("synthetic-file-not-public"));
            Assert.That(PracticeGradeToken.TryRead(token,Actor(),71,original.Nonce,out var restored),Is.True);
            Assert.That(restored.Context.Snapshot.SameAs(original.Context.Snapshot),Is.True);
            Assert.That(restored.Context.Snapshot.Revision,Is.EqualTo(9007199254740993L));
            Assert.That(restored.ExpiresAtUtc,Is.EqualTo(original.ExpiresAtUtc));Assert.That(restored.Admission,Is.True);
            Assert.That(PracticeGradeToken.TryRead(token,Actor(42),71,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.TryRead(token,Actor(school:6),71,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.TryRead(token,Actor(cls:null),71,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.TryRead(token,Actor(),72,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.TryRead(token,Actor(),71,Guid.NewGuid(),out _),Is.False);
            var student=Actor();student.Role=UserRole.Student;
            Assert.That(PracticeGradeToken.TryRead(token,student,71,original.Nonce,out _),Is.False);
            byte[] encrypted=HttpServerUtility.UrlTokenDecode(token);encrypted[encrypted.Length/2]^=1;
            Assert.That(PracticeGradeToken.TryRead(HttpServerUtility.UrlTokenEncode(encrypted),Actor(),71,original.Nonce,out _),Is.False);
            byte[] clear=MachineKey.Unprotect(HttpServerUtility.UrlTokenDecode(token),"ITExam.WorkspaceGrade.Context.v1");
            string wrongPurpose=HttpServerUtility.UrlTokenEncode(MachineKey.Protect(clear,"ITExam.OtherPurpose"));
            Assert.That(PracticeGradeToken.TryRead(wrongPurpose,Actor(),71,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.TryRead(new string('a',16385),Actor(),71,original.Nonce,out _),Is.False);
            string trailing=HttpServerUtility.UrlTokenEncode(MachineKey.Protect(clear.Concat(new byte[]{0}).ToArray(),"ITExam.WorkspaceGrade.Context.v1"));
            Assert.That(PracticeGradeToken.TryRead(trailing,Actor(),71,original.Nonce,out _),Is.False);
            string truncated=HttpServerUtility.UrlTokenEncode(MachineKey.Protect(clear.Take(5).ToArray(),"ITExam.WorkspaceGrade.Context.v1"));
            Assert.That(PracticeGradeToken.TryRead(truncated,Actor(),71,original.Nonce,out _),Is.False);
            clear[36]=2; // v1 fixed header admission boolean must be canonical 0/1
            string invalidFlag=HttpServerUtility.UrlTokenEncode(MachineKey.Protect(clear,"ITExam.WorkspaceGrade.Context.v1"));
            Assert.That(PracticeGradeToken.TryRead(invalidFlag,Actor(),71,original.Nonce,out _),Is.False);
            Assert.That(PracticeGradeToken.Encode(original,_=>throw new ConfigurationErrorsException("synthetic key config failure")),Is.Null);
            Assert.That(PracticeGradeToken.Decode(token,Actor(),71,original.Nonce,_=>throw new ConfigurationErrorsException("synthetic key config failure"),out var bad),Is.False);
            Assert.That(bad,Is.Null);
            Assert.That(PracticeGradeToken.Encode(original,_=>throw new HttpException("synthetic host key failure")),Is.Null);
            Assert.That(PracticeGradeToken.Decode(token,Actor(),71,original.Nonce,_=>throw new HttpException("synthetic host key failure"),out bad),Is.False);
            Assert.That(bad,Is.Null);
        }

        [Test]
        public void ExpiredAndRecoveryTokensCanReadReceiptButDoNotMintNewAuthority()
        {
            var t=Ticket();t.IssuedAtUtc=t.IssuedAtUtc.AddHours(-1);t.ExpiresAtUtc=t.ExpiresAtUtc.AddHours(-1);
            Assert.That(PracticeGradeToken.TryRead(PracticeGradeToken.Issue(t),Actor(),71,t.Nonce,out var expired),Is.True);
            Assert.That(expired.ExpiresAtUtc,Is.LessThan(DateTime.UtcNow)); // SQL acceptance enforces expiry after lock.
            t.Admission=false;
            Assert.That(PracticeGradeToken.TryRead(PracticeGradeToken.Issue(t),Actor(),71,t.Nonce,out var recovery),Is.True);
            Assert.That(recovery.Admission,Is.False);
            t.ExpiresAtUtc=t.ExpiresAtUtc.AddSeconds(1);
            Assert.That(PracticeGradeToken.Issue(t),Is.Null);
        }

        [TestCase("GradeContext")]
        [TestCase("GradePracticeIntent")]
        [TestCase("GradeReceipt")]
        public void NewReadAndWriteEndpointsRequirePostAntiForgeryFreshAuth(string name)
        {
            var action=typeof(PracticeController).GetMethod(name);
            Assert.That(action.GetCustomAttribute<HttpPostAttribute>(),Is.Not.Null);
            Assert.That(action.GetCustomAttribute<HttpGetAttribute>(),Is.Null);
            Assert.That(action.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(),Is.Not.Null);
            var auth=action.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(auth?.VerifyWithDatabase,Is.True);Assert.That(auth.RequireCompletedProfile,Is.True);
            var roles=(UserRole[])typeof(CustomAuthAttribute).GetField("_allowedRoles",BindingFlags.Instance|BindingFlags.NonPublic).GetValue(auth);
            Assert.That(roles,Is.EqualTo(new[]{UserRole.Teacher}));
        }
    }
}
