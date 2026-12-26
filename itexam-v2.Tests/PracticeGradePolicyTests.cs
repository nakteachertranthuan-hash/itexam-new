// Pure regression tests for dormant Grade primitive policy.
using System;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeGradePolicyTests
    {
        private static StudentPractice Ready()
        {
            return new StudentPractice { Id=18, StudentId=19, TopicId=20, ClassId=21,
                Topic=new PracticeTopic { Id=20, SchoolId=22, SubjectId=23, AppType=WorkspaceAppType.GoogleDocs },
                AppType=WorkspaceAppType.GoogleDocs, StorageVersion=PracticeStorageVersions.V2,
                CloudFileId="synthetic-owned", PermissionId="u:link:known", WorkspaceOpenId=Guid.NewGuid(),
                Status=PracticeStatus.InProgress, AccessMode=WorkspaceAccessMode.AnyoneCanEdit,
                EditExpiresAt=new DateTime(2026,12,28,10,0,0),Score=2m,TeacherFeedback="prior",
                GradedByUserId=24,GradedAt=new DateTime(2026,12,20,8,0,0) };
        }

        [TestCase("8.255","  new grade  ",8.26)]
        [TestCase("8,255","x",8.26)]
        [TestCase("+10","x",10)]
        [TestCase("0","x",0)]
        [TestCase("-0","x",0)]
        [TestCase("1,234","x",1.23)]
        public void NormalizationPreservesLegacyInvariantRoundingAndTrim(string raw,string feedback,double expected)
        {
            Assert.That(PracticeGradePolicy.TryNormalize(raw,feedback,out var value,out var error),Is.True,error);
            Assert.That(value.Score,Is.EqualTo((decimal)expected));
            Assert.That(value.Feedback,Is.EqualTo(feedback.Trim()));
        }

        [TestCase("10.001")]
        [TestCase("-0.001")]
        [TestCase("1e1")]
        [TestCase("1,2.3")]
        [TestCase("NaN")]
        [TestCase("1 2")]
        public void InvalidOrOutOfRangeScoreRejectedBeforeRounding(string raw)
        {
            Assert.That(PracticeGradePolicy.TryNormalize(raw,null,out var value,out var error),Is.False);
            Assert.That(value,Is.Null); Assert.That(error,Is.Not.Null.And.Not.Empty);
        }

        [Test]
        public void NullScoreAndWhitespaceFeedbackAreRealRequestedNullValues()
        {
            Assert.That(PracticeGradePolicy.TryNormalize("  "," \t\n",out var value,out _),Is.True);
            Assert.That(value.Score,Is.Null);Assert.That(value.Feedback,Is.Null);
            Assert.That(value.SameAs(new PracticeGradeValue(null,null)),Is.True);
            Assert.That(value.SameAs(new PracticeGradeValue(0m,null)),Is.False);
            Assert.That(PracticeGradePolicy.TryNormalize(null,new string('x',1000),out _,out _),Is.True);
            Assert.That(PracticeGradePolicy.TryNormalize(null,new string('x',1001),out _,out _),Is.False);
        }

        private static PracticeGradePlan Plan(StudentPractice row,bool authorized=true,bool revision=true,
            bool active=false,bool conflicting=false,bool drawingPending=false,bool unknownWriter=false) =>
            PracticeGradePolicy.Evaluate(row,authorized,revision,active,conflicting,drawingPending,unknownWriter);

        [Test]
        public void NativeReadyAndInProgressNeedRemoteButClosedGradeIsSqlOnly()
        {
            var p=Ready();
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Queue));
            p.AccessMode=WorkspaceAccessMode.AnyoneViewOnly;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Queue),"Legacy in-progress view-only still publishes.");
            p.Status=PracticeStatus.Submitted;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.SqlOnly));
            Assert.That(Plan(p,unknownWriter:true).Decision,Is.EqualTo(PracticeGradeDecision.Queue),"Unknown writer needs containment, never SQL-only ACK.");
        }

        [Test]
        public void DrawingPreparingLegacyAndCorruptFileBranchesStayDistinct()
        {
            var p=Ready();p.AppType=WorkspaceAppType.DrawIO;p.CloudFileId="";p.PermissionId=null;p.StorageVersion=PracticeStorageVersions.V1;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.SqlOnly));
            p.StorageVersion=PracticeStorageVersions.V2;p.DrawingFileId="synthetic-png";
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Queue));
            Assert.That(Plan(p,drawingPending:true).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            Assert.That(Plan(p,unknownWriter:true).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            p=Ready();p.CloudFileId="";p.PermissionId=null;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.SqlOnly));
            Assert.That(Plan(p,unknownWriter:true).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            p.PermissionId="u:link:corrupt";
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            p=Ready();p.AppType=(WorkspaceAppType)999;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            p=Ready();p.PermissionId="legacy";
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            p.AccessMode=WorkspaceAccessMode.AnyoneViewOnly;p.Status=PracticeStatus.Submitted;
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.SqlOnly),"Preserve known existing closed legacy grading semantics, no fabricated verification.");
        }

        [Test]
        public void NoGradeAcceptanceAcrossFenceOrStaleRevisionOrScope()
        {
            var p=Ready();
            Assert.That(Plan(p,authorized:false).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            Assert.That(Plan(p,revision:false).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            Assert.That(Plan(p,active:true).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            Assert.That(Plan(p,conflicting:true).Decision,Is.EqualTo(PracticeGradeDecision.Reject));
            Assert.That(Plan(p).Decision,Is.EqualTo(PracticeGradeDecision.Queue));
            Assert.That(p.Score,Is.EqualTo(2m));Assert.That(p.TeacherFeedback,Is.EqualTo("prior"));
        }

        [Test]
        public void ExactCasIncludesPriorGradeRevisionAndAllClosureScopeFields()
        {
            var p=Ready();var snapshot=PracticeGradeSnapshot.From(p,7);
            Assert.That(snapshot.Matches(p,7),Is.True);
            Assert.That(snapshot.Matches(p,8),Is.False);
            p.Score=3m;Assert.That(snapshot.Matches(p,7),Is.False);p.Score=2m;
            p.TeacherFeedback="new";Assert.That(snapshot.Matches(p,7),Is.False);p.TeacherFeedback="prior";
            p.GradedByUserId=25;Assert.That(snapshot.Matches(p,7),Is.False);p.GradedByUserId=24;
            p.Topic.SubjectId++;Assert.That(snapshot.Matches(p,7),Is.False);p.Topic.SubjectId--;
            p.WorkspaceOpenId=Guid.NewGuid();Assert.That(snapshot.Matches(p,7),Is.False);
        }

        [Test]
        public void VerifiedGradePreservesPriorCloseTimeAndChangesOnlyGradeAfterApply()
        {
            var p=Ready();var prior=new DateTime(2026,12,20,7,0,0);p.ClosedOrSubmittedAt=prior;
            DateTime applied=new DateTime(2026,12,28,11,0,0);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,true,true,false,false),Is.False);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,true,true,true,true),Is.False);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,false,true,false,true),Is.False);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,true,false,false,true),Is.False);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.Queue,true,true,false,true),Is.True);
            PracticeGradePolicy.ApplyVerified(p,new PracticeGradeValue(8.26m,"grade"),25,applied);
            Assert.That(p.ClosedOrSubmittedAt,Is.EqualTo(prior));
            Assert.That(p.Status,Is.EqualTo(PracticeStatus.Graded));Assert.That(p.AccessMode,Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
            Assert.That(p.Score,Is.EqualTo(8.26m));Assert.That(p.TeacherFeedback,Is.EqualTo("grade"));
            Assert.That(p.GradedAt,Is.EqualTo(applied));Assert.That(p.GradedByUserId,Is.EqualTo(25));
            Assert.That(p.EditExpiresAt,Is.Null);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.SqlOnly,true,true,false,false),Is.True);
            Assert.That(PracticeGradePolicy.CanApply(PracticeGradeDecision.SqlOnly,true,true,true,false),Is.False);
        }

        [Test]
        public void RevisionNeverWrapsOrReusesOnApply()
        {
            Assert.That(PracticeGradePolicy.TryNextRevision(0,out long first),Is.True);
            Assert.That(first,Is.EqualTo(1));
            Assert.That(PracticeGradePolicy.TryNextRevision(long.MaxValue,out _),Is.False);
            Assert.That(PracticeGradePolicy.TryNextRevision(-1,out _),Is.False);
        }
    }
}
