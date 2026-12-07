using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Dashboard;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Dashboard;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeCollectionTests
    {
        [Test]
        public void RosterScopeKeepsTransferredWorkWithItsRecordedClassAndUsesOnlyTheDisplayedSubmission()
        {
            const int originalClassId = 10;
            const int newClassId = 11;
            const int schoolId = 20;
            const int subjectId = 30;
            const int topicId = 40;
            var topic = new PracticeTopic { Id = topicId, SchoolId = schoolId, SubjectId = subjectId };
            var transferred = new AppUser { Id = 1, ClassId = newClassId, SchoolId = schoolId, Role = UserRole.Student, IsActive = true };
            var studentWithLegacyFile = new AppUser { Id = 2, ClassId = newClassId, SchoolId = schoolId, Role = UserRole.Student, IsActive = true };
            var otherSchool = new AppUser { Id = 3, SchoolId = schoolId + 1, Role = UserRole.Student, IsActive = true };
            var notOnRoster = new AppUser { Id = 4, ClassId = 12, SchoolId = schoolId, Role = UserRole.Student, IsActive = true };
            var users = new[] { transferred, studentWithLegacyFile, otherSchool, notOnRoster }.AsQueryable();
            var histories = new[] { transferred, studentWithLegacyFile, otherSchool }
                .Select(s => new StudentClassHistory
                {
                    StudentId = s.Id, ClassId = originalClassId, SchoolId = schoolId, Status = StudentClassHistoryStatus.Transferred
                }).AsQueryable();
            var superseded = RosterPractice(1, transferred, topic, originalClassId);
            var displayed = RosterPractice(2, transferred, topic, originalClassId);
            var legacy = RosterPractice(3, studentWithLegacyFile, topic, null);
            var crossSchool = RosterPractice(4, otherSchool, topic, originalClassId);
            var wrongClass = RosterPractice(5, notOnRoster, topic, originalClassId);
            var newClassPractice = RosterPractice(6, transferred, topic, newClassId);
            newClassPractice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            var supersededInNewClass = RosterPractice(0, transferred, topic, newClassId);
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = schoolId };
            var scoped = AccessScopeService.StudentPracticesForStaff(
                new[] { superseded, displayed, legacy, crossSchool, wrongClass, newClassPractice, supersededInNewClass }.AsQueryable(),
                teacher, new[] { subjectId });

            var original = DashboardService.PracticeRosterSubmissions(scoped, users, histories,
                originalClassId, topicId, schoolId, systemAdmin: false);
            var current = DashboardService.PracticeRosterSubmissions(scoped, users, histories,
                newClassId, topicId, schoolId, systemAdmin: false);

            Assert.That(original.Select(p => p.Id), Is.EquivalentTo(new[] { displayed.Id }));
            Assert.That(current.Select(p => p.Id), Is.EquivalentTo(new[] { legacy.Id, newClassPractice.Id }));
            Assert.That(original.Count(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit), Is.EqualTo(1));
            Assert.That(current.Count(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit), Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task MiddleFailureDoesNotLoseOtherSubmissionsAndRetryConverges(bool saveFails)
        {
            var first = Practice(1);
            var second = Practice(2);
            var third = Practice(3);
            var store = new FakeStore(first, second, third);
            var drive = new FakeDrive();
            if (saveFails)
                store.FailId = 2;
            else
                drive.FailId = 2;

            var result = await Collect(store, drive);
            Assert.That(result.CollectedCount, Is.EqualTo(2));
            Assert.That(result.SkippedCount, Is.Zero);
            Assert.That(result.NeedsRetryCount, Is.EqualTo(1));
            var failure = result.FailedPractices.Single();
            Assert.That(failure.PracticeId, Is.EqualTo(2));
            Assert.That(failure.StudentName, Is.EqualTo(second.Student.FullName));
            Assert.That(failure.SaveFailed, Is.EqualTo(saveFails));
            Assert.That(store.SavedIds, Is.EqualTo(new[] { 1, 3 }));
            Assert.That(store.Rows[2].Status, Is.EqualTo(PracticeStatus.InProgress));
            Assert.That(store.Rows[2].AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit));
            Assert.That(store.Rows[2].ClosedOrSubmittedAt, Is.Null);
            Assert.That(store.Rows[2].EditExpiresAt, Is.EqualTo(second.EditExpiresAt));
            Assert.That(drive.LockedIds.Contains(2), Is.EqualTo(saveFails));
            var firstTime = store.Rows[1].ClosedOrSubmittedAt;
            var thirdTime = store.Rows[3].ClosedOrSubmittedAt;

            store.FailId = null;
            drive.FailId = null;
            var retry = await Collect(store, drive);
            Assert.That(retry.CollectedCount, Is.EqualTo(1));
            Assert.That(retry.SkippedCount, Is.EqualTo(2));
            Assert.That(retry.NeedsRetryCount, Is.Zero);
            Assert.That(store.SavedIds, Is.EqualTo(new[] { 1, 3, 2 }));
            Assert.That(drive.AttemptedIds, Is.EqualTo(new[] { 1, 2, 3, 2 }));
            Assert.That(store.Rows.Values.Select(p => p.Status), Is.All.EqualTo(PracticeStatus.Submitted));
            Assert.That(store.Rows.Values.Select(p => p.AccessMode), Is.All.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
            Assert.That(store.Rows.Values.Select(p => p.EditExpiresAt), Is.All.Null);
            Assert.That(store.Rows.Values.Select(p => p.ClosedOrSubmittedAt), Is.All.Not.Null);
            Assert.That(store.Rows[1].ClosedOrSubmittedAt, Is.EqualTo(firstTime));
            Assert.That(store.Rows[3].ClosedOrSubmittedAt, Is.EqualTo(thirdTime));
        }

        [Test]
        public async Task SkipsClosedLegacyAndUnsavedDrawingsAndPreservesExistingSubmissionStatusAndTime()
        {
            var closed = Practice(1);
            closed.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            closed.Status = PracticeStatus.Submitted;
            closed.ClosedOrSubmittedAt = new DateTime(2025, 3, 1);
            var legacy = Practice(2);
            legacy.PermissionId = "anyone";
            var unsaved = Practice(3, WorkspaceAppType.DrawIO);
            var saved = Practice(4, WorkspaceAppType.DrawIO);
            saved.ClosedOrSubmittedAt = new DateTime(2025, 3, 1);
            var graded = Practice(5);
            graded.Status = PracticeStatus.Graded;
            graded.ClosedOrSubmittedAt = new DateTime(2025, 3, 2);
            var store = new FakeStore(closed, legacy, unsaved, saved, graded);
            var drive = new FakeDrive();

            var result = await Collect(store, drive, 4);

            Assert.That(result.CollectedCount, Is.EqualTo(2));
            Assert.That(result.SkippedCount, Is.EqualTo(3));
            Assert.That(result.NeedsRetryCount, Is.Zero);
            Assert.That(store.SavedIds, Is.EqualTo(new[] { 4, 5 }));
            Assert.That(drive.AttemptedIds, Is.EqualTo(new[] { 5 }));
            Assert.That(store.Rows[1].ClosedOrSubmittedAt, Is.EqualTo(closed.ClosedOrSubmittedAt));
            Assert.That(store.Rows[3].AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit));
            Assert.That(store.Rows[4].Status, Is.EqualTo(PracticeStatus.Submitted));
            Assert.That(store.Rows[4].ClosedOrSubmittedAt, Is.Not.EqualTo(saved.ClosedOrSubmittedAt));
            Assert.That(store.Rows[5].Status, Is.EqualTo(PracticeStatus.Graded));
            Assert.That(store.Rows[5].ClosedOrSubmittedAt, Is.EqualTo(graded.ClosedOrSubmittedAt));
        }

        private static Task<PracticeCollectionResult> Collect(FakeStore store, FakeDrive drive, params int[] savedDrawings)
        {
            var practices = store.Load();
            return DashboardService.CollectPracticesAsync(practices, new HashSet<int>(savedDrawings),
                drive.LockAsync, store.SaveAsync, store.Discard);
        }

        private static StudentPractice Practice(int id, WorkspaceAppType appType = WorkspaceAppType.GoogleDocs)
        {
            return new StudentPractice
            {
                Id = id,
                Student = new AppUser { FullName = "Student " + id },
                AppType = appType,
                PermissionId = appType == WorkspaceAppType.DrawIO ? null : "u:student",
                EditExpiresAt = new DateTime(2025, 5, 30)
            };
        }

        private static StudentPractice RosterPractice(int id, AppUser student, PracticeTopic topic, int? classId)
        {
            var practice = Practice(id);
            practice.Student = student;
            practice.StudentId = student.Id;
            practice.Topic = topic;
            practice.TopicId = topic.Id;
            practice.ClassId = classId;
            return practice;
        }

        private class FakeDrive
        {
            public int? FailId { get; set; }
            public List<int> AttemptedIds { get; } = new List<int>();
            public HashSet<int> LockedIds { get; } = new HashSet<int>();

            public Task LockAsync(StudentPractice practice)
            {
                AttemptedIds.Add(practice.Id);
                if (FailId == practice.Id) throw new InvalidOperationException("Drive unavailable");
                LockedIds.Add(practice.Id);
                return Task.CompletedTask;
            }
        }

        private class FakeStore
        {
            private List<StudentPractice> _tracked;
            public Dictionary<int, StudentPractice> Rows { get; }
            public List<int> SavedIds { get; } = new List<int>();
            public int? FailId { get; set; }

            public FakeStore(params StudentPractice[] practices)
            {
                Rows = practices.ToDictionary(p => p.Id, Copy);
            }

            public List<StudentPractice> Load()
            {
                var practices = Rows.Values.OrderBy(p => p.Id).Select(Copy).ToList();
                _tracked = practices.ToList();
                return practices;
            }

            public Task SaveAsync()
            {
                var changed = _tracked.Single(p => p.AccessMode != Rows[p.Id].AccessMode);
                if (FailId == changed.Id) throw new InvalidOperationException("Write failed");
                Rows[changed.Id] = Copy(changed);
                SavedIds.Add(changed.Id);
                return Task.CompletedTask;
            }

            public void Discard(StudentPractice practice)
            {
                _tracked.Remove(practice);
            }

            private static StudentPractice Copy(StudentPractice practice)
            {
                return new StudentPractice
                {
                    Id = practice.Id,
                    Student = practice.Student,
                    AppType = practice.AppType,
                    PermissionId = practice.PermissionId,
                    AccessMode = practice.AccessMode,
                    Status = practice.Status,
                    ClosedOrSubmittedAt = practice.ClosedOrSubmittedAt,
                    EditExpiresAt = practice.EditExpiresAt
                };
            }
        }
    }
}
