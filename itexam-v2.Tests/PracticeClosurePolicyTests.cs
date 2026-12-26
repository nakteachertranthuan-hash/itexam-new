using System;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeClosurePolicyTests
    {
        private static StudentPractice Ready(WorkspaceAppType type = WorkspaceAppType.GoogleDocs)
        {
            return new StudentPractice
            {
                Id = 17, StudentId = 9, ClassId = 23, TopicId = 12,
                Topic = new PracticeTopic { Id = 12, SchoolId = 5, SubjectId = 1, AppType = type },
                AppType = type, StorageVersion = PracticeStorageVersions.V2,
                WorkspaceOpenId = Guid.NewGuid(), CloudFileId = type == WorkspaceAppType.DrawIO ? "" : "synthetic-owned-file",
                DrawingFileId = type == WorkspaceAppType.DrawIO ? "synthetic-owned-image" : null,
                PermissionId = type == WorkspaceAppType.DrawIO ? null : "u:link:known",
                Status = PracticeStatus.InProgress, AccessMode = WorkspaceAccessMode.AnyoneCanEdit,
                EditExpiresAt = new DateTime(2026, 12, 27, 9, 30, 0)
            };
        }

        private static UserSessionModel Student => new UserSessionModel { UserId = 9, SchoolId = 5, ClassId = 23, Role = UserRole.Student };
        private static UserSessionModel Teacher => new UserSessionModel { UserId = 81, SchoolId = 5, Role = UserRole.Teacher };

        private static PracticeClosurePlan Plan(StudentPractice p, bool submit, Guid? token, bool saved = true,
            bool pendingDrawing = false, bool conflictingDrive = false, bool activeClosure = false,
            bool authorized = true, UserSessionModel actor = null) =>
            PracticeClosurePolicy.Evaluate(p, actor ?? Student, submit, token, saved, pendingDrawing, conflictingDrive,
                activeClosure, authorized);

        [TestCase(false)]
        [TestCase(true)]
        public void ReadyNativeClosureRequiresDurableWork(bool submit)
        {
            var p = Ready();
            var plan = Plan(p, submit, p.WorkspaceOpenId);
            Assert.That(plan.Decision, Is.EqualTo(PracticeClosureDecision.Queue));
            Assert.That(plan.Operation, Is.EqualTo(submit ? PracticeClosureOperation.Submit : PracticeClosureOperation.Pause));
            Assert.That(p.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit), "Planning cannot claim remote lock.");
            Assert.That(p.Status, Is.EqualTo(PracticeStatus.InProgress));
        }

        [Test]
        public void StaleOrMissingOpenTokenCannotCloseNewGoogleWorkspace()
        {
            var p = Ready();
            var previous = Guid.NewGuid();
            Assert.That(Plan(p, false, previous).Decision, Is.EqualTo(PracticeClosureDecision.Ignore));
            Assert.That(Plan(p, true, previous).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            Assert.That(Plan(p, false, null).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            Assert.That(Plan(p, true, null).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            // Only authorized staff can target the current generation without a browser token.
            Assert.That(Plan(p, true, null, actor: Teacher).Decision, Is.EqualTo(PracticeClosureDecision.Queue));
            Assert.That(Plan(p, true, null, authorized: false, actor: Teacher).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
        }

        [Test]
        public void LegacyNullGenerationAcceptedOnlyUntilFirstNewOpen()
        {
            var p = Ready();
            p.WorkspaceOpenId = null;
            Assert.That(Plan(p, false, null).Decision, Is.EqualTo(PracticeClosureDecision.Queue));
            p.WorkspaceOpenId = Guid.NewGuid();
            Assert.That(Plan(p, false, null).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
        }

        [Test]
        public void NoNewClosureWhileWriterDrawingOrExistingClosePending()
        {
            var p = Ready();
            Assert.That(Plan(p, true, p.WorkspaceOpenId, conflictingDrive: true).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            Assert.That(Plan(p, true, p.WorkspaceOpenId, activeClosure: true).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            var drawing = Ready(WorkspaceAppType.DrawIO);
            Assert.That(Plan(drawing, true, drawing.WorkspaceOpenId, pendingDrawing: true).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
        }

        [Test]
        public void PreparingAndDrawIoSqlOnlyPathsNeverInventRemoteClosure()
        {
            var preparing = Ready();
            preparing.CloudFileId = "";
            preparing.PermissionId = null;
            Assert.That(Plan(preparing, true, preparing.WorkspaceOpenId).Decision, Is.EqualTo(PracticeClosureDecision.SqlOnly));
            Assert.That(Plan(preparing, true, preparing.WorkspaceOpenId, conflictingDrive: true).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
            var drawing = Ready(WorkspaceAppType.DrawIO);
            Assert.That(Plan(drawing, false, drawing.WorkspaceOpenId).Decision, Is.EqualTo(PracticeClosureDecision.SqlOnly));
            Assert.That(Plan(drawing, true, drawing.WorkspaceOpenId).Decision, Is.EqualTo(PracticeClosureDecision.Queue));
            drawing.DrawingFileId = null;
            drawing.StorageVersion = PracticeStorageVersions.V1;
            Assert.That(Plan(drawing, true, drawing.WorkspaceOpenId).Decision, Is.EqualTo(PracticeClosureDecision.SqlOnly));
            Assert.That(Plan(drawing, true, drawing.WorkspaceOpenId, saved: false).Decision, Is.EqualTo(PracticeClosureDecision.Reject));
        }

        [Test]
        public void ReplayRequiresImmutableSubjectAppAndStorageButOldExactReceiptIsIdempotent()
        {
            var item=Ready();
            var generation=item.WorkspaceOpenId;
            var actor=Student;
            var receipt=new PracticeClosureIntent.Intent
            {
                RequestId=Guid.NewGuid(), PracticeId=item.Id, StudentId=item.StudentId,
                SchoolId=item.Topic.SchoolId.Value, TopicId=item.TopicId.Value, SubjectId=item.Topic.SubjectId,
                ClassId=item.ClassId, AppType=(int)item.AppType, StorageVersion=item.StorageVersion,
                OpenGeneration=generation, CloudFileId=item.CloudFileId, DrawingFileId=item.DrawingFileId,
                PermissionId=item.PermissionId, ActorId=actor.UserId, ActorRole=(int)actor.Role, ActorSchoolId=actor.SchoolId,
                ActorClassId=actor.ClassId, RequestedSubmit=true, Operation=(byte)PracticeClosureOperation.Submit, State=(byte)PracticeClosureState.Applied, CompletedAtUtc=DateTime.UtcNow
            };
            bool Same(Guid? token)=>PracticeClosureIntent.SameRequest(receipt,item,actor,true,token);
            Assert.That(Same(generation),Is.True);
            item.Topic.SubjectId++;
            Assert.That(Same(generation),Is.False);
            item.Topic.SubjectId=receipt.SubjectId;
            item.AppType=WorkspaceAppType.GoogleSheets;
            Assert.That(Same(generation),Is.False);
            item.AppType=(WorkspaceAppType)receipt.AppType;
            item.StorageVersion=PracticeStorageVersions.V1;
            Assert.That(Same(generation),Is.False);
            item.StorageVersion=receipt.StorageVersion;
            item.WorkspaceOpenId=Guid.NewGuid();
            Assert.That(Same(generation),Is.True,"Historical exact receipt can be returned, not applied to the new open.");
            Assert.That(Same(item.WorkspaceOpenId),Is.False);
            receipt.Operation=3;
            Assert.That(Same(generation),Is.False,"Grade receipt is a distinct operation, never a closure ACK.");
        }

        [Test]
        public void ExactSnapshotRejectsScopeGenerationDeadlineAndFileChanges()
        {
            var p = Ready();
            var expected = PracticeClosureSnapshot.From(p);
            Assert.That(expected.Matches(p), Is.True);
            p.WorkspaceOpenId = Guid.NewGuid();
            Assert.That(expected.Matches(p), Is.False);
            p.WorkspaceOpenId = expected.OpenGeneration;
            p.CloudFileId = "synthetic-replaced-file";
            Assert.That(expected.Matches(p), Is.False);
            p.CloudFileId = expected.CloudFileId;
            p.Topic.SchoolId = 6;
            Assert.That(expected.Matches(p), Is.False);
            p.Topic.SchoolId = expected.SchoolId;
            p.EditExpiresAt = expected.ExpectedEditExpiresAt.Value.AddMilliseconds(4);
            Assert.That(expected.Matches(p), Is.False);
            p.EditExpiresAt = expected.ExpectedEditExpiresAt;
            p.Status = PracticeStatus.Graded;
            Assert.That(expected.Matches(p), Is.False);
        }

        [TestCase(false, false, false, 1, false)]
        [TestCase(false, true, false, 2, false)]
        [TestCase(true, false, false, 1, true)]
        [TestCase(true, true, false, 1, false)]
        [TestCase(true, true, false, 2, true)]
        [TestCase(true, false, true, 2, false)]
        [TestCase(true, true, true, 2, false)]
        [TestCase(true, false, true, 1, false)]
        public void VerifiedProofRequiredAndIndeterminatePauseNeverReopens(bool proof, bool uncertain, bool unresolvedWriter,
            int operation, bool applied)
        {
            Assert.That(PracticeClosurePolicy.CanApply(proof, uncertain, unresolvedWriter, (PracticeClosureOperation)operation), Is.EqualTo(applied));
            Assert.That(PracticeClosurePolicy.CanCollect(PracticeClosureState.Applied, uncertain), Is.EqualTo(!uncertain));
            Assert.That(PracticeClosurePolicy.CanCollect(PracticeClosureState.Hold, uncertain), Is.False);
        }

        [Test]
        public void AppliedSubmissionPreservesExistingGradeAndHistoricalClosedTime()
        {
            var p = Ready();
            p.Status = PracticeStatus.Graded;
            p.Score = 7.5m;
            p.TeacherFeedback = "Prior acknowledged feedback";
            p.GradedByUserId = 81;
            p.GradedAt = new DateTime(2026, 12, 27, 9, 25, 0);
            p.ClosedOrSubmittedAt = p.GradedAt.Value.AddMinutes(-1);
            DateTime prior = p.ClosedOrSubmittedAt.Value;
            PracticeClosurePolicy.Apply(p, PracticeClosureOperation.Submit, prior.AddHours(1));
            Assert.That(p.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
            Assert.That(p.Status, Is.EqualTo(PracticeStatus.Graded));
            Assert.That(p.Score, Is.EqualTo(7.5m));
            Assert.That(p.TeacherFeedback, Is.EqualTo("Prior acknowledged feedback"));
            Assert.That(p.GradedByUserId, Is.EqualTo(81));
            Assert.That(p.ClosedOrSubmittedAt, Is.EqualTo(prior));
            Assert.That(p.GradedAt, Is.EqualTo(prior.AddMinutes(1)));
        }

        [Test]
        public void PauseDoesNotSubmitButVerifiedSubmitUsesNewReceiptInstant()
        {
            var p = Ready();
            var closed = new DateTime(2026, 12, 27, 9, 15, 0);
            PracticeClosurePolicy.Apply(p, PracticeClosureOperation.Pause, closed);
            Assert.That(p.Status, Is.EqualTo(PracticeStatus.InProgress));
            Assert.That(p.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
            Assert.That(p.EditExpiresAt, Is.Null);
            Assert.That(p.ClosedOrSubmittedAt, Is.EqualTo(closed));
            PracticeClosurePolicy.Apply(p, PracticeClosureOperation.Submit, closed.AddMinutes(1));
            Assert.That(p.Status, Is.EqualTo(PracticeStatus.Submitted));
            Assert.That(p.ClosedOrSubmittedAt, Is.EqualTo(closed.AddMinutes(1)));
        }
    }
}
