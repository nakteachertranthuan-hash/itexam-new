using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Mvc;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Dashboard;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Admin;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Dashboard;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class ActivationReissueTests
    {
        [TestCase(false, new[] { 61 })]
        [TestCase(true, new[] { 61, 62 })]
        public void SecondarySubjectAssignmentsGrantStudentManagement(bool includeArchived, int[] expected)
        {
            var teacher = new UserSessionModel { UserId = 10, Role = UserRole.Teacher, SchoolId = 1, SubjectId = 1 };
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 10, ClassId = 61, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 1 } },
                new TeacherClassAssignment { TeacherId = 10, ClassId = 62, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 1, IsActive = false } },
                new TeacherClassAssignment { TeacherId = 10, ClassId = 63, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 2 } },
                new TeacherClassAssignment { TeacherId = 10, ClassId = 64, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 1 }, IsActive = false },
                new TeacherClassAssignment { TeacherId = 11, ClassId = 65, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 1 } }
            };

            var classIds = AccessScopeService.ClassAssignmentsForTeacher(assignments.AsQueryable(), teacher, includeArchived)
                .Select(a => a.ClassId).ToList();

            Assert.That(classIds, Is.EqualTo(expected));
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 61), teacher, classIds), Is.True);
        }

        [TestCase(false, new[] { 62 })]
        [TestCase(true, new[] { 62, 63 })]
        public void AssessmentClassScopeStillRequiresPrimarySubjectAssignment(bool includeArchived, int[] expected)
        {
            var teacher = new UserSessionModel { UserId = 10, Role = UserRole.Teacher, SchoolId = 1, SubjectId = 1 };
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 10, ClassId = 61, SubjectId = 2, SchoolClass = new SchoolClass { SchoolId = 1 } },
                new TeacherClassAssignment { TeacherId = 10, ClassId = 62, SubjectId = 1, SchoolClass = new SchoolClass { SchoolId = 1 } },
                new TeacherClassAssignment { TeacherId = 10, ClassId = 63, SubjectId = 1, SchoolClass = new SchoolClass { SchoolId = 1, IsActive = false } }
            }.AsQueryable();
            var scope = new AccessScopeService(null);

            Assert.That(scope.CanAccessTeachingMaterial(teacher, 1, 1), Is.True);
            Assert.That(scope.SubjectClassAssignmentsForTeacher(assignments, teacher, includeArchived).Select(a => a.ClassId),
                Is.EqualTo(expected));
        }

        private static AppUser User(UserRole role, int? school = 1, int? cls = 61, bool pending = true, bool active = true)
        {
            return new AppUser
            {
                Id = 5, Role = role, SchoolId = school, ClassId = cls, IsActive = active, PasswordHash = "x",
                ActivationCodeHash = pending ? AccountActivation.HashCode("ABCDE-FGHJK") : null
            };
        }

        [Test]
        public void OnlyPendingActiveStudentsAndTeachersCanBeReissued()
        {
            Assert.That(AccountActivation.CanReissue(User(UserRole.Student)), Is.True);
            Assert.That(AccountActivation.CanReissue(User(UserRole.Teacher)), Is.True);
            Assert.That(AccountActivation.CanReissue(User(UserRole.Student, pending: false)), Is.False);
            Assert.That(AccountActivation.CanReissue(User(UserRole.Student, active: false)), Is.False);
            Assert.That(AccountActivation.CanReissue(User(UserRole.Admin)), Is.False);
        }

        [Test]
        public void AdminsReissueOnlyInsideTheirSchool()
        {
            var schoolAdmin = new UserSessionModel { Role = UserRole.Admin, SchoolId = 1 };
            var systemAdmin = new UserSessionModel { Role = UserRole.Admin };

            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: 1), schoolAdmin, null), Is.True);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Teacher, school: 1), schoolAdmin, null), Is.True);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: 2), schoolAdmin, null), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Admin, school: 1), schoolAdmin, null), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: 2), systemAdmin, null), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: 1), systemAdmin, null), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: null), systemAdmin, null), Is.False);
        }

        [Test]
        public void TeachersReissueOnlyForStudentsOfAssignedClasses()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 };
            var assigned = new HashSet<int> { 61 };

            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 61), teacher, assigned), Is.True);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 62), teacher, assigned), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, school: 2, cls: 61), teacher, assigned), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Teacher, cls: 61), teacher, assigned), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 61), teacher, null), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 61),
                new UserSessionModel { Role = UserRole.Teacher }, assigned), Is.False);
            Assert.That(ActivationReissueService.CanManage(User(UserRole.Student, cls: 61),
                new UserSessionModel { Role = UserRole.Student, SchoolId = 1 }, assigned), Is.False);
        }

        [TestCase(typeof(AdminManageController))]
        [TestCase(typeof(TeacherDashboardController))]
        public void ReissuePostsRequireAntiForgery(Type controller)
        {
            var method = controller.GetMethod("ReissueActivationCodes");
            Assert.That(method.GetCustomAttributes(typeof(HttpPostAttribute), true), Is.Not.Empty);
            Assert.That(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), true), Is.Not.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TeacherPasswordResetSetsDefaultAndInvalidatesSessionWithoutChangingActivation(bool pending)
        {
            var student = User(UserRole.Student, pending: pending);
            student.PasswordHash = PasswordHasherHelper.HashPassword("old-password");
            var now = DateTime.UtcNow;
            var timeout = TimeSpan.FromMinutes(20);
            LoginDeviceGuardService.StartSession(student, now);
            var oldStamp = student.SecurityStamp;
            var activationHash = student.ActivationCodeHash;
            Assert.That(LoginDeviceGuardService.HasValidSession(student, now, timeout), Is.True);

            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 };
            Assert.That(ActivationReissueService.TryResetStudentPassword(student, teacher, new[] { 61 }), Is.True);

            Assert.That(PasswordHasherHelper.VerifyPassword("123456", student.PasswordHash), Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("old-password", student.PasswordHash), Is.False);
            Assert.That(student.SecurityStamp, Is.Not.EqualTo(oldStamp));
            Assert.That(LoginDeviceGuardService.HasValidSession(student, now, timeout), Is.False);
            Assert.That(student.ActivationCodeHash, Is.EqualTo(activationHash));
        }

        [TestCase(UserRole.Teacher, 1, UserRole.Student, 2, 61, true)]
        [TestCase(UserRole.Teacher, 1, UserRole.Student, 1, 62, true)]
        [TestCase(UserRole.Teacher, 1, UserRole.Teacher, 1, 61, true)]
        [TestCase(UserRole.Teacher, 1, UserRole.Student, 1, 61, false)]
        [TestCase(UserRole.Teacher, null, UserRole.Student, 1, 61, true)]
        [TestCase(UserRole.Admin, 1, UserRole.Student, 1, 61, true)]
        [TestCase(UserRole.Student, 1, UserRole.Student, 1, 61, true)]
        public void TeacherPasswordResetDoesNotModifyIneligibleAccounts(UserRole callerRole, int? callerSchool,
            UserRole targetRole, int targetSchool, int targetClass, bool targetActive)
        {
            var student = User(targetRole, targetSchool, targetClass, pending: false, active: targetActive);
            student.SecurityStamp = "original-stamp";
            var caller = new UserSessionModel { Role = callerRole, SchoolId = callerSchool };

            Assert.That(ActivationReissueService.TryResetStudentPassword(student, caller, new[] { 61 }), Is.False);
            Assert.That(student.PasswordHash, Is.EqualTo("x"));
            Assert.That(student.SecurityStamp, Is.EqualTo("original-stamp"));
        }

        [Test]
        public void TeacherPasswordResetPostRequiresAntiForgery()
        {
            var method = typeof(TeacherDashboardController).GetMethod(nameof(TeacherDashboardController.ResetStudentPassword));
            Assert.That(method.GetCustomAttributes(typeof(HttpPostAttribute), true), Is.Not.Empty);
            Assert.That(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), true), Is.Not.Empty);
        }

        [TestCase(UserRole.Teacher, 61)]
        [TestCase(UserRole.Admin, null)]
        public void ManagerActivatesPendingStudentWithFixedPassword(UserRole role, int? classId)
        {
            var student = User(UserRole.Student, cls: classId);
            var code = AccountActivation.GenerateCode();
            student.ActivationCodeHash = AccountActivation.HashCode(code);
            var now = DateTime.UtcNow;
            var timeout = TimeSpan.FromMinutes(20);
            LoginDeviceGuardService.StartSession(student, now);
            var oldStamp = student.SecurityStamp;
            Assert.That(LoginDeviceGuardService.HasValidSession(student, now, timeout), Is.True);

            var caller = new UserSessionModel { Role = role, SchoolId = 1 };
            Assert.That(ActivationReissueService.TryActivateStudentWithDefaultPassword(student, caller, new[] { 61 }), Is.True);

            Assert.That(PasswordHasherHelper.VerifyPassword("123456@", student.PasswordHash), Is.True);
            Assert.That(student.ActivationCodeHash, Is.Null);
            Assert.That(AccountActivation.TryActivate(student, code, "new-password"), Is.False);
            Assert.That(student.SecurityStamp, Is.Not.EqualTo(oldStamp));
            Assert.That(LoginDeviceGuardService.HasValidSession(student, now, timeout), Is.False);
            Assert.That(ActivationReissueService.TryActivateStudentWithDefaultPassword(student, caller, new[] { 61 }), Is.False);
        }

        [TestCase(UserRole.Teacher, 1, UserRole.Student, 2, 61, true, true)]
        [TestCase(UserRole.Teacher, 1, UserRole.Student, 1, 62, true, true)]
        [TestCase(UserRole.Admin, 1, UserRole.Student, 2, 61, true, true)]
        [TestCase(UserRole.Admin, null, UserRole.Student, 1, 61, true, true)]
        [TestCase(UserRole.Student, 1, UserRole.Student, 1, 61, true, true)]
        [TestCase(UserRole.Admin, 1, UserRole.Teacher, 1, 61, true, true)]
        [TestCase(UserRole.Admin, 1, UserRole.Student, 1, 61, false, true)]
        [TestCase(UserRole.Admin, 1, UserRole.Student, 1, 61, true, false)]
        public void ActivationDoesNotModifyIneligibleAccounts(UserRole callerRole, int? callerSchool,
            UserRole targetRole, int targetSchool, int targetClass, bool targetActive, bool targetPending)
        {
            var student = User(targetRole, targetSchool, targetClass, pending: targetPending, active: targetActive);
            var pendingCodeHash = student.ActivationCodeHash;
            student.SecurityStamp = "original-stamp";
            var caller = new UserSessionModel { Role = callerRole, SchoolId = callerSchool };

            Assert.That(ActivationReissueService.TryActivateStudentWithDefaultPassword(student, caller, new[] { 61 }), Is.False);
            Assert.That(student.ActivationCodeHash, Is.EqualTo(pendingCodeHash));
            Assert.That(student.PasswordHash, Is.EqualTo("x"));
            Assert.That(student.SecurityStamp, Is.EqualTo("original-stamp"));
        }

        [TestCase(typeof(AdminManageController))]
        [TestCase(typeof(TeacherDashboardController))]
        public void StudentActivationPostsRequireAntiForgery(Type controller)
        {
            var method = controller.GetMethod(nameof(TeacherDashboardController.ActivateStudentWithDefaultPassword));
            Assert.That(method.GetCustomAttributes(typeof(HttpPostAttribute), true), Is.Not.Empty);
            Assert.That(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), true), Is.Not.Empty);
        }

        [Test]
        public void ResultsExportIsOnlyOnTheTeacherDashboard()
        {
            Assert.That(typeof(TeacherDashboardController).GetMethod("ExportExamResults"), Is.Not.Null);
            Assert.That(typeof(AdminManageController).GetMethod("ExportExamResults"), Is.Null);
        }

        private static ClassExamStudentStatusItem Completed(string username = "001234")
        {
            return new ClassExamStudentStatusItem
            {
                Username = username, StudentName = "Nguyễn An", StatusCode = "Completed",
                AttemptId = 9, AttemptNumber = 1, TotalScore = 7m, SubmitTimeText = "25/11/2026 10:00"
            };
        }

        [Test]
        public void RowSplitsObjectiveAndPendingPractice()
        {
            var row = ExamResultsWorkbook.ToRow(Completed(), new[]
            {
                new ExamAnswerScore { EarnedScore = 4m },
                new ExamAnswerScore { EarnedScore = 3m },
                new ExamAnswerScore { EarnedScore = 0m, RequiresManualGrading = true }
            });

            Assert.That(row.ObjectiveScore, Is.EqualTo(7m));
            Assert.That(row.HasPractice, Is.True);
            Assert.That(row.PracticePending, Is.True);
            Assert.That(row.PracticeScore, Is.Null);
            Assert.That(row.StatusText, Does.Contain("chờ chấm"));
        }

        [Test]
        public void RowShowsGradedPracticeAndFeedback()
        {
            var row = ExamResultsWorkbook.ToRow(Completed(), new[]
            {
                new ExamAnswerScore { EarnedScore = 7m },
                new ExamAnswerScore { EarnedScore = 2.5m, RequiresManualGrading = true, IsGraded = true, TeacherFeedback = " Tốt " }
            });

            Assert.That(row.PracticeScore, Is.EqualTo(2.5m));
            Assert.That(row.PracticePending, Is.False);
            Assert.That(row.Feedback, Is.EqualTo("Tốt"));
            Assert.That(row.StatusText, Is.EqualTo("Đã nộp"));
        }

        [Test]
        public void NotStartedRowHasNoScores()
        {
            var row = ExamResultsWorkbook.ToRow(new ClassExamStudentStatusItem { Username = "a", StatusCode = "NotStarted" }, null);
            Assert.That(row.StatusText, Is.EqualTo("Chưa làm"));
            Assert.That(row.ObjectiveScore, Is.Null);
            Assert.That(row.TotalScore, Is.Null);
        }

        [Test]
        public void WorkbookHasOneUniqueSheetPerClassAndKeepsTextCells()
        {
            var pending = ExamResultsWorkbook.ToRow(Completed(), new[] { new ExamAnswerScore { EarnedScore = 7m }, new ExamAnswerScore { RequiresManualGrading = true } });
            var objectiveOnly = ExamResultsWorkbook.ToRow(Completed("hs2"), new[] { new ExamAnswerScore { EarnedScore = 8m } });
            byte[] bytes = ExamResultsWorkbook.Build("Kiểm tra", new[]
            {
                new ExamResultExportSheet { ClassName = "6A1", Rows = new List<ExamResultExportRow> { pending, objectiveOnly } },
                new ExamResultExportSheet { ClassName = "6A1" },
                new ExamResultExportSheet { ClassName = "6/A:2" }
            });

            using (var wb = new XLWorkbook(new MemoryStream(bytes)))
            {
                Assert.That(wb.Worksheets.Count, Is.EqualTo(3));
                Assert.That(wb.Worksheet(1).Name, Is.EqualTo("6A1"));
                Assert.That(wb.Worksheet(2).Name, Is.EqualTo("6A1 (2)"));
                Assert.That(wb.Worksheet(3).Name, Is.EqualTo("6A2"));
                var ws = wb.Worksheet(1);
                Assert.That(ws.Cell(3, 7).GetString(), Is.EqualTo("Điểm trắc nghiệm"));
                Assert.That(ws.Cell(4, 2).GetString(), Is.EqualTo("001234"));
                Assert.That(ws.Cell(4, 7).GetDouble(), Is.EqualTo(7d));
                Assert.That(ws.Cell(4, 8).GetString(), Is.EqualTo(ExamResultsWorkbook.PendingText));
                Assert.That(ws.Cell(5, 8).GetString(), Is.EqualTo("-"));
                Assert.That(ws.Cell(4, 9).GetString(), Is.EqualTo("7" + ExamResultsWorkbook.ProvisionalSuffix));
                Assert.That(ws.Cell(5, 9).GetDouble(), Is.EqualTo(7d));
            }
        }

        [Test]
        public void FileNameIsAscii()
        {
            Assert.That(ExamResultsWorkbook.FileName("Kiểm tra Đề 1", new DateTime(2026, 11, 26)),
                Is.EqualTo("Ket_qua_Kiem_tra_De_1_20261126.xlsx"));
        }
    }
}
