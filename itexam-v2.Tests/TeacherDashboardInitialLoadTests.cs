using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Dashboard;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class TeacherDashboardInitialLoadTests
    {
        [Test]
        public async Task InitialDashboardReadsOnlyRenderedStatsAndScopedOptions()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty);
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_DashboardInitialLoad";
            var cs = sql.ConnectionString;
            new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient")
            }).Update();

            UserSessionModel teacher;
            int ownClass, archivedClass, activeSubject, extraSubject, archivedSubject;
            int[] expectedExamIds, expectedTopicIds;
            using (var db = Open(cs))
            {
                Assert.That(await db.Schools.AnyAsync(s => s.SchoolCode == "G3-DASHBOARD-A"), Is.False,
                    "Requires a fresh disposable CI database.");
                var school = new School { SchoolCode = "G3-DASHBOARD-A", SchoolName = "Synthetic school A" };
                var otherSchool = new School { SchoolCode = "G3-DASHBOARD-B", SchoolName = "Synthetic school B" };
                var subject = Subject("G3-DASH-1");
                var secondary = Subject("G3-DASH-2");
                var historical = Subject("G3-DASH-3");
                var unrelated = Subject("G3-DASH-4");
                db.Schools.AddRange(new[] { school, otherSchool });
                db.Subjects.AddRange(new[] { subject, secondary, historical, unrelated });
                await db.SaveChangesAsync();
                activeSubject = subject.Id; extraSubject = secondary.Id; archivedSubject = historical.Id;

                var own = Class(school.Id, "Synthetic assigned", true);
                var archive = Class(school.Id, "Synthetic archived", false);
                var unassigned = Class(school.Id, "Synthetic unassigned", true);
                var foreign = Class(otherSchool.Id, "Synthetic foreign", true);
                db.Classes.AddRange(new[] { own, archive, unassigned, foreign });
                await db.SaveChangesAsync();
                ownClass = own.Id; archivedClass = archive.Id;

                var t = new AppUser
                {
                    Username = "g3.dashboard.teacher", FullName = "Synthetic teacher", Email = "g3.teacher@example.test",
                    SchoolId = school.Id, SubjectId = subject.Id, Role = UserRole.Teacher
                };
                var other = new AppUser
                {
                    Username = "g3.dashboard.other", FullName = "Synthetic other", Email = "g3.other@example.test",
                    SchoolId = otherSchool.Id, SubjectId = subject.Id, Role = UserRole.Teacher
                };
                var active = Student(own, "active");
                var inactive = Student(own, "inactive"); inactive.IsActive = false;
                var decoy = Student(unassigned, "decoy");
                var outsider = Student(foreign, "outside");
                db.Users.AddRange(new[] { t, other, active, inactive, decoy, outsider });
                await db.SaveChangesAsync();
                teacher = new UserSessionModel
                {
                    UserId = t.Id, Role = UserRole.Teacher, FullName = t.FullName, SchoolId = school.Id,
                    SchoolName = school.SchoolName, SubjectId = subject.Id, ShouldPromptTeacherGoogleLink = true
                };
                db.TeacherClassAssignments.AddRange(new[]
                {
                    Assignment(t.Id, own, subject.Id), Assignment(t.Id, own, secondary.Id),
                    Assignment(t.Id, archive, historical.Id), Assignment(t.Id, unassigned, subject.Id, false),
                    Assignment(other.Id, foreign, subject.Id)
                });
                db.StudentClassHistories.Add(new StudentClassHistory
                {
                    StudentId = active.Id, SchoolId = school.Id, ClassId = archive.Id, SchoolYear = archive.SchoolYear,
                    Grade = archive.Grade, Status = StudentClassHistoryStatus.Transferred, EffectiveTo = DateTime.Now
                });
                db.Lessons.AddRange(new[]
                {
                    Lesson(school.Id, subject.Id, t.Id, "primary"),
                    Lesson(school.Id, secondary.Id, t.Id, "secondary"),
                    Lesson(school.Id, historical.Id, t.Id, "authored-history"),
                    Lesson(school.Id, unrelated.Id, other.Id, "unrelated"),
                    Lesson(otherSchool.Id, subject.Id, other.Id, "outside")
                });
                var topic1 = Topic(school.Id, subject.Id, t.Id, "primary");
                var topic2 = Topic(school.Id, secondary.Id, t.Id, "secondary", false);
                db.PracticeTopics.AddRange(new[]
                {
                    topic1, topic2, Topic(school.Id, historical.Id, t.Id, "archive"),
                    Topic(school.Id, unrelated.Id, t.Id, "unrelated"), Topic(otherSchool.Id, subject.Id, other.Id, "outside")
                });
                var exam1 = Exam(school.Id, subject.Id, t.Id, "primary", true);
                var exam2 = Exam(school.Id, secondary.Id, t.Id, "secondary", true);
                var draft = Exam(school.Id, subject.Id, t.Id, "draft", false);
                var historicalExam = Exam(school.Id, historical.Id, t.Id, "historical", true);
                db.Exams.AddRange(new[]
                {
                    exam1, exam2, draft, historicalExam,
                    Exam(school.Id, unrelated.Id, t.Id, "unrelated", true),
                    Exam(otherSchool.Id, subject.Id, other.Id, "outside", true)
                });
                db.Questions.AddRange(new[]
                {
                    Question(school.Id, subject.Id, t.Id), Question(school.Id, secondary.Id, t.Id),
                    Question(school.Id, subject.Id, t.Id, false), Question(school.Id, historical.Id, t.Id),
                    Question(school.Id, unrelated.Id, t.Id), Question(otherSchool.Id, subject.Id, other.Id)
                });
                await db.SaveChangesAsync();
                expectedExamIds = new[] { exam1.Id, exam2.Id, draft.Id, historicalExam.Id };
                expectedTopicIds = new[] { topic1.Id, topic2.Id };

                // These rows were formerly read for the unused dashboard cards.
                db.ExamAttempts.Add(new ExamAttempt
                {
                    ExamId = exam1.Id, StudentId = active.Id, ClassId = own.Id,
                    Status = ExamAttemptStatus.Submitted, ExpiresAt = DateTime.Now, SubmitTime = DateTime.Now
                });
                db.StudentPractices.Add(new StudentPractice
                {
                    TopicId = topic1.Id, StudentId = active.Id, ClassId = own.Id,
                    PracticeTitle = "Synthetic open practice", AppType = WorkspaceAppType.GoogleDocs,
                    CloudFileId = "synthetic-dashboard-file", FileUrl = "https://example.test/fixture", EmbedUrl = "https://example.test/fixture",
                    AccessMode = WorkspaceAccessMode.AnyoneCanEdit, Status = PracticeStatus.InProgress
                });
                await db.SaveChangesAsync();
            }

            var unlinked = await ReadDashboard(cs, teacher);
            VerifyRendered(unlinked);
            Assert.That(unlinked.IsGoogleLinked, Is.False);
            Assert.That(unlinked.ShowFirstLoginGoogleLinkPrompt, Is.True);

            using (var db = Open(cs))
            {
                db.UserLogins.Add(new UserLogin
                {
                    UserId = teacher.UserId, Provider = AuthProviderType.Google,
                    ProviderKey = "synthetic-dashboard-link", ProviderEmail = "synthetic-link@example.test"
                });
                await db.SaveChangesAsync();
            }
            var linked = await ReadDashboard(cs, teacher);
            VerifyRendered(linked);
            Assert.That(linked.LinkedGoogleEmail, Is.EqualTo("synthetic-link@example.test"));
            Assert.That(linked.IsGoogleLinked, Is.True);
            Assert.That(linked.ShowFirstLoginGoogleLinkPrompt, Is.False);

            void VerifyRendered(TeacherDashboardViewModel vm)
            {
                Assert.That(vm.TeacherName, Is.EqualTo(teacher.FullName));
                Assert.That(vm.SchoolName, Is.EqualTo(teacher.SchoolName));
                Assert.That(vm.TotalLessons, Is.EqualTo(3));
                Assert.That(vm.TotalPracticeTopics, Is.EqualTo(2));
                Assert.That(vm.TotalQuestionsInBank, Is.EqualTo(2));
                Assert.That(vm.TotalPublishedExams, Is.EqualTo(2));
                Assert.That(vm.Exams.Select(e => e.Id), Is.EquivalentTo(expectedExamIds));
                Assert.That(vm.PracticeTopics.Select(t => t.Id), Is.EquivalentTo(expectedTopicIds));
                Assert.That(vm.Classes.Select(c => c.Id), Is.EqualTo(new[] { ownClass, archivedClass }));
                Assert.That(vm.Classes[0].SubjectIds, Is.EquivalentTo(new[] { activeSubject, extraSubject }));
                Assert.That(vm.Classes[0].PracticeSubjectIds, Is.EquivalentTo(new[] { activeSubject, extraSubject }));
                Assert.That(vm.Classes[0].StudentCount, Is.EqualTo(1));
                Assert.That(vm.Classes[0].IsActive, Is.True);
                Assert.That(vm.Classes[1].SubjectIds, Is.EqualTo(new[] { archivedSubject }));
                Assert.That(vm.Classes[1].PracticeSubjectIds, Is.Empty);
                Assert.That(vm.Classes[1].StudentCount, Is.EqualTo(1), "archived history distinct-student fallback");
                Assert.That(vm.Classes[1].IsActive, Is.False);
                Assert.That(vm.StudentAccountClasses.Select(c => c.Id), Is.EqualTo(new[] { ownClass }));
                Assert.That(vm.StudentAccountClasses[0].StudentCount, Is.EqualTo(1));
                Assert.That(vm.AvailableSchoolYears, Is.EqualTo(new[] { "2026-2027", "2025-2026" }));
                Assert.That(vm.OpenEditablePracticesCount, Is.Zero);
                Assert.That(vm.RecentStudentAttempts, Is.Empty);
                Assert.That(vm.RecentStudentPractices, Is.Empty);
            }
        }

        private static async Task<TeacherDashboardViewModel> ReadDashboard(string cs, UserSessionModel teacher)
        {
            using (var db = Open(cs))
            {
                db.Database.Initialize(false);
                // No network or real credential access: even a new provider call must fail.
                int providerCalls = 0;
                var storage = new GoogleDriveStorageProvider(() =>
                {
                    providerCalls++;
                    throw new InvalidOperationException("Dashboard fixture must not call Drive.");
                });
                var service = new DashboardService(db, new AuthVerificationService(db, new SessionHelper()), storage);
                var counter = new DashboardCommandCounter();
                DbInterception.Add(counter);
                try
                {
                    var result = await service.GetTeacherDashboardAsync(teacher);
                    Assert.That(result.IsSuccess, Is.True);
                    Assert.That(counter.Commands.Count, Is.EqualTo(12), "rendered model service SQL round trips");
                    Assert.That(counter.Commands.Count(c => !c.Async), Is.EqualTo(1), "only existing subject lookup is synchronous");
                    Assert.That(counter.Commands.All(c => c.Text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)), Is.True);
                    Assert.That(counter.Commands.All(c => !c.Text.Contains("[ExamAttempts]") && !c.Text.Contains("[StudentPractices]")), Is.True);
                    Assert.That(providerCalls, Is.Zero);
                    TestContext.Progress.WriteLine("Teacher dashboard initial load: 12 SELECTs, 1 sync + 11 async, no attempt/practice history or provider calls.");
                    return result.Data;
                }
                finally { DbInterception.Remove(counter); }
            }
        }

        private sealed class DashboardCommandCounter : DbCommandInterceptor
        {
            public List<(string Text, bool Async)> Commands { get; } = new List<(string, bool)>();
            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
                => Commands.Add((command.CommandText, context.IsAsync));
            public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context)
                => Commands.Add((command.CommandText, context.IsAsync));
            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context)
                => Commands.Add((command.CommandText, context.IsAsync));
        }

        private static ItExamDbContext Open(string cs)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = cs;
            return db;
        }

        private static Subject Subject(string code) => new Subject { SubjectCode = code, SubjectName = code };
        private static SchoolClass Class(int school, string name, bool active) => new SchoolClass
        {
            SchoolId = school, ClassName = name, Grade = GradeLevel.Grade6,
            SchoolYear = active ? "2026-2027" : "2025-2026", IsActive = active
        };
        private static AppUser Student(SchoolClass cls, string name) => new AppUser
        {
            SchoolId = cls.SchoolId, ClassId = cls.Id, Role = UserRole.Student,
            Username = "g3.dashboard." + name, FullName = "Synthetic " + name, Email = name + "@example.test"
        };
        private static TeacherClassAssignment Assignment(int teacher, SchoolClass cls, int subject, bool active = true)
            => new TeacherClassAssignment { TeacherId = teacher, ClassId = cls.Id, SubjectId = subject, SchoolYear = cls.SchoolYear, IsActive = active };
        private static Lesson Lesson(int school, int subject, int teacher, string title)
            => new Lesson { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6, Title = title, ContentHtml = "Synthetic lesson" };
        private static PracticeTopic Topic(int school, int subject, int teacher, string title, bool published = true)
            => new PracticeTopic { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6,
                Title = title, AppType = WorkspaceAppType.GoogleDocs, IsPublished = published };
        private static Exam Exam(int school, int subject, int teacher, string title, bool published)
            => new Exam { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6,
                Title = title, IsPublished = published };
        private static Question Question(int school, int subject, int teacher, bool active = true)
            => new Question { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6,
                QuestionType = QuestionType.SingleChoice, ContentHtml = "Synthetic question", OptionsJson = "{}", AnswerKeyJson = "{}", IsActive = active };
    }
}
