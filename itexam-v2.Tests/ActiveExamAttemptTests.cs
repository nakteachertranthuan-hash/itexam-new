using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class ActiveExamAttemptTests
    {
        [Test]
        public void FilteredIndexMigrationKeepsTheEfModelSnapshot()
        {
            var latest = (IMigrationMetadata)new EnforceUniqueActiveExamAttempt();
            var previous = (IMigrationMetadata)new AddUploadedStarterTemplates();
            Assert.That(latest.Target, Is.Not.Empty);
            Assert.That(latest.Target, Is.EqualTo(previous.Target));
        }

        [Test]
        public async Task ResultPolicyAndAnswerRevisionMigrationSupportsUpgradeAndRollback()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_MIGRATION_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_MIGRATION_TEST_SQL for a fresh private LocalDB database.");

            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Migration_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);

            const string previous = "202612240243030_AddExamFocusMonitoring";
            const string latest = "202612250000000_AddExamResultPolicyAndAnswerRevision";
            var migrator = new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            });

            const string legacyPayload = "{\"selectedId\":\"A\"}";
            int legacyExamId, legacyAnswerId, legacyArtifactId;
            migrator.Update();
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
            using (var db = OpenContext(sql.ConnectionString))
            {
                Assert.That(db.Database.CompatibleWithModel(true), Is.True, "Latest EF model must match migration history.");
                var exam = db.Exams.Where(e => e.ExamQuestions.Any()).OrderBy(e => e.Id).First();
                legacyExamId = exam.Id;
                var questionId = db.ExamQuestions.Where(q => q.ExamId == exam.Id).OrderBy(q => q.OrderIndex).Select(q => q.QuestionId).First();
                var student = db.Users.Single(u => u.Username == "hs_khoi6");
                var attempt = new ExamAttempt
                {
                    ExamId = exam.Id, StudentId = student.Id, ClassId = student.ClassId,
                    ExpiresAt = DateTime.Now.AddMinutes(15), Status = ExamAttemptStatus.Submitted, SubmitTime = DateTime.Now
                };
                db.ExamAttempts.Add(attempt);
                db.SaveChanges();
                var answer = new ExamAttemptAnswer
                {
                    AttemptId = attempt.Id, QuestionId = questionId, StudentAnswerJson = legacyPayload,
                    AnswerRevision = 7, IsFlagged = true, EarnedScore = 1m, MaxScoreAtStart = 2m
                };
                db.ExamAttemptAnswers.Add(answer);
                db.SaveChanges();
                legacyAnswerId = answer.Id;
                Assert.That(db.ExamAttemptAnswers.Single(a => a.Id == legacyAnswerId).AnswerRevision, Is.EqualTo(7L));
                var artifact = new ExamPracticeArtifact { AttemptId = attempt.Id, QuestionId = questionId,
                    StudentId = student.Id, SchoolId = exam.SchoolId ?? student.SchoolId.Value, AppType = WorkspaceAppType.GoogleDocs,
                    CapturedAt = DateTime.Now, DriveVerifiedAtUtc = DateTime.UtcNow, DriveLockedAt = DateTime.Now,
                    SubmittedViewerVerifiedAtUtc = DateTime.UtcNow, SubmittedViewerError = "synthetic publication state" };
                db.ExamPracticeArtifacts.Add(artifact);
                db.SaveChanges();
                legacyArtifactId = artifact.Id;
                db.ExamPracticeCaptureJobs.Add(new ExamPracticeCaptureJob
                    { ArtifactId = artifact.Id, CaptureRequested = true, PublicationAttempts = 3, PublicationOnly = true });
                db.SaveChanges();
            }
            migrator.Update(previous);
            using (var conn = new SqlConnection(sql.ConnectionString))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "SELECT CASE WHEN COL_LENGTH('dbo.Exams','AllowStudentViewResult') IS NULL AND COL_LENGTH('dbo.ExamAttemptAnswers','AnswerRevision') IS NULL THEN 1 ELSE 0 END";
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(1));
                }
            }

            migrator.Update(latest);
            using (var conn = new SqlConnection(sql.ConnectionString))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "SELECT CASE WHEN COL_LENGTH('dbo.ExamPracticeArtifacts','SubmittedViewerVerifiedAtUtc') IS NULL AND COL_LENGTH('dbo.ExamPracticeArtifacts','SubmittedViewerError') IS NULL AND COL_LENGTH('dbo.ExamPracticeCaptureJobs','PublicationAttempts') IS NULL AND COL_LENGTH('dbo.ExamPracticeCaptureJobs','PublicationOnly') IS NULL THEN 1 ELSE 0 END";
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(1));
                }
            }
            // The Phase1 state is tested above. Upgrade all additive follow-on migrations before
            // opening a DbContext built for the current model.
            migrator.Update();
            using (var db = OpenContext(sql.ConnectionString))
            {
                Assert.That(db.Database.CompatibleWithModel(true), Is.True);
                Assert.That(db.Exams.Any(), Is.True);
                Assert.That(db.Exams.All(e => e.AllowStudentViewResult), Is.True, "Pre-existing exams retain disclosure.");
                var migrated = db.ExamAttemptAnswers.Single(a => a.Id == legacyAnswerId);
                Assert.That(migrated.AnswerRevision, Is.Zero);
                Assert.That(migrated.StudentAnswerJson, Is.EqualTo(legacyPayload));
                Assert.That(migrated.IsFlagged, Is.True);
                Assert.That(migrated.EarnedScore, Is.EqualTo(1m));
                Assert.That(db.ExamAttemptAnswers.All(a => a.AnswerRevision == 0), Is.True);
                Assert.That(new Exam().AllowStudentViewResult, Is.False);
                var migratedArtifact = db.ExamPracticeArtifacts.Single(a => a.Id == legacyArtifactId);
                Assert.That(migratedArtifact.CapturedAt, Is.Not.Null);
                Assert.That(migratedArtifact.DriveVerifiedAtUtc, Is.Not.Null);
                Assert.That(migratedArtifact.SubmittedViewerVerifiedAtUtc, Is.Null);
                Assert.That(migratedArtifact.SubmittedViewerError, Is.Null);
                var migratedJob = db.ExamPracticeCaptureJobs.Single(j => j.ArtifactId == legacyArtifactId);
                Assert.That(migratedJob.CaptureRequested, Is.True);
                Assert.That(migratedJob.PublicationAttempts, Is.Zero);
                Assert.That(migratedJob.PublicationOnly, Is.False);
            }
            int newExamId;
            using (var conn = new SqlConnection(sql.ConnectionString))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    // Exercise the actual SQL DEFAULT by omitting AllowStudentViewResult, as loadtest/seed.py does.
                    command.CommandText = @"INSERT dbo.Exams (Grade,Title,DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,IsPublished,CreatedByUserId,CreatedAt,SchoolId,SubjectId)
