using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public sealed class ManualExamGradingAcceptanceTests
    {
        // Two locally generated 1x1 PNGs. They differ so the fixture can verify
        // the content, not just the filename, for each attempt/question pair.
        private static readonly byte[] Red = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
        private static readonly byte[] Green = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNg+M8AAAICAQB7CYF4AAAAAElFTkSuQmCC");

        [Test]
        public async Task PendingZipExcelImportAndManualGradeRefreshTheSelectedClassQueue()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            Assert.That(configured, Is.Not.Null.And.Not.Empty);
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_ManualExamGrading";
            string cs = sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient") }).Update();

            int schoolId, classId, examId, q1, q2, importId, manualId, missingId, gradedId, otherId;
            UserSessionModel teacher;
            using (var db = Open(cs))
            {
                Assert.That(await db.Schools.AnyAsync(s => s.SchoolCode == "G3-MANUAL-GRADE"), Is.False,
                    "Requires a fresh disposable SQL CI database.");
                var school = new School { SchoolCode = "G3-MANUAL-GRADE", SchoolName = "Synthetic grading school" };
                var subject = new Subject { SubjectCode = "G3-MANUAL-GRADE", SubjectName = "Synthetic grading subject" };
                db.Schools.Add(school);
                db.Subjects.Add(subject);
                await db.SaveChangesAsync();
                schoolId = school.Id;
                var own = Class(schoolId, "Synthetic assigned");
                var other = Class(schoolId, "Synthetic other");
                db.Classes.AddRange(new[] { own, other });
                await db.SaveChangesAsync();
                classId = own.Id;
                var t = new AppUser
                {
                    Username = "g3.manual.teacher", FullName = "Synthetic teacher", Email = "g3.manual.teacher@example.test",
                    SchoolId = schoolId, SubjectId = subject.Id, Role = UserRole.Teacher
                };
                var import = Student(own, "A Import");
                var manual = Student(own, "B Manual");
                var missing = Student(own, "C Missing");
                var graded = Student(own, "D Already graded");
                var noise = Student(other, "E Other class");
                db.Users.AddRange(new[] { t, import, manual, missing, graded, noise });
                await db.SaveChangesAsync();
                teacher = new UserSessionModel
                {
                    UserId = t.Id, Username = t.Username, FullName = t.FullName, Role = UserRole.Teacher,
                    SchoolId = schoolId, SubjectId = subject.Id, SecurityStamp = t.SecurityStamp, IsProfileCompleted = true
                };
                db.TeacherClassAssignments.Add(new TeacherClassAssignment
                {
                    TeacherId = t.Id, ClassId = classId, SubjectId = subject.Id, SchoolYear = own.SchoolYear
                });
                var exam = new Exam
                {
                    SchoolId = schoolId, SubjectId = subject.Id, CreatedByUserId = t.Id, Grade = GradeLevel.Grade6,
                    Title = "Synthetic manual grading exam", IsPublished = true, AllowStudentViewResult = true
                };
                var question1 = Question(schoolId, subject.Id, t.Id, "Synthetic drawing one");
                var question2 = Question(schoolId, subject.Id, t.Id, "Synthetic drawing two");
                db.Exams.Add(exam);
                db.Questions.AddRange(new[] { question1, question2 });
                await db.SaveChangesAsync();
                examId = exam.Id; q1 = question1.Id; q2 = question2.Id;
                db.ExamQuestions.AddRange(new[]
                {
                    new ExamQuestion { ExamId = examId, QuestionId = q1, Score = 5m, OrderIndex = 1 },
                    new ExamQuestion { ExamId = examId, QuestionId = q2, Score = 5m, OrderIndex = 2 }
                });
                var submitted = DateTime.Now.AddMinutes(-1);
                var a = Attempt(examId, import, submitted, 1.25m);
                var b = Attempt(examId, manual, submitted);
                var c = Attempt(examId, missing, submitted);
                var d = Attempt(examId, graded, submitted, 4m);
                var e = Attempt(examId, noise, submitted);
                db.ExamAttempts.AddRange(new[] { a, b, c, d, e });
                await db.SaveChangesAsync();
                importId = a.Id; manualId = b.Id; missingId = c.Id; gradedId = d.Id; otherId = e.Id;
                db.ExamAttemptAnswers.AddRange(new[]
                {
                    Answer(a, question1), Answer(a, question2, 1.25m, t.Id),
                    Answer(b, question1), Answer(c, question2), Answer(d, question1, 4m, t.Id), Answer(e, question1)
                });
                db.ExamPracticeArtifacts.AddRange(new[]
                {
                    Drawing(a, q1, schoolId, Red), Drawing(a, q2, schoolId, Green),
                    Drawing(b, q1, schoolId, Green), Drawing(d, q1, schoolId, Red),
                    Drawing(e, q1, schoolId, Green)
                });
                await db.SaveChangesAsync();
            }

            var ids = new[] { importId, manualId, missingId, gradedId, otherId };
            int providerCalls = 0;
            var provider = new GoogleDriveStorageProvider(() =>
            {
                providerCalls++;
                throw new InvalidOperationException("Manual grading fixture must not call Drive.");
            });
            var initial = await ReadState(cs, ids);
            string downloadedName;
            byte[] editedWorkbook;
            using (var db = Open(cs))
            {
                var workflow = Workflow(db);
                await AssertQueue(workflow, teacher, examId, classId, importId, manualId, missingId);
                // Pair-specific filename and distinct bytes; already graded q2 of the
                // same attempt, the fully graded attempt, and another class must not appear.
                var zip = new ExamSubmissionZipService(db, provider);
                var download = await zip.BuildPendingAsync(workflow, examId, classId, teacher, null);
                downloadedName = ReadPendingArchive(download,
                    new Dictionary<(int, int), byte[]> { [(importId, q1)] = Red, [(manualId, q1)] = Green },
                    missingId, q2, (importId, q1));
                var service = new ExamPracticeGradeImportService(db, workflow);
                var template = await service.BuildTemplateAsync(examId, classId, teacher);
                Assert.That(template.IsSuccess, Is.True, template.Message);
                using (var stream = new MemoryStream(template.Data.Content))
                using (var book = new XLWorkbook(stream))
                using (var edited = new MemoryStream())
                {
                    var sheet = book.Worksheet(ExamPracticeGradeWorkbook.DataSheet);
                    Assert.That(sheet.Row(1).CellsUsed().Select(cell => cell.GetString()), Is.EqualTo(new[]
                    { "ID", "Tên tệp bài làm", "Nhận xét chi tiết", "Điểm" }));
                    var rows = sheet.RowsUsed().Skip(1).ToList();
                    Assert.That(rows.Count, Is.EqualTo(5));
                    var pairs = new List<(int, int)>();
                    foreach (var row in rows)
                    {
                        Assert.That(row.Cell(1).GetValue<int>(), Is.EqualTo(examId));
                        Assert.That(ExamPracticeGradeWorkbook.TryParseSubmissionFileName(row.Cell(2).GetString(),
                            out int attempt, out _, out int question), Is.True);
                        pairs.Add((attempt, question));
                        // Partial import: intentionally clear existing score/feedback in
                        // untouched rows. The workbook's ID/name columns remain intact.
                        row.Cell(3).Clear();
                        row.Cell(4).Clear();
                        if (attempt == importId && question == q1)
                        {
                            row.Cell(2).SetValue(downloadedName);
                            row.Cell(3).SetValue("Nhận xét tổng hợp mẫu");
                            row.Cell(4).SetValue("3,25");
                        }
                    }
                    Assert.That(pairs, Is.EquivalentTo(new[]
                    { (importId, q1), (importId, q2), (manualId, q1), (missingId, q2), (gradedId, q1) }));
                    book.SaveAs(edited);
                    editedWorkbook = edited.ToArray();
                }
                using (var stream = new MemoryStream(editedWorkbook))
                {
                    var preview = await service.PreviewImportAsync(examId, stream, teacher);
                    Assert.That(preview.IsSuccess, Is.True, preview.Message);
                    Assert.That(preview.Data.ValidCount, Is.EqualTo(1));
                    Assert.That(preview.Data.SkippedCount, Is.EqualTo(4));
                    Assert.That(preview.Data.ErrorCount, Is.Zero);
                    Assert.That(preview.Data.OverwriteCount, Is.Zero);
                    var row = preview.Data.Rows.Single(r => r.Status == "Valid");
                    Assert.That((row.AttemptId, row.QuestionId), Is.EqualTo(((int?)importId, (int?)q1)));
                    Assert.That(row.NewScore, Is.EqualTo(3.25m));
                    Assert.That(row.Feedback, Is.EqualTo("Nhận xét tổng hợp mẫu"));
                }
            }
            Assert.That(await ReadState(cs, ids), Is.EqualTo(initial), "queue/ZIP/template/preview must preserve stored grading state");

            using (var db = Open(cs))
            using (var stream = new MemoryStream(editedWorkbook))
            {
                var service = new ExamPracticeGradeImportService(db, Workflow(db));
                var commit = await service.CommitImportAsync(examId, stream, teacher);
                Assert.That(commit.IsSuccess, Is.True, commit.Message);
                Assert.That(commit.Data.AppliedCount, Is.EqualTo(1));
                Assert.That(commit.Data.OverwrittenCount, Is.Zero);
                Assert.That(commit.Data.ErrorCount, Is.Zero);
                Assert.That(commit.Data.SkippedCount, Is.EqualTo(4));
            }
            await AssertGrades(cs, teacher.UserId, importId, q1, 3.25m, "Nhận xét tổng hợp mẫu", 4.5m);
            await AssertUnchangedOtherRows(cs, ids, initial, importId, q1);
            var afterImport = await ReadState(cs, ids);

            using (var db = Open(cs))
            {
                var workflow = Workflow(db);
                await AssertQueue(workflow, teacher, examId, classId, manualId, missingId);
                var zip = new ExamSubmissionZipService(db, provider);
                ReadPendingArchive(await zip.BuildPendingAsync(workflow, examId, classId, teacher, null),
                    new Dictionary<(int, int), byte[]> { [(manualId, q1)] = Green }, missingId, q2, (manualId, q1));
                var result = await workflow.GetAttemptResultAsync(manualId, teacher, false);
                Assert.That(result.IsSuccess, Is.True, result.Message);
                var navigation = result.Data.PracticeNavigation;
                Assert.That(navigation, Is.Not.Null);
                Assert.That(navigation.ClassId, Is.EqualTo(classId));
                Assert.That(navigation.NextAttemptId, Is.EqualTo(missingId));
                Assert.That(navigation.NextIsPending, Is.True);
                var returnUrl = "/TeacherDashboard/PracticalGrading?gradeLevel=6&examId=" + examId + "&classId=" + classId;
                var route = ExamPracticeNavigationViewModel.ResultRouteValues(navigation.NextAttemptId.Value, returnUrl, true);
                Assert.That(route["id"], Is.EqualTo(missingId));
                Assert.That(route["returnUrl"], Is.EqualTo(returnUrl));
                Assert.That(route["practiceOnly"], Is.True);
                var quickGrade = await workflow.GetAttemptPracticeGradeDetailsAsync(manualId, teacher);
                Assert.That(quickGrade.IsSuccess, Is.True, quickGrade.Message);
                var question = quickGrade.Data.Single();
                Assert.That(question.QuestionId, Is.EqualTo(q1));
                Assert.That(question.HasDrawing, Is.True);
                Assert.That(question.BlockReason, Is.Null);
                Assert.That(question.Score, Is.Null);
                Assert.That(question.MaxScore, Is.EqualTo(5m));
                var saved = await workflow.GradePracticeAnswerAsync(new PracticeGradeInputModel
                {
                    AttemptId = manualId, QuestionId = q1, Score = 4.125m, TeacherFeedback = "Nhận xét thủ công mẫu"
                }, teacher);
                Assert.That(saved.IsSuccess, Is.True, saved.Message);
                Assert.That(saved.Data, Is.EqualTo(4.125m));
            }
            await AssertGrades(cs, teacher.UserId, manualId, q1, 4.125m, "Nhận xét thủ công mẫu", 4.125m);
            await AssertGrades(cs, teacher.UserId, importId, q1, 3.25m, "Nhận xét tổng hợp mẫu", 4.5m);
            await AssertUnchangedOtherRows(cs, ids, afterImport, manualId, q1);
            await AssertUnchangedOtherRows(cs, ids, initial, importId, q1, manualId, q1);
            var afterManual = await ReadState(cs, ids);
            using (var db = Open(cs))
            {
                var workflow = Workflow(db);
                await AssertQueue(workflow, teacher, examId, classId, missingId);
                var next = await workflow.GetAttemptResultAsync(missingId, teacher, false);
                Assert.That(next.IsSuccess, Is.True, next.Message);
                Assert.That(next.Data.AttemptId, Is.EqualTo(missingId));
                Assert.That(next.Data.PendingManualCount, Is.EqualTo(1));
                var zip = new ExamSubmissionZipService(db, provider);
                ReadPendingArchive(await zip.BuildPendingAsync(workflow, examId, classId, teacher, null),
                    new Dictionary<(int, int), byte[]>(), missingId, q2, null);
            }
            Assert.That(await ReadState(cs, ids), Is.EqualTo(afterManual));
            Assert.That(providerCalls, Is.Zero);
            TestContext.Progress.WriteLine("Manual grading acceptance: pending queue 3 -> 2 -> 1; exact pending ZIP files + missing pair, 4-column partial import 1 applied/4 skipped, quick-grade + next, unchanged untouched rows, zero Drive calls.");
        }

        private static async Task AssertQueue(ExamWorkflowService workflow, UserSessionModel teacher, int exam, int cls, params int[] expected)
        {
            var result = await workflow.GetPracticalGradingQueueAsync(teacher, (int)GradeLevel.Grade6, exam, cls);
            Assert.That(result.IsSuccess, Is.True, result.Message);
            var queue = result.Data;
            Assert.That(queue.GradeLevel, Is.EqualTo((int)GradeLevel.Grade6));
            Assert.That(queue.ExamId, Is.EqualTo(exam));
            Assert.That(queue.ClassId, Is.EqualTo(cls));
            Assert.That(queue.Attempts.Select(a => a.AttemptId), Is.EqualTo(expected));
            Assert.That(queue.Attempts.All(a => a.ClassId == cls && a.PendingPracticeCount == 1), Is.True);
            Assert.That(queue.Exams.Single(e => e.ExamId == exam).PendingAttemptCount, Is.EqualTo(expected.Length));
        }

        private static string ReadPendingArchive(model_Result<ExamDrawingZipService.Download> download,
            Dictionary<(int, int), byte[]> expected, int missingId, int missingQuestion, (int, int)? requestedName)
        {
            Assert.That(download.IsSuccess, Is.True, download.Message);
            Assert.That(download.Data, Is.Not.Null);
            Assert.That(download.Data.FileName, Does.EndWith("_ChuaCham.zip"));
            string foundName = null;
            using (var content = download.Data.Content)
            using (var zip = new ZipArchive(content, ZipArchiveMode.Read))
            {
                Assert.That(zip.Entries.Count, Is.EqualTo(expected.Count + 1));
                var files = zip.Entries.Where(e => e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.That(files.Count, Is.EqualTo(expected.Count));
                var pairs = new List<(int, int)>();
                foreach (var file in files)
                {
                    Assert.That(ExamPracticeGradeWorkbook.TryParseSubmissionFileName(file.Name, out int attempt, out _, out int question), Is.True);
                    var pair = (attempt, question); pairs.Add(pair);
                    Assert.That(expected.ContainsKey(pair), Is.True);
                    using (var data = file.Open())
                    using (var copied = new MemoryStream())
                    {
                        data.CopyTo(copied);
                        Assert.That(copied.ToArray(), Is.EqualTo(expected[pair]));
                    }
                    if (requestedName.HasValue && pair.Equals(requestedName.Value)) foundName = file.Name;
                }
                Assert.That(pairs, Is.EquivalentTo(expected.Keys));
                var missingEntry = zip.GetEntry("THIEU_TEP.txt");
                Assert.That(missingEntry, Is.Not.Null);
                using (var manifest = new StreamReader(missingEntry.Open()))
                {
                    var line = manifest.ReadLine();
                    Assert.That(line, Is.Not.Null);
                    Assert.That(line, Does.Contain(" — "));
                    var name = line.Split(new[] { " — " }, StringSplitOptions.None)[0];
                    Assert.That(ExamPracticeGradeWorkbook.TryParseSubmissionFileName(name, out int attempt, out _, out int question), Is.True);
                    Assert.That((attempt, question), Is.EqualTo((missingId, missingQuestion)));
                    Assert.That(manifest.ReadLine(), Is.Null);
                }
            }
            if (requestedName.HasValue) Assert.That(foundName, Is.Not.Null);
            return foundName;
        }

        private sealed class State
        {
            public Dictionary<(int, int), string> Answers { get; set; }
            public Dictionary<int, decimal> Totals { get; set; }
            public string Artifacts { get; set; }
            public string AttemptState { get; set; }

            public override bool Equals(object value)
            {
                var other = value as State;
                return other != null && Answers.Count == other.Answers.Count &&
                    Answers.All(x => other.Answers.TryGetValue(x.Key, out string row) && x.Value == row) &&
                    Totals.Count == other.Totals.Count && Totals.All(x => other.Totals.TryGetValue(x.Key, out decimal total) && x.Value == total) &&
                    Artifacts == other.Artifacts && AttemptState == other.AttemptState;
            }
            public override int GetHashCode() => Answers.Count;
        }

        private static async Task<State> ReadState(string cs, int[] ids)
        {
            using (var db = Open(cs))
            {
                var answers = await db.ExamAttemptAnswers.AsNoTracking().Where(a => ids.Contains(a.AttemptId))
                    .OrderBy(a => a.Id).Select(a => new
                    {
                        a.AttemptId, a.QuestionId, a.EarnedScore, a.ManualGradedAt, a.ManualGradedByUserId,
                        a.TeacherFeedback, a.AnswerRevision, a.StudentAnswerJson, a.IsCorrect, a.MaxScoreAtStart
                    }).ToListAsync();
                var totals = await db.ExamAttempts.AsNoTracking().Where(a => ids.Contains(a.Id))
                    .OrderBy(a => a.Id).Select(a => new { a.Id, a.TotalScore, a.Status, a.SubmitTime, a.VoidedAtUtc, a.TeacherGradedAt }).ToListAsync();
                var artifacts = await db.ExamPracticeArtifacts.AsNoTracking().Where(a => ids.Contains(a.AttemptId))
                    .OrderBy(a => a.Id).Select(a => new { a.Id, a.AttemptId, a.QuestionId, a.Content, a.ContentType, a.CapturedAt }).ToListAsync();
                return new State
                {
                    Answers = answers.ToDictionary(a => (a.AttemptId, a.QuestionId), a => JsonConvert.SerializeObject(a)),
                    Totals = totals.ToDictionary(a => a.Id, a => a.TotalScore),
                    Artifacts = JsonConvert.SerializeObject(artifacts),
                    AttemptState = JsonConvert.SerializeObject(totals.Select(a => new { a.Id, a.Status, a.SubmitTime, a.VoidedAtUtc, a.TeacherGradedAt }))
                };
            }
        }

        private static async Task AssertUnchangedOtherRows(string cs, int[] ids, State initial, params int[] changed)
        {
            var pairs = Enumerable.Range(0, changed.Length / 2).Select(i => (changed[i * 2], changed[i * 2 + 1])).ToArray();
            var current = await ReadState(cs, ids);
            Assert.That(current.Answers.Keys, Is.EquivalentTo(initial.Answers.Keys));
            Assert.That(current.Totals.Keys, Is.EquivalentTo(initial.Totals.Keys));
            Assert.That(initial.Answers.Where(a => !pairs.Contains(a.Key)).All(a => current.Answers[a.Key] == a.Value), Is.True);
            Assert.That(initial.Totals.Where(a => !pairs.Any(p => p.Item1 == a.Key)).All(a => current.Totals[a.Key] == a.Value), Is.True);
            Assert.That(current.Artifacts, Is.EqualTo(initial.Artifacts));
            Assert.That(current.AttemptState, Is.EqualTo(initial.AttemptState));
        }

        private static async Task AssertGrades(string cs, int teacher, int attempt, int question, decimal score, string feedback, decimal total)
        {
            using (var db = Open(cs))
            {
                var row = await db.ExamAttemptAnswers.AsNoTracking().SingleAsync(a => a.AttemptId == attempt && a.QuestionId == question);
                Assert.That(row.EarnedScore, Is.EqualTo(score));
                Assert.That(row.ManualGradedAt.HasValue, Is.True);
                Assert.That(row.ManualGradedByUserId, Is.EqualTo(teacher));
                Assert.That(row.TeacherFeedback, Is.EqualTo(feedback));
                Assert.That(row.AnswerRevision, Is.EqualTo(2L));
                Assert.That(row.StudentAnswerJson, Is.EqualTo("{}"));
                Assert.That(await db.ExamAttempts.Where(a => a.Id == attempt).Select(a => a.TotalScore).SingleAsync(), Is.EqualTo(total));
            }
        }

        private static ItExamDbContext Open(string cs)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = cs;
            return db;
        }
        private static ExamWorkflowService Workflow(ItExamDbContext db)
            => new ExamWorkflowService(db, new AuthVerificationService(db, new SessionHelper()), new QuestionStrategyFactory());
        private static SchoolClass Class(int school, string name) => new SchoolClass
        { SchoolId = school, ClassName = name, Grade = GradeLevel.Grade6, SchoolYear = "2026-2027", IsActive = true };
        private static AppUser Student(SchoolClass cls, string name) => new AppUser
        {
            SchoolId = cls.SchoolId, ClassId = cls.Id, Role = UserRole.Student, FullName = name,
            Username = "g3.manual." + name.Split(' ')[0], Email = "g3.manual." + name.Split(' ')[0] + "@example.test"
        };
        private static Question Question(int school, int subject, int teacher, string title) => new Question
        {
            SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6,
            QuestionType = QuestionType.CloudPractice, ContentHtml = title,
            OptionsJson = "{\"appType\":" + (int)WorkspaceAppType.DrawIO + "}", AnswerKeyJson = "{}"
        };
        private static ExamAttempt Attempt(int exam, AppUser student, DateTime submitted, decimal total = 0m) => new ExamAttempt
        {
            ExamId = exam, StudentId = student.Id, ClassId = student.ClassId, StartTime = submitted.AddMinutes(-5),
            ExpiresAt = submitted, SubmitTime = submitted, Status = ExamAttemptStatus.Submitted, TotalScore = total
        };
        private static ExamAttemptAnswer Answer(ExamAttempt attempt, Question question, decimal? prior = null, int? grader = null) => new ExamAttemptAnswer
        {
            AttemptId = attempt.Id, QuestionId = question.Id, MaxScoreAtStart = 5m, RequiresManualGrading = true,
            QuestionTypeAtStart = question.QuestionType, ScoringRuleAtStart = question.ScoringRule, ContentHtmlAtStart = question.ContentHtml,
            OptionsJsonAtStart = question.OptionsJson, AnswerKeyJsonAtStart = question.AnswerKeyJson,
            EarnedScore = prior ?? 0m, ManualGradedAt = prior.HasValue ? DateTime.Now : (DateTime?)null,
            ManualGradedByUserId = grader, TeacherFeedback = prior.HasValue ? "Prior synthetic grade" : null,
            StudentAnswerJson = "{}", AnswerRevision = 2
        };
        private static ExamPracticeArtifact Drawing(ExamAttempt attempt, int question, int school, byte[] png) => new ExamPracticeArtifact
        {
            AttemptId = attempt.Id, QuestionId = question, SchoolId = school, StudentId = attempt.StudentId,
            AppType = WorkspaceAppType.DrawIO, Content = png, ContentType = "image/png", CapturedAt = attempt.SubmitTime
        };
    }
}
