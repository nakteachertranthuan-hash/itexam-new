using System;
using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Admin;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Lessons;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class SchoolAdminScopeTests
    {
        private const int OwnSchool = 1;
        private const int OtherSchool = 2;

        [TestCase(UserRole.Admin, null, true)]
        [TestCase(UserRole.Admin, OwnSchool, false)]
        [TestCase(UserRole.Teacher, null, false)]
        [TestCase(UserRole.Student, OwnSchool, false)]
        public void OnlySystemAdministratorsCanRepairSubmittedDriveFiles(UserRole role, int? schoolId, bool allowed)
        {
            Assert.That(SubmittedPracticeRepair.CanRepair(new UserSessionModel { Role = role, SchoolId = schoolId }), Is.EqualTo(allowed));
            Assert.That(SubmittedPracticeRepair.CanRepair(null), Is.False);
            var controller = typeof(AdminManageController);
            var action = controller.GetMethod(nameof(AdminManageController.RepairSubmittedPracticeFiles));
            Assert.That(controller.IsDefined(typeof(CustomAuthAttribute), true), Is.True);
            Assert.That(action.IsDefined(typeof(HttpPostAttribute), true), Is.True);
            Assert.That(action.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), true), Is.True);
        }

        [Test]
        public void SubmittedDriveRepairSelectsLockedCloudFilesAndDrawingsButNotDraftsOrDatabaseImages()
        {
            var rows = new[]
            {
                new StudentPractice { Id = 0, CloudFileId = "sheet", AppType = WorkspaceAppType.GoogleSheets, Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneViewOnly },
                new StudentPractice { Id = 1, DrawingFileId = "png", AppType = WorkspaceAppType.DrawIO, Status = PracticeStatus.Graded, AccessMode = WorkspaceAccessMode.AnyoneViewOnly },
                new StudentPractice { Id = 2, DrawingFileId = "draft", AppType = WorkspaceAppType.DrawIO, Status = PracticeStatus.InProgress, AccessMode = WorkspaceAccessMode.AnyoneViewOnly },
                new StudentPractice { Id = 3, CloudFileId = "editable", Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneCanEdit },
                new StudentPractice { Id = 4, AppType = WorkspaceAppType.DrawIO, Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneViewOnly }
            };
            Assert.That(SubmittedPracticeRepair.Candidates(rows.AsQueryable()).Select(p => p.Id), Is.EqualTo(new[] { 0, 1 }));
        }

        [Test]
        public void SubmittedDriveRepairIncludesOnlyClosedExamDriveFiles()
        {
            var submitted = new ExamAttempt { Status = ExamAttemptStatus.Submitted };
            var timedOut = new ExamAttempt { Status = ExamAttemptStatus.TimeoutSubmitted };
            var open = new ExamAttempt { Status = ExamAttemptStatus.Doing };
            var voided = new ExamAttempt { Status = ExamAttemptStatus.Submitted, VoidedAtUtc = DateTime.UtcNow };
            var lockedAt = DateTime.Now;
            var rows = new[]
            {
                new ExamPracticeArtifact { Id = 1, CloudFileId = "sheet", Attempt = submitted, DriveLockedAt = lockedAt, DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 2, CloudFileId = "doc", Attempt = timedOut, DriveLockedAt = lockedAt, DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 3, CloudFileId = "expired", Attempt = open, DriveLockedAt = lockedAt, DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 4, CloudFileId = "pending", Attempt = submitted, DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 5, CloudFileId = "voided", Attempt = voided, DriveLockedAt = lockedAt, DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 6, CloudFileId = "editable", Attempt = submitted, DriveLockedAt = lockedAt, EditUrl = "edit", DriveVerifiedAtUtc = lockedAt },
                new ExamPracticeArtifact { Id = 7, AppType = WorkspaceAppType.DrawIO, DrawingFileId = "png", CapturedAt = lockedAt, Attempt = submitted },
                new ExamPracticeArtifact { Id = 8, AppType = WorkspaceAppType.DrawIO, DrawingFileId = "draft", CapturedAt = lockedAt, Attempt = open },
                new ExamPracticeArtifact { Id = 9, AppType = WorkspaceAppType.DrawIO, Content = new byte[] { 1 }, CapturedAt = lockedAt, Attempt = submitted },
                new ExamPracticeArtifact { Id = 10, CloudFileId = "late", Attempt = submitted, DriveLockedAt = lockedAt, CaptureError = "late revision" }
            };
            Assert.That(SubmittedPracticeRepair.ExamCandidates(rows.AsQueryable()).Select(a => a.Id),
                Is.EqualTo(new[] { 1, 2, 7 }));
        }

        [Test]
        public void TeacherManageAndSaveCanOnlyFindOwnSchoolLessons()
        {
            var user = new UserSessionModel { Role = UserRole.Teacher, SchoolId = OwnSchool };
            var lessons = LessonScope.ForUser(Lessons(), user);

            Assert.That(lessons.Select(l => l.Id), Is.EqualTo(new[] { 11, 12, 13 }));
            Assert.That(lessons.SingleOrDefault(l => l.Id == 21), Is.Null);
            Assert.That(lessons.SingleOrDefault(l => l.Id == 31), Is.Null);
            Assert.That(LessonScope.CanCreate(user), Is.True);
        }

        [Test]
        public void StudentCatalogAndStudyOnlyFindPublishedLessonsForTheirSchoolAndGrade()
        {
            var student = new UserSessionModel { Role = UserRole.Student, SchoolId = OwnSchool, Grade = GradeLevel.Grade6 };
            var lessons = LessonScope.ForStudent(Lessons(), student);

            Assert.That(lessons.Select(l => l.Id), Is.EqualTo(new[] { 11 }));
            Assert.That(lessons.SingleOrDefault(l => l.Id == 21), Is.Null);
            Assert.That(lessons.SingleOrDefault(l => l.Id == 31), Is.Null);
        }

        [TestCase(UserRole.Student)]
        [TestCase(UserRole.Teacher)]
        public void NonAdminWithoutASchoolCannotFindOrCreateLessons(UserRole role)
        {
            var user = new UserSessionModel { Role = role, Grade = GradeLevel.Grade6 };

            Assert.That(LessonScope.ForUser(Lessons(), user), Is.Empty);
            Assert.That(LessonScope.ForStudent(Lessons(), user), Is.Empty);
            Assert.That(LessonScope.CanCreate(user), Is.False);
        }

        [TestCase(OwnSchool, OwnSchool)]
        [TestCase(OwnSchool, OtherSchool)]
        [TestCase(OwnSchool, null)]
        [TestCase(null, OwnSchool)]
        [TestCase(null, null)]
        public async Task SchoolAndSystemAdminsCannotReachTeachingOrStudentResources(int? adminSchoolId, int? resourceSchoolId)
        {
            var scope = new AccessScopeService(null);
            var admin = new UserSessionModel { Role = UserRole.Admin, SchoolId = adminSchoolId };

            Assert.That(await scope.GetAccessibleClassIdsAsync(admin), Is.Empty);
            Assert.That(await scope.CanAccessClassAsync(admin, 100), Is.False);
            Assert.That(await scope.CanAccessStudentAsync(admin, 100), Is.False);
            Assert.That(scope.CanAccessTeachingMaterial(admin, resourceSchoolId, 7), Is.False);
            Assert.That(scope.CanModifyTeachingMaterial(admin, resourceSchoolId, 7), Is.False);
            Assert.That(LessonScope.ForUser(Lessons(), admin), Is.Empty);
            Assert.That(LessonScope.CanCreate(admin), Is.False);
        }

        [Test]
        public void ExistingTeacherAndStudentMaterialRulesStayInEffect()
        {
            var scope = new AccessScopeService(null);
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = OwnSchool, SubjectId = 7 };
            var student = new UserSessionModel { Role = UserRole.Student, SchoolId = OwnSchool };

            Assert.That(scope.CanModifyTeachingMaterial(teacher, null, 7), Is.True);
            Assert.That(scope.CanModifyTeachingMaterial(teacher, OwnSchool, 8), Is.False);
            Assert.That(scope.CanStudentAccessMaterial(student, null, GradeLevel.Grade6, GradeLevel.Grade6), Is.True);
            Assert.That(scope.CanStudentAccessMaterial(student, OtherSchool, GradeLevel.Grade6, GradeLevel.Grade6), Is.False);
        }

        [Test]
        public void ClassesAndAccountsAreFilteredBySchool()
        {
            var classes = new[]
            {
                new SchoolClass { Id = 11, SchoolId = OwnSchool },
                new SchoolClass { Id = 21, SchoolId = OtherSchool }
            }.AsQueryable();
            var users = new[]
            {
                new AppUser { Id = 12, SchoolId = OwnSchool, Role = UserRole.Teacher },
                new AppUser { Id = 13, SchoolId = OwnSchool, Role = UserRole.Student },
                new AppUser { Id = 22, SchoolId = OtherSchool, Role = UserRole.Student },
                new AppUser { Id = 23, Role = UserRole.Admin }
            }.AsQueryable();

            Assert.That(AccessScopeService.ClassesInSchool(classes, OwnSchool).Select(c => c.Id), Is.EqualTo(new[] { 11 }));
            Assert.That(AccessScopeService.UsersInSchool(users, OwnSchool).Select(u => u.Id), Is.EqualTo(new[] { 12, 13 }));
        }

        [Test]
        public void SharedQuestionUsageCountsOnlyExamsVisibleToTheSchoolAdmin()
        {
            var question = new Question();
            question.ExamQuestions.Add(new ExamQuestion { Exam = new Exam { SchoolId = OwnSchool } });
            question.ExamQuestions.Add(new ExamQuestion { Exam = new Exam { SchoolId = OtherSchool } });
            question.ExamQuestions.Add(new ExamQuestion { Exam = new Exam() });
            var questions = new[] { question }.AsQueryable();

            var schoolAdmin = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };
            var systemAdmin = new UserSessionModel { Role = UserRole.Admin };
            Assert.That(TeacherExamManageService.ProjectQuestionBank(questions, schoolAdmin).Single().UsageCount, Is.EqualTo(1));
            Assert.That(TeacherExamManageService.ProjectQuestionBank(questions, systemAdmin).Single().UsageCount, Is.EqualTo(3));
        }

        [Test]
        public void QuestionBankPaginatesTheFilteredSchoolResultsInDescendingIdOrder()
        {
            var viewer = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };
            var matching = Enumerable.Range(1, 45).Select(id => new Question
            {
                Id = id, SchoolId = OwnSchool, SubjectId = 3, Grade = GradeLevel.Grade7,
                QuestionType = QuestionType.SingleChoice, ContentHtml = "Question with keyword"
            });
            var other = new[]
            {
                new Question { Id = 46, SchoolId = OtherSchool, SubjectId = 3, Grade = GradeLevel.Grade7, QuestionType = QuestionType.SingleChoice, ContentHtml = "keyword" },
                new Question { Id = 47, SchoolId = OwnSchool, SubjectId = 4, Grade = GradeLevel.Grade7, QuestionType = QuestionType.SingleChoice, ContentHtml = "keyword" },
                new Question { Id = 48, SchoolId = OwnSchool, SubjectId = 3, Grade = GradeLevel.Grade8, QuestionType = QuestionType.SingleChoice, ContentHtml = "keyword" },
                new Question { Id = 49, SchoolId = OwnSchool, SubjectId = 3, Grade = GradeLevel.Grade7, QuestionType = QuestionType.Ordering, ContentHtml = "keyword" },
                new Question { Id = 50, SchoolId = OwnSchool, SubjectId = 3, Grade = GradeLevel.Grade7, QuestionType = QuestionType.SingleChoice, ContentHtml = "unrelated" },
                new Question { Id = 51, SchoolId = OwnSchool, SubjectId = 3, Grade = GradeLevel.Grade7, QuestionType = QuestionType.SingleChoice, ContentHtml = "keyword", IsActive = false }
            };
            var scoped = TeacherExamManageService.QuestionsInBankScope(matching.Concat(other).AsQueryable(), viewer);
            var filter = new QuestionFilterInputModel
            {
                SubjectId = 3, Grade = GradeLevel.Grade7, QuestionType = QuestionType.SingleChoice, Keyword = " keyword "
            };
            var filtered = TeacherExamManageService.FilterQuestionBank(scoped, filter);
            Assert.That(filtered.Count(), Is.EqualTo(45));
            Assert.That(TeacherExamManageService.SelectQuestionBankPage(filtered, 1).Select(q => q.Id), Is.EqualTo(Enumerable.Range(26, 20).Reverse()));
            Assert.That(TeacherExamManageService.SelectQuestionBankPage(filtered, 2).Select(q => q.Id), Is.EqualTo(Enumerable.Range(6, 20).Reverse()));
            Assert.That(TeacherExamManageService.SelectQuestionBankPage(filtered, 3).Select(q => q.Id), Is.EqualTo(new[] { 5, 4, 3, 2, 1 }));
            filter.ExamSchoolId = OtherSchool;
            Assert.That(TeacherExamManageService.FilterQuestionBank(scoped, filter), Is.Empty);
        }

        [Test]
        public void QuestionBankSummaryOmitsInlineImagesAndBoundsText()
        {
            var questions = new[]
            {
                new Question { ContentHtml = "<p>A &amp; B</p><img src=\"data:image/png;base64," + new string('A', 5000) + "\" />" },
                new Question { ContentHtml = "<p>" + new string('T', 250) + "</p>" }
            }.AsQueryable();
            var previews = TeacherExamManageService.ProjectQuestionBank(questions, null).ToList();
            Assert.That(previews[0].Summary.Length, Is.LessThan(questions.First().ContentHtml.Length));
            Assert.That(TeacherExamManageService.FormatQuestionSummary(previews[0].Summary), Is.EqualTo("A & B…"));
            Assert.That(TeacherExamManageService.FormatQuestionSummary(previews[1].Summary), Is.EqualTo(new string('T', 179) + "…"));
        }

        [Test]
        public void QuestionBankPageProjectsFullHtmlAlongsideThePreview()
        {
            var html = "<p>" + new string('T', 250) + "</p><img src=\"data:image/png;base64," +
                new string('A', 5000) + "\" /><table><tr><td>Cuối câu hỏi</td></tr></table>";
            var questions = new[]
            {
                new Question { Id = 2, ContentHtml = html, Difficulty = QuestionDifficulty.Medium },
                new Question { Id = 1, ContentHtml = string.Empty }
            }.AsQueryable();
            var page = TeacherExamManageService.SelectQuestionBankPage(questions, 1);
            var items = TeacherExamManageService.ProjectQuestionBank(page, null).ToList();
            Assert.That(items[0].ContentHtml, Is.EqualTo(html));
            Assert.That(items[0].Difficulty, Is.EqualTo(QuestionDifficulty.Medium));
            Assert.That(TeacherExamManageService.FormatQuestionSummary(items[0].Summary), Has.Length.EqualTo(180));
            Assert.That(items[1].ContentHtml, Is.Empty);
        }

        [Test]
        public void SchoolAdminCannotReplaceAnExamPoolWithHiddenQuestions()
        {
            var admin = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };
            var systemAdmin = new UserSessionModel { Role = UserRole.Admin };
            var pool = new[]
            {
                new ExamQuestion { Question = new Question { SchoolId = OwnSchool } },
                new ExamQuestion { Question = new Question() },
                new ExamQuestion { Question = new Question { SchoolId = OtherSchool } }
            };

            Assert.That(TeacherExamManageService.CanReplaceExamPool(admin, pool.Take(2)), Is.True);
            Assert.That(TeacherExamManageService.CanReplaceExamPool(admin, pool), Is.False);
            Assert.That(TeacherExamManageService.CanReplaceExamPool(systemAdmin, pool), Is.True);
        }

        [Test]
        public void ExamAndPracticeSubmissionCountsOnlyIncludeSchoolOwnedWork()
        {
            var attempts = new[]
            {
                Attempt(11, OwnSchool, OwnSchool, ExamAttemptStatus.Submitted),
                Attempt(12, OwnSchool, null, ExamAttemptStatus.TimeoutSubmitted),
                Attempt(13, OwnSchool, null, ExamAttemptStatus.Doing),
                Attempt(21, OtherSchool, null, ExamAttemptStatus.Submitted),
                Attempt(22, OwnSchool, OtherSchool, ExamAttemptStatus.Submitted)
            }.AsQueryable();
            var practices = new[]
            {
                Practice(11, OwnSchool, null, PracticeStatus.Submitted),
                Practice(12, OwnSchool, OwnSchool, PracticeStatus.Reviewed),
                Practice(13, OwnSchool, null, PracticeStatus.Graded),
                Practice(14, OwnSchool, null, PracticeStatus.InProgress),
                Practice(21, OtherSchool, null, PracticeStatus.Graded),
                Practice(22, OwnSchool, OtherSchool, PracticeStatus.Submitted),
                Practice(23, OtherSchool, OwnSchool, PracticeStatus.Graded),
                Practice(15, OwnSchool, OwnSchool, PracticeStatus.InProgress)
            }.AsQueryable();

            Assert.That(DashboardService.SchoolExamSubmissions(attempts, OwnSchool).Select(a => a.Id), Is.EqualTo(new[] { 11 }));
            Assert.That(DashboardService.SchoolPracticeSubmissions(practices, OwnSchool).Select(p => p.Id), Is.EqualTo(new[] { 12 }));
        }

        [TestCase(UserRole.Admin, OwnSchool, new int[0])]
        [TestCase(UserRole.Admin, null, new int[0])]
        [TestCase(UserRole.Teacher, OwnSchool, new[] { 1 })]
        [TestCase(UserRole.Teacher, null, new int[0])]
        [TestCase(UserRole.Student, OwnSchool, new int[0])]
        public void PracticeStaffQueriesUseExplicitSchoolOwnershipAndTeacherSubject(UserRole role, int? schoolId, int[] expectedIds)
        {
            var user = new UserSessionModel { Role = role, SchoolId = schoolId };
            var topics = new[]
            {
                new PracticeTopic { Id = 1, SchoolId = OwnSchool, SubjectId = 7 },
                new PracticeTopic { Id = 2, SchoolId = OwnSchool, SubjectId = 8 },
                new PracticeTopic { Id = 3, SchoolId = OtherSchool, SubjectId = 7 },
                new PracticeTopic { Id = 4, SubjectId = 7, CreatedByUser = new AppUser { SchoolId = OwnSchool } }
            };
            var practices = topics.Select(t => new StudentPractice
            {
                Id = t.Id,
                Topic = t,
                Student = new AppUser { SchoolId = OwnSchool }
            }).AsQueryable();

            Assert.That(AccessScopeService.PracticeTopicsForStaff(topics.AsQueryable(), user, new[] { 7 }).Select(t => t.Id),
                Is.EqualTo(expectedIds));
            Assert.That(AccessScopeService.StudentPracticesForStaff(practices, user, new[] { 7 }).Select(p => p.Id),
                Is.EqualTo(expectedIds));
        }

        [Test]
        public void ActiveSameSchoolAssignmentsGrantReadAndWriteAccessToSecondarySubjectMaterials()
        {
            var teacher = new UserSessionModel { UserId = 9, Role = UserRole.Teacher, SchoolId = OwnSchool, SubjectId = 7 };
            var ownClass = new SchoolClass { SchoolId = OwnSchool };
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 8, SchoolClass = ownClass },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 9, SchoolClass = ownClass, IsActive = false },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 10, SchoolClass = new SchoolClass { SchoolId = OtherSchool } },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 11, SchoolClass = new SchoolClass { SchoolId = OwnSchool, IsActive = false } },
                new TeacherClassAssignment { TeacherId = 10, SubjectId = 12, SchoolClass = ownClass }
            }.AsQueryable();
            var subjectIds = AccessScopeService.TeachingSubjectIds(assignments, teacher, 7).ToList();
            Assert.That(subjectIds, Is.EquivalentTo(new[] { 7, 8 }));
            Assert.That(AccessScopeService.CanAccessTeachingMaterial(teacher, OwnSchool, 8, () => subjectIds), Is.True);
            Assert.That(AccessScopeService.CanModifyTeachingMaterial(teacher, OwnSchool, 8, () => subjectIds), Is.True);
            Assert.That(AccessScopeService.CanAccessTeachingMaterial(teacher, OwnSchool, 9, () => subjectIds), Is.False);
            Assert.That(AccessScopeService.CanModifyTeachingMaterial(teacher, OtherSchool, 8, () => subjectIds), Is.False);
        }

        [Test]
        public void StudentPracticeCatalogDoesNotExposeUnassignedTopics()
        {
            var topics = new[]
            {
                new PracticeTopic { Id = 1, SchoolId = OwnSchool },
                new PracticeTopic { Id = 2, SchoolId = OtherSchool },
                new PracticeTopic { Id = 3 }
            }.AsQueryable();

            Assert.That(AccessScopeService.PracticeTopicsInSchool(topics, OwnSchool).Select(t => t.Id), Is.EqualTo(new[] { 1 }));
            Assert.That(AccessScopeService.PracticeTopicsInSchool(topics, null), Is.Empty);
        }

        [TestCase(null, null, null)]
        [TestCase(null, OwnSchool, OwnSchool)]
        [TestCase(OwnSchool, null, null)]
        [TestCase(OwnSchool, OwnSchool, OwnSchool)]
        [TestCase(OwnSchool, OtherSchool, null)]
        public void SystemAdminMustSelectAValidSchoolAndCannotTransferOwnedTopics(int? existing, int? selected, int? expected)
        {
            var admin = new UserSessionModel { Role = UserRole.Admin };
            var teacher = new UserSessionModel { Role = UserRole.Teacher, SchoolId = OwnSchool };
            Assert.That(PracticeWorkspaceService.ResolveTopicSchoolId(admin, existing, selected), Is.EqualTo(expected));
            Assert.That(PracticeWorkspaceService.ResolveTopicSchoolId(teacher, null, OtherSchool), Is.EqualTo(OwnSchool));
        }

        [Test]
        public void SchoolScopeDoesNotIncludeSubmissionsWithNoTopicOrUnknownStudentSchool()
        {
            var practices = new[]
            {
                new StudentPractice { Id = 1, Student = new AppUser { SchoolId = OwnSchool } },
                new StudentPractice { Id = 2, Student = new AppUser(), Topic = new PracticeTopic { SchoolId = OwnSchool } }
            }.AsQueryable();

            Assert.That(AccessScopeService.StudentPracticesInSchool(practices, OwnSchool), Is.Empty);
        }

        [Test]
        public void StudentKeepsReviewLinksForOwnHiddenAndOlderSubmissionsOnly()
        {
            var history = new[]
            {
                new StudentPractice { Id = 15, StudentId = 11, TopicId = 1 },
                new StudentPractice { Id = 14, StudentId = 22, TopicId = 2 },
                new StudentPractice { Id = 13, StudentId = 11, TopicId = 2 },
                new StudentPractice { Id = 12, StudentId = 11, TopicId = 1 },
                new StudentPractice { Id = 11, StudentId = 11 }
            }.AsQueryable();
            var ownHistory = AccessScopeService.PracticesOwnedByStudent(history, 11);

            Assert.That(AccessScopeService.ReviewOnlyPractices(ownHistory, new[] { new PracticeTopic { Id = 1 } })
                .Select(p => p.Id), Is.EqualTo(new[] { 13, 12, 11 }));
        }

        [TestCase(UserRole.Student, OwnSchool, new[] { 11 })]
        [TestCase(UserRole.Teacher, OwnSchool, new[] { 11 })]
        [TestCase(UserRole.Admin, OwnSchool, new int[0])]
        [TestCase(UserRole.Teacher, null, new int[0])]
        [TestCase(UserRole.Admin, null, new int[0])]
        public void ExamOwnershipNeverFollowsTheCreatorsCurrentSchool(UserRole role, int? schoolId, int[] expected)
        {
            var user = new UserSessionModel { Role = role, SchoolId = schoolId };
            var exams = new[]
            {
                new Exam { Id = 11, SchoolId = OwnSchool },
                new Exam { Id = 21, SchoolId = OtherSchool, CreatedByUser = new AppUser { SchoolId = OwnSchool } },
                new Exam { Id = 31, CreatedByUser = new AppUser { SchoolId = OwnSchool } }
            };
            Assert.That(AccessScopeService.ExamsInScope(exams.AsQueryable(), user).Select(e => e.Id), Is.EqualTo(expected));
        }

        [TestCase(UserRole.Admin, null, null, null)]
        [TestCase(UserRole.Admin, null, OtherSchool, OtherSchool)]
        [TestCase(UserRole.Admin, OwnSchool, OtherSchool, OwnSchool)]
        [TestCase(UserRole.Teacher, OwnSchool, OtherSchool, OwnSchool)]
        public void SystemAdminMustSupplySchoolAndOtherAuthorsArePinned(UserRole role, int? school, int? requested, int? expected)
        {
            var user = new UserSessionModel { Role = role, SchoolId = school };
            Assert.That(TeacherExamManageService.GetAuthoredSchoolId(user, requested), Is.EqualTo(expected));
        }

        [TestCase(OwnSchool, new[] { 2 })]
        [TestCase(null, new int[0])]
        public void ExamQuestionsMustBeExplicitlyOwnedByTheExamSchool(int? schoolId, int[] expected)
        {
            var questions = new[]
            {
                new Question { Id = 1 }, new Question { Id = 2, SchoolId = OwnSchool },
                new Question { Id = 3, SchoolId = OtherSchool }
            }.AsQueryable();
            Assert.That(TeacherExamManageService.QuestionsForExamSchool(questions, schoolId).Select(q => q.Id), Is.EqualTo(expected));
        }

        [Test]
        public void ExistingSchoollessQuestionCanStayButAnotherCannotBeAdded()
        {
            var questions = new[]
            {
                new Question { Id = 1 }, new Question { Id = 2 },
                new Question { Id = 3, SchoolId = OwnSchool }
            }.AsQueryable();
            var savedIds = new[] { 1 };
            var newlyAdded = TeacherExamManageService.NewExamQuestionIds(new[] { 1, 2, 3 }, savedIds);
            var allowedAdditions = TeacherExamManageService.QuestionsForExamSchool(questions, OwnSchool)
                .Where(q => newlyAdded.Contains(q.Id)).Select(q => q.Id);

            Assert.That(TeacherExamManageService.NewExamQuestionIds(new[] { 1 }, savedIds), Is.Empty);
            Assert.That(newlyAdded, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(allowedAdditions, Is.EqualTo(new[] { 3 }));
        }

        [TestCase(UserRole.Admin, null, new[] { 1, 2, 3 })]
        [TestCase(UserRole.Admin, OwnSchool, new[] { 2 })]
        [TestCase(UserRole.Teacher, OwnSchool, new[] { 2 })]
        [TestCase(UserRole.Teacher, null, new int[0])]
        public void OnlySystemAdminsCanReadUnownedQuestionsInTheBank(UserRole role, int? schoolId, int[] expected)
        {
            var viewer = new UserSessionModel { Role = role, SchoolId = schoolId };
            var bank = new[]
            {
                new Question { Id = 1 }, new Question { Id = 2, SchoolId = OwnSchool },
                new Question { Id = 3, SchoolId = OtherSchool }
            };
            Assert.That(TeacherExamManageService.QuestionsInBankScope(bank.AsQueryable(), viewer).Select(q => q.Id),
                Is.EqualTo(expected));
        }

        [Test]
        public void StudentExamSummaryCountsOnlyDistinctCompletedExamsInTheCatalog()
        {
            var student = new UserSessionModel { UserId = 42, Role = UserRole.Student, SchoolId = OwnSchool, Grade = (GradeLevel)9 };
            var exams = Enumerable.Range(1, 7).Select(id => new Exam
            {
                Id = id,
                SchoolId = id == 7 ? OtherSchool : OwnSchool,
                Grade = (GradeLevel)(id == 6 ? 8 : 9),
                IsPublished = id != 5
            }).AsQueryable();
            var attempts = new[]
            {
                new ExamAttempt { ExamId = 1, StudentId = 42, Status = ExamAttemptStatus.Submitted },
                new ExamAttempt { ExamId = 1, StudentId = 42, Status = ExamAttemptStatus.TimeoutSubmitted },
                new ExamAttempt { ExamId = 2, StudentId = 42, Status = ExamAttemptStatus.TimeoutSubmitted },
                new ExamAttempt { ExamId = 3, StudentId = 42, Status = ExamAttemptStatus.Submitted, VoidedAtUtc = DateTime.UtcNow },
                new ExamAttempt { ExamId = 4, StudentId = 42, Status = ExamAttemptStatus.Doing },
                new ExamAttempt { ExamId = 4, StudentId = 43, Status = ExamAttemptStatus.Submitted },
                new ExamAttempt { ExamId = 5, StudentId = 42, Status = ExamAttemptStatus.Submitted },
                new ExamAttempt { ExamId = 6, StudentId = 42, Status = ExamAttemptStatus.Submitted },
                new ExamAttempt { ExamId = 7, StudentId = 42, Status = ExamAttemptStatus.Submitted }
            }.AsQueryable();

            var visible = ExamWorkflowService.VisibleStudentExams(exams, student);
            Assert.That(visible.Select(e => e.Id), Is.EqualTo(new[] { 1, 2, 3, 4 }));
            Assert.That(ExamWorkflowService.CompletedVisibleExamIds(attempts, visible, student.UserId),
                Is.EquivalentTo(new[] { 1, 2 }));
        }

        [Test]
        public void OlderStudentHistoryPagesKeepOwnReceiptsButNotForeignTitles()
        {
            var student = new UserSessionModel { UserId = 42, Role = UserRole.Student, SchoolId = OwnSchool };
            var attempts = Enumerable.Range(1, 23).Select(id => new ExamAttempt
            {
                Id = id,
                StudentId = id == 23 ? 43 : 42,
                Status = id == 22 ? ExamAttemptStatus.Doing : ExamAttemptStatus.Submitted,
                Exam = new Exam { SchoolId = id == 1 ? (int?)null : OwnSchool, Title = "School-only title" }
            }).AsQueryable();

            var older = DashboardService.StudentExamHistoryPage(attempts, student, 20, 20).Single();
            Assert.That(older.AttemptId, Is.EqualTo(1));
            Assert.That(older.ExamTitle, Is.EqualTo("Biên nhận nộp bài"));
            Assert.That(older.ExamId, Is.Zero);
        }

        [Test]
        public void StudentHistoryHidesUnpublishedScoresAndDisclosesThemAfterTeacherEnablesPolicy()
        {
            var student = new UserSessionModel { UserId = 42, Role = UserRole.Student, SchoolId = OwnSchool };
            var exam = new Exam { Id = 1, SchoolId = OwnSchool, Title = "Exam", AllowStudentViewResult = false };
            var attempt = new ExamAttempt
            {
                Id = 1, Exam = exam, ExamId = 1, StudentId = 42,
                Status = ExamAttemptStatus.Submitted, TotalScore = 9m
            };
            var attempts = new[] { attempt }.AsQueryable();
            Assert.That(DashboardService.StudentExamHistoryPage(attempts, student, 0, 10).Single().TotalScore, Is.Null);
            exam.AllowStudentViewResult = true;
            Assert.That(DashboardService.StudentExamHistoryPage(attempts, student, 0, 10).Single().TotalScore, Is.EqualTo(9m));
        }

        [Test]
        public void MappingCsvAcceptsInventoryColumnsAndQuotedEvidenceButDoesNotInferSchool()
        {
            var rows = TeacherExamManageService.ParseSchoolAssignments(
                "examId,schoolId,evidenceNote,creatorCurrentSchoolId\r\n10,2,\"Archive, signed\",1\r\n11,,,1");
            Assert.That(rows.Select(r => r.ExamId), Is.EqualTo(new[] { 10, 11 }));
            Assert.That(rows.Select(r => r.SchoolId), Is.EqualTo(new[] { 2, 0 }));
            Assert.That(rows[0].EvidenceNote, Is.EqualTo("Archive, signed"));
        }

        [Test]
        public void MappingCsvPreservesMultilineEvidenceAndEscapedQuotes()
        {
            var rows = TeacherExamManageService.ParseSchoolAssignments(
                "\uFEFFexamId,schoolId,evidenceNote\r\n10,2,\"Archive, dated\r\nPage \"\"3\"\"\"\r\n11,1,\"Register\n2025\"");
            Assert.That(rows.Select(r => r.ExamId), Is.EqualTo(new[] { 10, 11 }));
            Assert.That(rows.Select(r => r.Line), Is.EqualTo(new[] { 2, 4 }));
            Assert.That(rows[0].EvidenceNote, Is.EqualTo("Archive, dated\r\nPage \"3\""));
            Assert.That(rows[1].EvidenceNote, Is.EqualTo("Register\n2025"));
        }

        [TestCase(true, true, true, false, "OK")]
        [TestCase(true, true, false, false, "Conflict")]
        [TestCase(true, true, true, true, "Conflict")]
        [TestCase(true, false, true, false, "Invalid")]
        [TestCase(false, true, false, false, "Invalid")]
        public void MappingClassifiesExplicitRows(bool examExists, bool schoolExists, bool schoolless, bool duplicate, string expected)
        {
            var row = new ExamSchoolMappingRow
            {
                SchoolExists = schoolExists, ExamIsSchoolless = schoolless, EvidenceNote = "Dated archive"
            };
            TeacherExamManageService.ClassifySchoolAssignment(row, examExists, duplicate);
            Assert.That(row.Status, Is.EqualTo(expected));
        }

        [TestCase(null)]
        [TestCase("   ")]
        public void MappingRequiresAnEvidenceReference(string note)
        {
            var row = new ExamSchoolMappingRow { SchoolExists = true, ExamIsSchoolless = true, EvidenceNote = note };
            TeacherExamManageService.ClassifySchoolAssignment(row, true, false);
            Assert.That(row.Status, Is.EqualTo("Invalid"));
        }

        [Test]
        public void MappingCannotExposeIncompatibleQuestionsFromThePoolOrHistoricalAnswers()
        {
            var row = new ExamSchoolMappingRow
            {
                SchoolExists = true, ExamIsSchoolless = true, EvidenceNote = "Verified archive",
                IncompatibleQuestionIds = { 19, 52 }
            };
            TeacherExamManageService.ClassifySchoolAssignment(row, true, false);
            Assert.That(row.Status, Is.EqualTo("Conflict"));
            Assert.That(TeacherExamManageService.MatchesReviewedAssignment(
                new ExamSchoolMappingRow { Status = "OK" }, row), Is.False);
        }

        [Test]
        public void AssignmentAuditPreservesEachMappingAndItsEvidence()
        {
            var rows = new[]
            {
                new ExamSchoolMappingRow { ExamId = 10, SchoolId = OwnSchool, EvidenceNote = "Dated register A" },
                new ExamSchoolMappingRow { ExamId = 20, SchoolId = OtherSchool, EvidenceNote = "Dated register B" }
            };
            var time = new DateTime(2026, 11, 25, 4, 49, 0, DateTimeKind.Utc);
            var batch = Guid.NewGuid();
            var records = TeacherExamManageService.BuildAssignmentAudit(rows, batch, 42, time).ToList();

            Assert.That(records.Select(x => x.ExamId), Is.EqualTo(new[] { 10, 20 }));
            Assert.That(records.Select(x => x.NewSchoolId), Is.EqualTo(new[] { OwnSchool, OtherSchool }));
            Assert.That(records.Select(x => x.EvidenceNote), Is.EqualTo(rows.Select(x => x.EvidenceNote)));
            Assert.That(records.All(x => x.OldSchoolId == null && x.BatchId == batch &&
                x.AppliedByUserId == 42 && x.AppliedAtUtc == time), Is.True);
        }

        [Test]
        public void MappingCannotApplyStaleReview()
        {
            var reviewed = new ExamSchoolMappingRow { Status = "OK", CreatorSchoolId = OwnSchool };
            var current = new ExamSchoolMappingRow { Status = "OK", CreatorSchoolId = OwnSchool };
            Assert.That(TeacherExamManageService.MatchesReviewedAssignment(reviewed, current), Is.True);
            current.OpenAttempts = 1;
            Assert.That(TeacherExamManageService.MatchesReviewedAssignment(reviewed, current), Is.False);
            current.OpenAttempts = 0;
            current.Status = "Conflict";
            Assert.That(TeacherExamManageService.MatchesReviewedAssignment(reviewed, current), Is.False);
        }

        [Test]
        public void SchoolAdminResultShowsOnlyOwnOrSharedQuestionDetails()
        {
            var attempt = Attempt(11, OwnSchool, null, ExamAttemptStatus.Submitted);
            attempt.Answers.Add(new ExamAttemptAnswer { Id = 1, QuestionId = 11, Question = new Question { SchoolId = OwnSchool } });
            attempt.Answers.Add(new ExamAttemptAnswer { Id = 2, QuestionId = 12, Question = new Question() });
            attempt.Answers.Add(new ExamAttemptAnswer { Id = 3, QuestionId = 21, Question = new Question { SchoolId = OtherSchool } });
            var schoolAdmin = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };
            var systemAdmin = new UserSessionModel { Role = UserRole.Admin };

            Assert.That(ExamWorkflowService.BuildAttemptResult(attempt, schoolAdmin).QuestionReviews.Select(q => q.QuestionId),
                Is.EqualTo(new[] { 11, 12 }));
            Assert.That(ExamWorkflowService.BuildAttemptResult(attempt, systemAdmin).QuestionReviews.Select(q => q.QuestionId),
                Is.EqualTo(new[] { 11, 12, 21 }));
        }

        [Test]
        public void SchoolAdminResultKeepsTheFullAttemptScoreAndMaximum()
        {
            var attempt = Attempt(11, OwnSchool, null, ExamAttemptStatus.Submitted);
            attempt.TotalScore = 4m;
            attempt.Answers.Add(new ExamAttemptAnswer
            {
                Id = 1, Question = new Question { SchoolId = OwnSchool }, EarnedScore = 1m, MaxScoreAtStart = 2m
            });
            attempt.Answers.Add(new ExamAttemptAnswer
            {
                Id = 2, Question = new Question { SchoolId = OtherSchool }, EarnedScore = 3m, MaxScoreAtStart = 3m
            });
            var schoolAdmin = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };

            var result = ExamWorkflowService.BuildAttemptResult(attempt, schoolAdmin);

            Assert.That(result.TotalScore, Is.EqualTo(4m));
            Assert.That(result.MaxPossibleScore, Is.EqualTo(5m));
            Assert.That(result.QuestionReviews, Has.Count.EqualTo(1));
        }

        private static ExamAttempt Attempt(int id, int studentSchool, int? examSchool, ExamAttemptStatus status)
        {
            return new ExamAttempt
            {
                Id = id,
                Student = new AppUser { SchoolId = studentSchool },
                Exam = new Exam { SchoolId = examSchool },
                Status = status
            };
        }

        private static IQueryable<Lesson> Lessons()
        {
            return new[]
            {
                new Lesson { Id = 11, SchoolId = OwnSchool, Grade = GradeLevel.Grade6, IsPublished = true },
                new Lesson { Id = 12, SchoolId = OwnSchool, Grade = GradeLevel.Grade6, IsPublished = false },
                new Lesson { Id = 13, SchoolId = OwnSchool, Grade = GradeLevel.Grade7, IsPublished = true },
                new Lesson { Id = 21, SchoolId = OtherSchool, Grade = GradeLevel.Grade6, IsPublished = true },
                new Lesson { Id = 31, Grade = GradeLevel.Grade6, IsPublished = true }
            }.AsQueryable();
        }

        private static StudentPractice Practice(int id, int studentSchool, int? topicSchool, PracticeStatus status)
        {
            return new StudentPractice
            {
                Id = id,
                Student = new AppUser { SchoolId = studentSchool },
                Topic = new PracticeTopic { SchoolId = topicSchool },
                Status = status
            };
        }
    }
}