OUTPUT INSERTED.Id SELECT Grade,N'Migration default fixture',DurationMinutes,MaxAttempts,ShuffleQuestions,ShuffleOptions,0,CreatedByUserId,GETDATE(),SchoolId,SubjectId FROM dbo.Exams WHERE Id = @examId";
                    command.Parameters.AddWithValue("@examId", legacyExamId);
                    newExamId = (int)command.ExecuteScalar();
                }
            }
            using (var db = OpenContext(sql.ConnectionString))
            {
                Assert.That(db.Exams.Single(e => e.Id == newExamId).AllowStudentViewResult, Is.False);
            }
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
            // No teacher request: the independent worker processes expired attempts with fresh
            // contexts. A synthetic failing first row must not prevent a later healthy row, and
            // two independent finalizers of the same remaining row produce exactly one result.
            await AssertIndependentExpiryWorkerAsync(sql.ConnectionString, legacyExamId, newExamId);
        }

        private static async Task AssertIndependentExpiryWorkerAsync(string cs, int examA, int examB)
        {
            int first, second;
            DateTime now = DateTime.Now, expires = now.AddMinutes(-1);
            using (var db = OpenContext(cs))
            {
                var student = db.Users.Single(u => u.Username == "hs_khoi6");
                var exam1 = db.Exams.Single(e => e.Id == examA);
                var exam2 = db.Exams.Single(e => e.Id == examB);
                exam1.SchoolId = student.SchoolId;
                exam2.SchoolId = student.SchoolId;
                var a = new ExamAttempt { ExamId = examA, StudentId = student.Id, ClassId = student.ClassId,
                    Status = ExamAttemptStatus.Doing, ExpiresAt = expires, StartTime = expires.AddMinutes(-5) };
                var b = new ExamAttempt { ExamId = examB, StudentId = student.Id, ClassId = student.ClassId,
                    Status = ExamAttemptStatus.Doing, ExpiresAt = expires, StartTime = expires.AddMinutes(-5) };
                db.ExamAttempts.Add(a);
                db.ExamAttempts.Add(b);
                await db.SaveChangesAsync();
                first = a.Id; second = b.Id;
            }
            int openings = 0;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var cursor = await ExamExpiryBackgroundWorker.SweepBatchAsync(() =>
            {
                if (++openings == 2) throw new InvalidOperationException("synthetic poisoned work item");
                return OpenContext(cs);
            }, 0, now, CancellationToken.None);
            Assert.That(cursor, Is.EqualTo(second));
            using (var db = OpenContext(cs))
            {
                Assert.That(db.ExamAttempts.Single(a => a.Id == first).Status, Is.EqualTo(ExamAttemptStatus.Doing));
                var healthy = db.ExamAttempts.Single(a => a.Id == second);
                Assert.That(healthy.Status, Is.EqualTo(ExamAttemptStatus.TimeoutSubmitted));
                Assert.That((healthy.SubmitTime.Value - expires).Duration(), Is.LessThan(TimeSpan.FromMilliseconds(5)));
            }
            TestContext.Progress.WriteLine("G2 isolated expiry batch (one poisoned + one healthy) elapsed ms: " + elapsed.ElapsedMilliseconds);
            Assert.That(await ExamExpiryBackgroundWorker.SweepBatchAsync(() => OpenContext(cs), cursor, now, CancellationToken.None), Is.Zero);
            async Task<bool> FinalizeOne()
            {
                using (var db = OpenContext(cs))
                {
                    var service = new ExamWorkflowService(db,
                        new AuthVerificationService(db, new itexam_v2.Helpers.Session.SessionHelper()), new QuestionStrategyFactory());
                    return await service.FinalizeExpiredAttemptAsync(first, CancellationToken.None);
                }
            }
            var finalized = await Task.WhenAll(FinalizeOne(), FinalizeOne());
            Assert.That(finalized.Count(x => x), Is.EqualTo(1));
            using (var db = OpenContext(cs))
            {
                Assert.That(db.ExamAttempts.Single(a => a.Id == first).Status, Is.EqualTo(ExamAttemptStatus.TimeoutSubmitted));
                var schoolless = db.Exams.Single(e => e.Id == examB);
                schoolless.SchoolId = null;
                var student = db.Users.Single(u => u.Username == "hs_khoi6");
                var unresolved = new ExamAttempt { ExamId = examB, StudentId = student.Id, ClassId = student.ClassId,
                    Status = ExamAttemptStatus.Doing, ExpiresAt = expires };
                db.ExamAttempts.Add(unresolved);
                await db.SaveChangesAsync();
                var service = new ExamWorkflowService(db,
                    new AuthVerificationService(db, new itexam_v2.Helpers.Session.SessionHelper()), new QuestionStrategyFactory());
                Assert.That(await service.FinalizeExpiredAttemptAsync(unresolved.Id, CancellationToken.None), Is.False);
                Assert.That(unresolved.Status, Is.EqualTo(ExamAttemptStatus.Doing));
                Assert.That(unresolved.SubmitTime, Is.Null);
            }
        }

        [Test]
        public async Task ConcurrentStartsResumeOneAttemptOnSeparateSqlConnections()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for a fresh local SQL Server database.");

            var sql = new SqlConnectionStringBuilder(configured);
            // Allow only an explicit private LocalDB instance or a numeric loopback TCP port.
            bool isPrivateLocalDb = string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity;
            bool isLoopback = sql.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal)
                && int.TryParse(sql.DataSource.Substring("127.0.0.1,".Length), out int port)
                && port > 0 && port <= 65535;
            Assert.That(isPrivateLocalDb || isLoopback, Is.True, "SQL test database must be local.");
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            string connectionString = sql.ConnectionString;

            var migrations = new Configuration { TargetDatabase = new DbConnectionInfo(connectionString, "System.Data.SqlClient") };
            new DbMigrator(migrations).Update();

            var student = new UserSessionModel { Role = UserRole.Student, Grade = GradeLevel.Grade6 };
            int examId;
            using (var db = OpenContext(connectionString))
            {
                var account = db.Users.Single(u => u.Username == "hs_khoi6");
                student.UserId = account.Id;
                student.SchoolId = account.SchoolId;
                student.ClassId = account.ClassId;
                var question = new Question
                {
                    Grade = GradeLevel.Grade6, SchoolId = account.SchoolId, CreatedByUserId = account.Id,
                    QuestionType = QuestionType.SingleChoice, ContentHtml = "<p>Race fixture</p>",
                    OptionsJson = "{\"options\":[{\"id\":\"A\",\"text\":\"Yes\"}]}",
                    AnswerKeyJson = "{\"selectedId\":\"A\"}"
                };
                var exam = new Exam
                {
                    Title = "Race fixture", Grade = GradeLevel.Grade6, IsPublished = true, MaxAttempts = 2,
                    AccessCode = "fixture", SchoolId = account.SchoolId, CreatedByUserId = account.Id
                };
                exam.ExamQuestions.Add(new ExamQuestion { Question = question, Score = 0.125m, OrderIndex = 1 });
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                examId = exam.Id;
            }

            using (var first = OpenContext(connectionString))
            using (var second = OpenContext(connectionString))
            using (var barrier = new InitialAttemptReadBarrier(first, second))
            {
                DbInterception.Add(barrier);
                try
                {
                    var results = await Task.WhenAll(
                        Task.Run(() => Service(first, student).StartOrResumeAttemptAsync(examId, "fixture")),
                        Task.Run(() => Service(second, student).StartOrResumeAttemptAsync(examId, "fixture")));

                    Assert.That(barrier.Connections.Count, Is.EqualTo(2), "Both initial reads must finish before either creates an attempt.");
                    Assert.That(results.Select(result => result.IsSuccess), Is.All.True,
                        string.Join(" / ", results.Select(result => result.Message)));
                    Assert.That(results[0].Data.AttemptId, Is.EqualTo(results[1].Data.AttemptId));
                    using (var verification = OpenContext(connectionString))
                    {
                        var attempt = verification.ExamAttempts.Include(a => a.Answers).Single(a => a.ExamId == examId);
                        Assert.That(attempt.Id, Is.EqualTo(results[0].Data.AttemptId));
                        Assert.That(attempt.Status, Is.EqualTo(ExamAttemptStatus.Doing));
                        Assert.That(attempt.Answers.Count, Is.EqualTo(1));
                        Assert.That(attempt.Answers.Single().MaxScoreAtStart, Is.EqualTo(0.125m));
                        Assert.That(verification.ExamQuestions.Single(q => q.ExamId == examId).Score, Is.EqualTo(0.125m));
                    }
                }
                finally
                {
                    DbInterception.Remove(barrier);
                }
            }

            using (var db = OpenContext(connectionString))
            {
                var duplicate = new ExamAttempt
                {
                    ExamId = examId, StudentId = student.UserId, AttemptNumber = 2,
                    ExpiresAt = DateTime.Now.AddMinutes(45), Status = ExamAttemptStatus.Doing
                };
                db.ExamAttempts.Add(duplicate);
                var error = Assert.ThrowsAsync<DbUpdateException>(async () => await db.SaveChangesAsync());
                var sqlError = error.GetBaseException() as SqlException;
                Assert.That(sqlError?.Number, Is.EqualTo(2601));
                Assert.That(sqlError.Message, Does.Contain("UX_ExamAttempts_Active_ExamId_StudentId"));
            }

            int attemptId;
            int questionId;
            using (var db = OpenContext(connectionString))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.ExamId == examId);
                attemptId = attempt.Id;
                questionId = attempt.Answers.Single().QuestionId;
                Assert.That(attempt.Answers.Single().AnswerRevision, Is.Zero);
            }
            const string optionA = "{\"selectedId\":\"A\"}";
            const string optionB = "{\"selectedId\":\"B\"}";
            Func<long?, string, SaveAnswerInputModel> answerInput = (revision, payload) => new SaveAnswerInputModel
            {
                AttemptId = attemptId, QuestionId = questionId, StudentAnswerJson = payload,
                ExpectedAnswerRevision = revision
            };
            string committed;
            string stale;
            using (var first = OpenContext(connectionString))
            using (var second = OpenContext(connectionString))
            {
                var responses = await Task.WhenAll(
                    Task.Run(() => Service(first, student).SaveSingleAnswerAsync(answerInput(0, optionA))),
                    Task.Run(() => Service(second, student).SaveSingleAnswerAsync(answerInput(0, optionB))));
                Assert.That(responses.Count(r => r.IsSuccess), Is.EqualTo(1));
                Assert.That(responses.Single(r => !r.IsSuccess).Data, Is.EqualTo("conflict"));
                Assert.That(responses.Single(r => r.IsSuccess).Data, Is.EqualTo("1"));
                committed = responses[0].IsSuccess ? optionA : optionB;
                stale = responses[0].IsSuccess ? optionB : optionA;
            }
            using (var db = OpenContext(connectionString))
            {
                var replay = await Service(db, student).SaveSingleAnswerAsync(answerInput(0, committed));
                Assert.That(replay.IsSuccess, Is.True, replay.Message);
                Assert.That(replay.Data, Is.EqualTo("1"));

                var toggle = await Service(db, student).ToggleFlagQuestionAsync(new ToggleFlagQuestionInputModel
                {
                    AttemptId = attemptId, QuestionId = questionId, IsFlagged = true
                });
                Assert.That(toggle.IsSuccess, Is.True, toggle.Message);
            }
            using (var db = OpenContext(connectionString))
            {
                var response = await Service(db, student).SubmitAndGradeExamAsync(new SubmitExamInputModel
                {
                    AttemptId = attemptId,
                    FinalAnswers = new System.Collections.Generic.List<SaveAnswerInputModel> { answerInput(0, stale) }
                });
                Assert.That(response.IsSuccess, Is.False, "A stale manual submission must not grade or overwrite the current answer.");
            }
            using (var db = OpenContext(connectionString))
            {
                var latest = db.ExamAttemptAnswers.Single(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                Assert.That(latest.StudentAnswerJson, Is.EqualTo(committed));
                Assert.That(latest.AnswerRevision, Is.EqualTo(1));
                Assert.That(latest.IsFlagged, Is.True);
                Assert.That(db.ExamAttempts.Single(a => a.Id == attemptId).Status, Is.EqualTo(ExamAttemptStatus.Doing));
            }

            using (var db = OpenContext(connectionString))
            {
                var first = db.ExamAttempts.Include(a => a.Answers).Single(a => a.ExamId == examId);
                var resumed = await Service(db, student).StartOrResumeAttemptAsync(examId, resumeOnly: true);
                Assert.That(resumed.IsSuccess, Is.True, resumed.Message);
                Assert.That(resumed.Data.AttemptId, Is.EqualTo(first.Id));
                first.Status = ExamAttemptStatus.Submitted;
                first.SubmitTime = DateTime.Now;
                first.Answers.Single().EarnedScore = 0.125m;
                first.TotalScore = 0.125m;
                await db.SaveChangesAsync();

                using (var verification = OpenContext(connectionString))
                {
                    var scored = verification.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == first.Id);
                    Assert.That(scored.Answers.Single().EarnedScore, Is.EqualTo(0.125m));
                    Assert.That(scored.TotalScore, Is.EqualTo(0.125m));
                }

                var retake = await Service(db, student).StartOrResumeAttemptAsync(examId, "fixture");
                Assert.That(retake.IsSuccess, Is.True, retake.Message);
                Assert.That(retake.Data.AttemptNumber, Is.EqualTo(2));
                var second = db.ExamAttempts.Single(a => a.Id == retake.Data.AttemptId);
                second.Status = ExamAttemptStatus.Submitted;
                second.SubmitTime = DateTime.Now;
                await db.SaveChangesAsync();

                var capped = await Service(db, student).StartOrResumeAttemptAsync(examId, "fixture");
                Assert.That(capped.IsSuccess, Is.False);
                Assert.That(db.ExamAttempts.Count(a => a.ExamId == examId), Is.EqualTo(2));
            }
        }

        [TestCase("pinned-removed", false, false)]
        [TestCase("pinned-timeout", true, false)]
        [TestCase("legacy-type", false, true)]
        [TestCase("legacy-max", true, true)]
        [TestCase("mixed", false, true)]
        public async Task SubmitPinnedOrdinaryUsesSnapshotWithoutLiveQuestionRead(string scenario, bool timeout, bool expectLiveRead)
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for a fresh private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(System.Web.Hosting.HostingEnvironment.IsHosted, Is.False, "A synthetic Drive job must never wake a live worker.");
            string connectionString = sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(connectionString, "System.Data.SqlClient") }).Update();

            bool mixed = scenario == "mixed";
            bool hidden = scenario == "pinned-removed";
            const string optionA = "{\"selectedId\":\"A\"}";
            const string optionB = "{\"selectedId\":\"B\"}";
            var student = new UserSessionModel { Role = UserRole.Student, Grade = GradeLevel.Grade6 };
            int examId, choiceId;
            int? cloudId = null;
            using (var db = OpenContext(connectionString))
            {
                var account = db.Users.Single(u => u.Username == "hs_khoi6");
                student.UserId = account.Id;
                student.SchoolId = account.SchoolId;
                student.ClassId = account.ClassId;
                var choice = new Question
                {
                    Grade = GradeLevel.Grade6, SchoolId = account.SchoolId, CreatedByUserId = account.Id,
                    QuestionType = QuestionType.SingleChoice, ContentHtml = "<p>QA choice</p>",
                    OptionsJson = "{\"options\":[{\"id\":\"A\",\"text\":\"Yes\"},{\"id\":\"B\",\"text\":\"No\"}]}",
                    AnswerKeyJson = optionA
                };
                var exam = new Exam
                {
                    Title = "QA pinned submit " + scenario + " " + Guid.NewGuid().ToString("N"),
                    Grade = GradeLevel.Grade6, IsPublished = true, MaxAttempts = 1,
                    SchoolId = account.SchoolId, CreatedByUserId = account.Id,
                    AllowStudentViewResult = !hidden, EnableFocusMonitoring = false,
                    ShuffleQuestions = false, ShuffleOptions = false
                };
                exam.ExamQuestions.Add(new ExamQuestion { Question = choice, Score = mixed ? 7m : 0.125m, OrderIndex = 1 });
                Question cloud = null;
                if (mixed)
                {
                    cloud = new Question
                    {
                        Grade = GradeLevel.Grade6, SchoolId = account.SchoolId, CreatedByUserId = account.Id,
                        QuestionType = QuestionType.CloudPractice, ContentHtml = "<p>QA practice</p>",
                        OptionsJson = "{\"appType\":1,\"templateFileId\":null}", AnswerKeyJson = "{\"rubric\":\"QA\"}"
                    };
                    exam.ExamQuestions.Add(new ExamQuestion { Question = cloud, Score = 3m, OrderIndex = 2 });
                }
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                examId = exam.Id;
                choiceId = choice.Id;
                cloudId = cloud?.Id;
            }

            int attemptId;
            using (var db = OpenContext(connectionString))
            {
                var start = await Service(db, student).StartOrResumeAttemptAsync(examId, null);
                Assert.That(start.IsSuccess, Is.True, start.Message);
                attemptId = start.Data.AttemptId;
            }
            using (var db = OpenContext(connectionString))
            {
                var saved = await Service(db, student).SaveSingleAnswerAsync(new SaveAnswerInputModel
                {
                    AttemptId = attemptId, QuestionId = choiceId, StudentAnswerJson = optionA, ExpectedAnswerRevision = 0
                });
                Assert.That(saved.IsSuccess, Is.True, saved.Message);
                Assert.That(saved.Data, Is.EqualTo("1"));
            }

            using (var db = OpenContext(connectionString))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == attemptId);
                var answer = attempt.Answers.Single(a => a.QuestionId == choiceId);
                var currentQuestion = db.Questions.Single(q => q.Id == choiceId);
                currentQuestion.AnswerKeyJson = optionB; // Only legacy type fallback must see this edit.
                var currentLink = db.ExamQuestions.Single(q => q.ExamId == examId && q.QuestionId == choiceId);
                if (scenario == "pinned-removed")
                    db.ExamQuestions.Remove(currentLink);
                if (scenario == "legacy-type")
                    answer.QuestionTypeAtStart = null;
                if (scenario == "legacy-max")
                {
                    answer.MaxScoreAtStart = null;
                    currentLink.Score = 0.250m;
                }
                if (timeout)
                    attempt.ExpiresAt = DateTime.Now.AddSeconds(-5);
                if (mixed)
                {
                    db.ExamPracticeArtifacts.Add(new ExamPracticeArtifact
                    {
                        AttemptId = attemptId, QuestionId = cloudId.Value, SchoolId = student.SchoolId.Value,
                        StudentId = student.UserId, AppType = WorkspaceAppType.GoogleDocs,
                        CloudFileId = "synthetic-only-no-network", PermissionId = "u:link:"
                    });
                }
                await db.SaveChangesAsync();
            }

            decimal expectedScore = mixed ? 7m : scenario == "legacy-type" ? 0m : scenario == "legacy-max" ? 0.250m : 0.125m;
            using (var db = OpenContext(connectionString))
            using (var reads = new SubmitReadCounter(db))
            {
                DbInterception.Add(reads);
                try
                {
                    var input = new SubmitExamInputModel { AttemptId = attemptId, IsTimeoutAutoSubmit = timeout };
                    if (timeout)
                        input.FinalAnswers = new System.Collections.Generic.List<SaveAnswerInputModel>
                        {
                            new SaveAnswerInputModel
                            {
                                AttemptId = attemptId, QuestionId = choiceId, StudentAnswerJson = optionB,
                                ExpectedAnswerRevision = 0
                            }
                        };
                    var result = await Service(db, student).SubmitAndGradeExamAsync(input);
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                    Assert.That(result.Data.AttemptId, Is.EqualTo(attemptId));
                    Assert.That(result.Data.TotalScore, Is.EqualTo(hidden ? (decimal?)null : expectedScore));
                    Assert.That(result.Data.MaxPossibleScore, Is.EqualTo(hidden || scenario == "legacy-max" ? (decimal?)null : mixed ? 10m : 0.125m));
                    Assert.That(reads.TransactionalReads, Is.GreaterThan(0), "Interceptor must have observed this actual SQL transaction.");
                    Assert.That(reads.LiveExamQuestionReads, Is.EqualTo(expectLiveRead ? 1 : 0));
                    TestContext.WriteLine("submit " + scenario + ": live exam-question SQL reads=" + reads.LiveExamQuestionReads +
                        "; transaction reader commands=" + reads.TransactionalReads);
                }
                finally { DbInterception.Remove(reads); }
            }

            using (var db = OpenContext(connectionString))
            {
                var attempt = db.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == attemptId);
                var answer = attempt.Answers.Single(a => a.QuestionId == choiceId);
                Assert.That(attempt.Status, Is.EqualTo(timeout ? ExamAttemptStatus.TimeoutSubmitted : ExamAttemptStatus.Submitted));
                Assert.That(attempt.TotalScore, Is.EqualTo(expectedScore));
                Assert.That(attempt.SubmitTime.HasValue, Is.True);
                Assert.That(answer.EarnedScore, Is.EqualTo(expectedScore));
                Assert.That(answer.IsCorrect, Is.EqualTo(expectedScore > 0));
                Assert.That(answer.StudentAnswerJson, Is.EqualTo(optionA));
                Assert.That(answer.AnswerRevision, Is.EqualTo(1), "Even timeout with stale final payload preserves the latest acknowledged answer.");
                var artifacts = db.ExamPracticeArtifacts.Where(a => a.AttemptId == attemptId);
                Assert.That(artifacts.Count(), Is.EqualTo(mixed ? 1 : 0));
                if (mixed)
                {
                    var artifact = artifacts.Single();
                    Assert.That(attempt.Answers.Single(a => a.QuestionId == cloudId.Value).RequiresManualGrading, Is.True);
                    Assert.That(db.ExamPracticeCaptureJobs.Single(j => j.ArtifactId == artifact.Id).CaptureRequested, Is.True);
                }
            }
        }

        private sealed class SubmitReadCounter : DbCommandInterceptor, IDisposable
        {
            private readonly ItExamDbContext _context;
            public int LiveExamQuestionReads { get; private set; }
            public int TransactionalReads { get; private set; }
            public SubmitReadCounter(ItExamDbContext context) { _context = context; }

            public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if (command.Transaction == null || !context.DbContexts.Any(db => db == _context))
                    return;
                TransactionalReads++;
                if (command.CommandText.Contains("[ExamQuestions]"))
                    LiveExamQuestionReads++;
            }

            public void Dispose() { }
        }

        private static ItExamDbContext OpenContext(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }

        private static ExamWorkflowService Service(ItExamDbContext db, UserSessionModel student) =>
            new ExamWorkflowService(db, new StudentAuth(student), new QuestionStrategyFactory());

        private sealed class StudentAuth : IAuthVerificationService
        {
            private readonly UserSessionModel _student;

            public StudentAuth(UserSessionModel student) { _student = student; }

            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = false, bool requireCompletedProfile = true) =>
                Task.FromResult(model_Result<UserSessionModel>.Success(_student));
        }

        private sealed class InitialAttemptReadBarrier : DbCommandInterceptor, IDisposable
        {
            private readonly ItExamDbContext _first;
            private readonly ItExamDbContext _second;
            private readonly CountdownEvent _bothRead = new CountdownEvent(2);
            public ConcurrentDictionary<DbConnection, byte> Connections { get; } = new ConcurrentDictionary<DbConnection, byte>();

            public InitialAttemptReadBarrier(ItExamDbContext first, ItExamDbContext second)
            {
                _first = first;
                _second = second;
            }

            public override void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if (context.Exception != null || command.Transaction != null ||
                    !context.DbContexts.Any(db => db == _first || db == _second) ||
                    !command.CommandText.Contains("[ExamAttempts]") || !command.CommandText.Contains("[ExamAttemptAnswers]") ||
                    !Connections.TryAdd(command.Connection, 0))
                    return;

                _bothRead.Signal();
                if (!_bothRead.Wait(TimeSpan.FromSeconds(15)))
                    throw new TimeoutException("The second connection did not reach the initial attempt lookup.");
            }

            public void Dispose() => _bothRead.Dispose();
        }
    }
}
