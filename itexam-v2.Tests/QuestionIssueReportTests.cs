using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class QuestionIssueReportTests
    {
        private sealed class FakeAccessScope : IAccessScopeService
        {
            private readonly int _allowedSchoolId;
            private readonly int _allowedSubjectId;

            public FakeAccessScope(int allowedSchoolId, int allowedSubjectId)
            {
                _allowedSchoolId = allowedSchoolId;
                _allowedSubjectId = allowedSubjectId;
            }

            public Task<List<int>> GetAccessibleClassIdsAsync(UserSessionModel currentUser, bool includeInactive = false, int? subjectId = null)
                => Task.FromResult(new List<int>());

            public Task<bool> CanAccessClassAsync(UserSessionModel currentUser, int classId, bool includeInactive = false, int? subjectId = null)
                => Task.FromResult(false);

            public Task<bool> CanAccessStudentAsync(UserSessionModel currentUser, int studentId, bool includeInactive = false, int? subjectId = null)
                => Task.FromResult(false);

            public bool CanAccessTeachingMaterial(UserSessionModel currentUser, int? materialSchoolId, int materialSubjectId)
                => materialSchoolId.HasValue && materialSchoolId.Value == _allowedSchoolId && materialSubjectId == _allowedSubjectId;

            public bool CanModifyTeachingMaterial(UserSessionModel currentUser, int? materialSchoolId, int materialSubjectId)
                => CanAccessTeachingMaterial(currentUser, materialSchoolId, materialSubjectId);

            public bool CanStudentAccessMaterial(UserSessionModel currentUser, int? materialSchoolId, GradeLevel studentGrade, GradeLevel materialGrade)
                => false;

            public int GetEffectiveTeacherSubjectId(UserSessionModel currentUser)
                => _allowedSubjectId;

            public List<int> GetTeachingSubjectIds(UserSessionModel currentUser)
                => new List<int> { _allowedSubjectId };
        }

        private static QuestionIssueReportService CreateServiceWithUninitializedDb()
        {
            var fakeDb = (ItExamDbContext)FormatterServices.GetUninitializedObject(typeof(ItExamDbContext));
            return new QuestionIssueReportService(fakeDb, new FakeAccessScope(1, 10));
        }

        [Test]
        public void CanTeacherManageReport_EnforcesSchoolAndSubjectScope()
        {
            var scope = new FakeAccessScope(allowedSchoolId: 1, allowedSubjectId: 10);

            var teacher = new UserSessionModel { UserId = 2, Role = UserRole.Teacher, SchoolId = 1 };
            var otherSchoolTeacher = new UserSessionModel { UserId = 3, Role = UserRole.Teacher, SchoolId = 2 };
            var schoolAdmin = new UserSessionModel { UserId = 4, Role = UserRole.Admin, SchoolId = 1 };
            var sysAdmin = new UserSessionModel { UserId = 5, Role = UserRole.Admin, SchoolId = null };
            var student = new UserSessionModel { UserId = 6, Role = UserRole.Student, SchoolId = 1 };

            Assert.That(QuestionIssueReportService.CanTeacherManageReport(teacher, 1, 10, scope), Is.True);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(teacher, 1, 99, scope), Is.False);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(otherSchoolTeacher, 1, 10, scope), Is.False);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(schoolAdmin, 1, 99, scope), Is.True);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(schoolAdmin, 2, 10, scope), Is.False);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(sysAdmin, 99, 10, scope), Is.True);
            Assert.That(QuestionIssueReportService.CanTeacherManageReport(student, 1, 10, scope), Is.False);
        }

        [Test]
        public void ApplyStatusTransition_SetsAndClearsResolvedAtUtc()
        {
            var report = new QuestionIssueReport { Id = 1, Status = QuestionIssueStatus.Open };
            var t1 = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
            var t2 = new DateTime(2026, 11, 26, 10, 5, 0, DateTimeKind.Utc);

            QuestionIssueReportService.ApplyStatusTransition(report, QuestionIssueStatus.Resolved, "Đã sửa đáp án B", 42, t1);
            Assert.That(report.Status, Is.EqualTo(QuestionIssueStatus.Resolved));
            Assert.That(report.TeacherNote, Is.EqualTo("Đã sửa đáp án B"));
            Assert.That(report.ResolvedByTeacherId, Is.EqualTo(42));
            Assert.That(report.ResolvedAtUtc, Is.EqualTo(t1));

            // Editing only the note on an already-closed report preserves original resolver and timestamp.
            QuestionIssueReportService.ApplyStatusTransition(report, QuestionIssueStatus.Resolved, "Bổ sung ghi chú", 99, t2);
            Assert.That(report.TeacherNote, Is.EqualTo("Bổ sung ghi chú"));
            Assert.That(report.ResolvedByTeacherId, Is.EqualTo(42));
            Assert.That(report.ResolvedAtUtc, Is.EqualTo(t1));

            QuestionIssueReportService.ApplyStatusTransition(report, QuestionIssueStatus.InReview, "Kiểm tra lại", 42, t2);
            Assert.That(report.Status, Is.EqualTo(QuestionIssueStatus.InReview));
            Assert.That(report.ResolvedAtUtc, Is.Null);
        }

        [Test]
        public void BuildReportListViewModel_PrioritizesLiveExamOpenReportsAndPreservesCounts()
        {
            var reports = new List<QuestionIssueReport>
            {
                new QuestionIssueReport
                {
                    Id = 1, QuestionId = 100, Status = QuestionIssueStatus.Resolved, ReportedDuringExam = false,
                    Description = "Đã sửa", CreatedAtUtc = new DateTime(2026, 11, 26, 9, 0, 0, DateTimeKind.Utc),
                    Question = new Question { Id = 100, ContentHtml = "<p>Câu 100</p>", SubjectId = 10 }
                },
                new QuestionIssueReport
                {
                    Id = 2, QuestionId = 101, Status = QuestionIssueStatus.Open, ReportedDuringExam = false,
                    Description = "Sau khi nộp", CreatedAtUtc = new DateTime(2026, 11, 26, 9, 30, 0, DateTimeKind.Utc),
                    Question = new Question { Id = 101, ContentHtml = "<p>Câu 101</p>", SubjectId = 10 }
                },
                new QuestionIssueReport
                {
                    Id = 3, QuestionId = 102, Status = QuestionIssueStatus.Open, ReportedDuringExam = true,
                    Description = "Ngay lúc đang thi", CreatedAtUtc = new DateTime(2026, 11, 26, 9, 15, 0, DateTimeKind.Utc),
                    Question = new Question { Id = 102, ContentHtml = "<p>Câu 102</p>", SubjectId = 10 }
                }
            };

            var allVm = QuestionIssueReportService.BuildReportListViewModel(reports, statusFilter: null);
            Assert.That(allVm.OpenCount, Is.EqualTo(2));
            Assert.That(allVm.ResolvedCount, Is.EqualTo(1));
            Assert.That(allVm.Items.Select(x => x.Id).ToList(), Is.EqualTo(new[] { 3, 2, 1 }));

            var openOnly = QuestionIssueReportService.BuildReportListViewModel(reports, statusFilter: QuestionIssueStatus.Open);
            Assert.That(openOnly.OpenCount, Is.EqualTo(2));
            Assert.That(openOnly.ResolvedCount, Is.EqualTo(1));
            Assert.That(openOnly.Items.Select(x => x.Id).ToList(), Is.EqualTo(new[] { 3, 2 }));
        }

        [Test]
        public void BuildPlainSnippet_StripsHtmlAndTruncates()
        {
            string snippet = QuestionIssueReportService.BuildPlainSnippet("<p>Câu &amp; <b>nội dung</b>   dài</p>", 15);
            Assert.That(snippet.Contains("<"), Is.False);
            Assert.That(snippet.Length, Is.LessThanOrEqualTo(15));
            Assert.That(snippet.EndsWith("…"), Is.True);
        }

        [Test]
        public async Task SubmitReportAsync_RejectsNonStudentOrShortDescription()
        {
            var svc = CreateServiceWithUninitializedDb();

            var teacherRes = await svc.SubmitReportAsync(
                new SubmitQuestionIssueReportInputModel { AttemptId = 1, QuestionId = 1, Description = "Đáp án bị sai" },
                new UserSessionModel { UserId = 2, Role = UserRole.Teacher, SchoolId = 1 });
            Assert.That(teacherRes.IsSuccess, Is.False);

            var shortRes = await svc.SubmitReportAsync(
                new SubmitQuestionIssueReportInputModel { AttemptId = 1, QuestionId = 1, Description = "abc" },
                new UserSessionModel { UserId = 3, Role = UserRole.Student, SchoolId = 1 });
            Assert.That(shortRes.IsSuccess, Is.False);
        }

        [Test]
        public async Task UpdateReportStatusAsync_RejectsStudentOrInvalidStatus()
        {
            var svc = CreateServiceWithUninitializedDb();

            var studentRes = await svc.UpdateReportStatusAsync(
                new UpdateQuestionIssueStatusInputModel { ReportId = 1, Status = QuestionIssueStatus.Resolved },
                new UserSessionModel { UserId = 3, Role = UserRole.Student, SchoolId = 1 });
            Assert.That(studentRes.IsSuccess, Is.False);

            var badStatusRes = await svc.UpdateReportStatusAsync(
                new UpdateQuestionIssueStatusInputModel { ReportId = 1, Status = (QuestionIssueStatus)999 },
                new UserSessionModel { UserId = 2, Role = UserRole.Teacher, SchoolId = 1 });
            Assert.That(badStatusRes.IsSuccess, Is.False);
        }

        [Test]
        public void ApplyTeacherScopeQuery_FiltersSchoolAndSubjectBeforePagination()
        {
            var scope = new FakeAccessScope(allowedSchoolId: 1, allowedSubjectId: 10);
            var teacher = new UserSessionModel { UserId = 2, Role = UserRole.Teacher, SchoolId = 1 };

            var data = new List<QuestionIssueReport>
            {
                new QuestionIssueReport { Id = 1, SchoolId = 1, Status = QuestionIssueStatus.Open, Question = new Question { SubjectId = 10 } },
                new QuestionIssueReport { Id = 2, SchoolId = 1, Status = QuestionIssueStatus.Resolved, Question = new Question { SubjectId = 99 } },
                new QuestionIssueReport { Id = 3, SchoolId = 2, Status = QuestionIssueStatus.Open, Question = new Question { SubjectId = 10 } }
            }.AsQueryable();

            var scoped = QuestionIssueReportService.ApplyTeacherScopeQuery(data, teacher, scope).ToList();
            Assert.That(scoped.Select(r => r.Id).ToList(), Is.EqualTo(new[] { 1 }));
        }

        [Test]
        public void MapReportItem_DoesNotExposeTransferredStudentNewSchoolClass()
        {
            var reportWithSnapshot = new QuestionIssueReport
            {
                Id = 1,
                SchoolId = 1,
                QuestionId = 10,
                Attempt = new ExamAttempt { SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "10A1" } },
                ReporterStudent = new AppUser { FullName = "HS A", SchoolClass = new SchoolClass { SchoolId = 2, ClassName = "10B9-OtherSchool" } }
            };
            Assert.That(QuestionIssueReportService.MapReportItem(reportWithSnapshot, null).ReporterClassName, Is.EqualTo("10A1"));

            var reportWithoutSnapshot = new QuestionIssueReport
            {
                Id = 2,
                SchoolId = 1,
                QuestionId = 10,
                ReporterStudent = new AppUser { FullName = "HS A", SchoolClass = new SchoolClass { SchoolId = 2, ClassName = "10B9-OtherSchool" } }
            };
            Assert.That(QuestionIssueReportService.MapReportItem(reportWithoutSnapshot, null).ReporterClassName, Is.EqualTo(string.Empty));
        }

        [Test]
        public void IssueInputModels_AllowAngleBracketsInPlainTextFields()
        {
            var descProp = typeof(SubmitQuestionIssueReportInputModel).GetProperty(nameof(SubmitQuestionIssueReportInputModel.Description));
            var noteProp = typeof(UpdateQuestionIssueStatusInputModel).GetProperty(nameof(UpdateQuestionIssueStatusInputModel.TeacherNote));

            Assert.That(descProp?.GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
            Assert.That(noteProp?.GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
        }

        [Test]
        public void Controllers_QuestionIssueActions_HaveExpectedSecurityAttributes()
        {
            MethodInfo reportMethod = typeof(ExamController).GetMethod(nameof(ExamController.ReportQuestionIssue));
            Assert.That(reportMethod, Is.Not.Null);
            Assert.That(reportMethod.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(reportMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(reportMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);

            MethodInfo listMethod = typeof(TeacherExamController).GetMethod(nameof(TeacherExamController.GetQuestionIssueReports));
            Assert.That(listMethod, Is.Not.Null);
            Assert.That(listMethod.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            Assert.That(listMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);

            MethodInfo updateMethod = typeof(TeacherExamController).GetMethod(nameof(TeacherExamController.UpdateQuestionIssueStatus));
            Assert.That(updateMethod, Is.Not.Null);
            Assert.That(updateMethod.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(updateMethod.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            Assert.That(updateMethod.GetCustomAttribute<CustomAuthAttribute>()?.VerifyWithDatabase, Is.True);
        }
    }
}
