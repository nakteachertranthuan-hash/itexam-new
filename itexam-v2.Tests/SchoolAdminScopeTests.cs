using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Lessons;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class SchoolAdminScopeTests
    {
        private const int OwnSchool = 1;
        private const int OtherSchool = 2;

        [TestCase(UserRole.Teacher)]
        [TestCase(UserRole.Admin)]
        public void StaffManageAndSaveCanOnlyFindOwnSchoolLessons(UserRole role)
        {
            var user = new UserSessionModel { Role = role, SchoolId = OwnSchool };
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

        [TestCase(OwnSchool, true, true)]
        [TestCase(OtherSchool, false, false)]
        [TestCase(null, true, false)]
        public void SchoolAdminCanReadSharedMaterialsButOnlyChangeItsOwn(int? schoolId, bool canRead, bool canModify)
        {
            var scope = new AccessScopeService(null);
            var admin = new UserSessionModel { Role = UserRole.Admin, SchoolId = OwnSchool };

            Assert.That(scope.CanAccessTeachingMaterial(admin, schoolId, 7), Is.EqualTo(canRead));
            Assert.That(scope.CanModifyTeachingMaterial(admin, schoolId, 7), Is.EqualTo(canModify));
        }

        [TestCase(OwnSchool)]
        [TestCase(OtherSchool)]
        [TestCase(null)]
        public async Task SystemAdminRetainsUnrestrictedAccess(int? schoolId)
        {
            var scope = new AccessScopeService(null);
            var admin = new UserSessionModel { Role = UserRole.Admin };

            Assert.That(await scope.GetAccessibleClassIdsAsync(admin), Is.Null);
            Assert.That(await scope.CanAccessClassAsync(admin, 100), Is.True);
            Assert.That(await scope.CanAccessStudentAsync(admin, 100), Is.True);
            Assert.That(scope.CanAccessTeachingMaterial(admin, schoolId, 7), Is.True);
            Assert.That(scope.CanModifyTeachingMaterial(admin, schoolId, 7), Is.True);
            Assert.That(LessonScope.ForUser(Lessons(), admin).Any(l => l.SchoolId == schoolId), Is.True);
            Assert.That(LessonScope.CanCreate(admin), Is.True);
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

            Assert.That(TeacherExamManageService.ProjectQuestionBank(questions, OwnSchool).Single().UsageCount, Is.EqualTo(2));
            Assert.That(TeacherExamManageService.ProjectQuestionBank(questions, null).Single().UsageCount, Is.EqualTo(3));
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
        public void SubmissionCountsIncludeSharedMaterialButNotUnsubmittedOrOtherSchoolActivity()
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
                Practice(22, OwnSchool, OtherSchool, PracticeStatus.Submitted)
            }.AsQueryable();

            Assert.That(DashboardService.SchoolExamSubmissions(attempts, OwnSchool).Select(a => a.Id), Is.EqualTo(new[] { 11, 12 }));
            Assert.That(DashboardService.SchoolPracticeSubmissions(practices, OwnSchool).Select(p => p.Id), Is.EqualTo(new[] { 11, 12, 13 }));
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
