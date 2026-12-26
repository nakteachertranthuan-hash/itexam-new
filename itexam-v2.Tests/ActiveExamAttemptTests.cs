using System;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.Data.SqlClient;
using System.Linq;
using System.IO;
using System.Web;
using System.Web.Hosting;
using System.Web.Mvc.Async;
using System.Web.Routing;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Lessons;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Helpers;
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
            const string throttle = "202612260815000_AddLocalLoginThrottle";
            const string publication = "202612261515000_AddSubmittedViewerVerification";
            const string drawing = "202612261525000_AddPracticeDrawingUploadOutbox";
            const string journal = "202612261535000_AddPracticeWriterIntentJournal";
            const string snapshot = "202612261545000_AddWrongPracticeSnapshotIdentity";
            const string closure = "202612261555000_AddPracticeClosureIntents";
            const string import = "202612261605000_AddDurableStudentImportJobs";
            const string grade = "202612261615000_AddPracticeGradeIntents";
            const string pdf = "202612261625000_AddPracticeTopicPdfIntents";
            var migrator = new DbMigrator(new Configuration
            {
                TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient")
            });

            const string legacyPayload = "{\"selectedId\":\"A\"}";
            int legacyExamId, legacyAnswerId, legacyArtifactId, legacyProgressId;
            var ordered = migrator.GetLocalMigrations().ToArray();
            Assert.That(ordered.Length, Is.EqualTo(51));
            Assert.That(ordered.Skip(41), Is.EqualTo(new[] { latest, throttle, publication, drawing, journal, snapshot, closure, import, grade, pdf }));
            Assert.That(((IMigrationMetadata)new AddPracticeDrawingUploadOutbox()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddSubmittedViewerVerification()).Target), "Raw 45 must preserve model44.");
            Assert.That(((IMigrationMetadata)new AddPracticeWriterIntentJournal()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddPracticeDrawingUploadOutbox()).Target), "Raw 46 must preserve model45.");
            Assert.That(((IMigrationMetadata)new AddPracticeClosureIntents()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddWrongPracticeSnapshotIdentity()).Target), "Raw48 must preserve model47.");
            Assert.That(((IMigrationMetadata)new AddDurableStudentImportJobs()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddPracticeClosureIntents()).Target), "Raw49 must preserve model48.");
            Assert.That(((IMigrationMetadata)new AddPracticeGradeIntents()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddDurableStudentImportJobs()).Target), "Raw50 must preserve model49.");
            Assert.That(((IMigrationMetadata)new AddPracticeTopicPdfIntents()).Target,
                Is.EqualTo(((IMigrationMetadata)new AddPracticeGradeIntents()).Target), "Raw51 must preserve model50.");
            migrator.Update();
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
            // Rehearse the subsequent rollback/upgrade chain at SQL Server 2016 compatibility.
            using (var conn = new SqlConnection(sql.ConnectionString))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130";
                    command.ExecuteNonQuery();
                }
            }
            AssertExactMigrationStage(sql.ConnectionString, 51, pdf, true, 4, true, true);
            AssertTopicPdfSchemaAndRollback(sql.ConnectionString, migrator, grade, pdf);
            migrator.Update(grade);
            AssertExactMigrationStage(sql.ConnectionString, 50, grade, true, 4, true, true);
            AssertGradeSchemaAndRollback(sql.ConnectionString, migrator, import, grade);
            migrator.Update(import);
            AssertExactMigrationStage(sql.ConnectionString, 49, import, true, 4, true, true);
            AssertImportLedgerSchemaAndRollback(sql.ConnectionString, migrator, closure, import);
            migrator.Update(closure);
            AssertExactMigrationStage(sql.ConnectionString, 48, closure, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, true);
            AssertClosureRollbackRequiresReconciliation(sql.ConnectionString, migrator, snapshot, closure);
            migrator.Update(journal);
            AssertExactMigrationStage(sql.ConnectionString, 46, journal, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            AssertWriterRollbackRequiresReconciliation(sql.ConnectionString, migrator, drawing, journal, snapshot, closure, import, grade, pdf);
            migrator.Update(drawing);
            AssertExactMigrationStage(sql.ConnectionString, 45, drawing, true, 4, true);
            AssertDrawingRollbackRequiresDrain(sql.ConnectionString, migrator, publication, drawing, journal, snapshot, closure, import, grade, pdf);
            migrator.Update(journal);
            AssertExactMigrationStage(sql.ConnectionString, 46, journal, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(snapshot);
            AssertExactMigrationStage(sql.ConnectionString, 47, snapshot, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, true);
            migrator.Update(closure);
            AssertExactMigrationStage(sql.ConnectionString, 48, closure, true, 4, true, true);
            migrator.Update(import);
            AssertExactMigrationStage(sql.ConnectionString, 49, import, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { grade, pdf }));
            migrator.Update(grade);
            AssertExactMigrationStage(sql.ConnectionString, 50, grade, true, 4, true, true);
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
                var progress = new StudentWrongQuestionProgress { StudentId=student.Id, QuestionId=questionId,
                    IsMastered=true, PracticeAttempts=4, CorrectPracticeCount=3, LastWrongAtUtc=DateTime.UtcNow.AddDays(-1),
                    LastPracticedAtUtc=DateTime.UtcNow, LastPracticedSnapshotAnswerId=legacyAnswerId };
                db.StudentWrongQuestionProgresses.Add(progress); db.SaveChanges(); legacyProgressId=progress.Id;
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
            // Historical Phase 1 replay remains pinned to schema 42. Raw migration 43
            // must precede model migration 44; check exact native metadata at each boundary
            // before opening a DbContext compiled for the current model.
            AssertExactMigrationStage(sql.ConnectionString, 42, latest, false, 0);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(throttle);
            AssertExactMigrationStage(sql.ConnectionString, 43, throttle, true, 0);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(publication);
            AssertExactMigrationStage(sql.ConnectionString, 44, publication, true, 4);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(drawing);
            AssertExactMigrationStage(sql.ConnectionString, 45, drawing, true, 4, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(journal);
            AssertExactMigrationStage(sql.ConnectionString, 46, journal, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            migrator.Update(snapshot);
            AssertExactMigrationStage(sql.ConnectionString, 47, snapshot, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { closure, import, grade, pdf }));
            migrator.Update(closure);
            AssertExactMigrationStage(sql.ConnectionString, 48, closure, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { import, grade, pdf }));
            migrator.Update(import);
            AssertExactMigrationStage(sql.ConnectionString, 49, import, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { grade, pdf }));
            migrator.Update(grade);
            AssertExactMigrationStage(sql.ConnectionString, 50, grade, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { pdf }));
            migrator.Update(pdf);
            AssertExactMigrationStage(sql.ConnectionString, 51, pdf, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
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
                var progress = db.StudentWrongQuestionProgresses.Single(p=>p.Id==legacyProgressId);
                Assert.That(progress.LastPracticedSnapshotAnswerId, Is.Null, "No inferred/backfilled identity on upgrade.");
                Assert.That(progress.PracticeAttempts, Is.EqualTo(4));
                Assert.That(progress.CorrectPracticeCount, Is.EqualTo(3));
                Assert.That(progress.IsMastered, Is.True, "Historical stored counter/state is not mass reset.");
                progress.LastPracticedSnapshotAnswerId=legacyAnswerId; db.SaveChanges();
            }
            migrator.Update(journal);
            AssertExactMigrationStage(sql.ConnectionString, 46, journal, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, false);
            using (var conn = new SqlConnection(sql.ConnectionString))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText="SELECT COUNT(*) FROM dbo.StudentWrongQuestionProgresses WHERE Id=@id AND PracticeAttempts=4 AND CorrectPracticeCount=3 AND IsMastered=1";
                    command.Parameters.AddWithValue("@id",legacyProgressId);
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(1), "Down47 preserves legacy row/counters.");
                }
            }
            migrator.Update(snapshot);
            AssertExactMigrationStage(sql.ConnectionString, 47, snapshot, true, 4, true, true);
            AssertSnapshotIdentityColumn(sql.ConnectionString, true);
            migrator.Update(closure);
            AssertExactMigrationStage(sql.ConnectionString, 48, closure, true, 4, true, true);
            migrator.Update(import);
            AssertExactMigrationStage(sql.ConnectionString, 49, import, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { grade, pdf }));
            migrator.Update(grade);
            AssertExactMigrationStage(sql.ConnectionString, 50, grade, true, 4, true, true);
            using (var db = OpenContext(sql.ConnectionString))
            {
                Assert.That(db.Database.CompatibleWithModel(true), Is.True);
                var progress=db.StudentWrongQuestionProgresses.Single(p=>p.Id==legacyProgressId);
                Assert.That(progress.LastPracticedSnapshotAnswerId, Is.Null);
                Assert.That(progress.PracticeAttempts, Is.EqualTo(4));
                Assert.That(progress.CorrectPracticeCount, Is.EqualTo(3));
                Assert.That(progress.IsMastered, Is.True);
            }
            TestContext.WriteLine("Private SQL migration 47 nullable snapshot identity/no FK/default/backfill, down/up preserves existing progress counters.");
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
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(new[] { pdf }));
            migrator.Update(pdf);
            AssertExactMigrationStage(sql.ConnectionString, 51, pdf, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations(), Is.Empty);
            // No teacher request: the independent worker processes expired attempts with fresh
            // contexts. A synthetic failing first row must not prevent a later healthy row, and
            // two independent finalizers of the same remaining row produce exactly one result.
            await AssertIndependentExpiryWorkerAsync(sql.ConnectionString, legacyExamId, newExamId);
        }


        // Schema51 shape proof only. Dedicated established migration catalog, then one
        // fresh uniquely owned LocalDB catalog for true concurrent budget admissions.
        private const string RelaxPdfDormantSql = @"ALTER TABLE dbo.PracticeTopicPdfIntents DROP CONSTRAINT CK_TopicPdf_Dormant;
ALTER TABLE dbo.PracticeTopicPdfBudget DROP CONSTRAINT CK_TopicPdfBudget_Dormant;";

        private static int PdfSql(SqlConnection c, SqlTransaction tx, string sql)
        {
            using(var cmd=new SqlCommand(sql,c,tx)) { cmd.CommandTimeout=180; return cmd.ExecuteNonQuery(); }
        }

        private static T PdfScalar<T>(SqlConnection c, SqlTransaction tx, string sql)
        {
            using(var cmd=new SqlCommand(sql,c,tx)) { cmd.CommandTimeout=180; return (T)cmd.ExecuteScalar(); }
        }

        private static string PdfInsert(int first, int count=1, int length=8, string priorHtml="N'prior '", string requestedHtml="N'new'")
        {
            // All identities and bytes are synthetic schema values, never a provider file.
            return $@";WITH n AS (SELECT 0 v UNION ALL SELECT v+1 FROM n WHERE v+1<{count})
INSERT dbo.PracticeTopicPdfIntents(RequestId,TopicId,SchoolId,SubjectId,ActorId,ActorSchoolId,ActorRole,ExpectedVersion,
 PriorGrade,PriorAppType,PriorTitle,PriorInstructionsHtml,PriorInstructionFileId,PriorInstructionFileName,
 PriorTemplateFileId,PriorUploadedTemplateName,PriorDurationMinutes,PriorIsPublished,PriorCreatedByUserId,PriorCreatedAt,
 RequestedGrade,RequestedTitle,RequestedDurationMinutes,RequestedInstructionsHtml,RequestedPdfName,
 Payload,PayloadLength,PayloadSha256,CreatedAtUtc,AvailableAtUtc)
SELECT NEWID(),{first}+n.v,1,1,1,1,2,0x0102030405060708,
 6,1,N'old title ',{priorHtml},'old-pdf',N'old.pdf ', 'old-template',N'template.docx ',45,1,1,'2026-12-25T18:30:00',
 7,N'new title',50,{requestedHtml},N'new.pdf',p.bytes,{length},HASHBYTES('SHA2_256',p.bytes),
 '2026-12-26T04:00:00','2026-12-26T04:00:00'
 FROM n CROSS JOIN (SELECT CONVERT(varbinary(max),REPLICATE(CAST('x' AS varchar(max)),{length})) bytes) p OPTION(MAXRECURSION 100);";
        }

        private static string PdfVerified(int first, int last) => $@"
UPDATE dbo.PracticeTopicPdfIntents SET FolderId='synthetic-folder',AllocatedFileId=CONCAT('synthetic-pdf-',TopicId),
 LeaseToken=NEWID(),LeaseUntilUtc='2026-12-26T04:05:00' WHERE TopicId BETWEEN {first} AND {last};
UPDATE dbo.PracticeTopicPdfIntents SET Attempts=1,AttemptStartedAtUtc='2026-12-26T04:00:01'
 WHERE TopicId BETWEEN {first} AND {last};
UPDATE dbo.PracticeTopicPdfIntents SET ObservedAtUtc='2026-12-26T04:00:02',
 VerifiedAtUtc='2026-12-26T04:00:03',VerifiedFileId=AllocatedFileId,VerifiedFolderId=FolderId,
 VerifiedSha256=PayloadSha256,VerifiedLength=PayloadLength,VerifiedOwnerOnly=1,
 VerifiedRequestId=RequestId,VerifiedTopicId=TopicId,VerifiedSchoolId=SchoolId,VerifiedMimeType='application/pdf',VerifiedMarkerRole='topic-instruction-pdf' WHERE TopicId BETWEEN {first} AND {last};";

        private static string PdfOrphan(int first, int last) => PdfVerified(first,last)+$@"
UPDATE dbo.PracticeTopicPdfIntents SET State=4,CompletedAtUtc='2026-12-26T04:00:04',Payload=NULL,
 AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL WHERE TopicId BETWEEN {first} AND {last};";

        private static string PdfNoEffect(int first,int last) => $@"
UPDATE dbo.PracticeTopicPdfIntents SET State=3,CompletedAtUtc='2026-12-26T04:00:04',Payload=NULL,
 AvailableAtUtc=NULL WHERE TopicId BETWEEN {first} AND {last};";

        private static void AssertPdfBudget(SqlConnection c, SqlTransaction tx, long rows,long active,long potential,long potentialBytes)
        {
            Assert.That(PdfScalar<long>(c,tx,"SELECT [RowCount] FROM dbo.PracticeTopicPdfBudget WHERE Id=1"),Is.EqualTo(rows));
            Assert.That(PdfScalar<long>(c,tx,"SELECT ActiveCount FROM dbo.PracticeTopicPdfBudget WHERE Id=1"),Is.EqualTo(active));
            Assert.That(PdfScalar<long>(c,tx,"SELECT PotentialObjects FROM dbo.PracticeTopicPdfBudget WHERE Id=1"),Is.EqualTo(potential));
            Assert.That(PdfScalar<long>(c,tx,"SELECT PotentialBytes FROM dbo.PracticeTopicPdfBudget WHERE Id=1"),Is.EqualTo(potentialBytes));
            Assert.That(PdfScalar<long>(c,tx,@"SELECT StoredBytes-COALESCE((SELECT SUM(StoredBytes) FROM dbo.PracticeTopicPdfIntents),0)
 FROM dbo.PracticeTopicPdfBudget WHERE Id=1"),Is.Zero);
        }

        private static void AssertTopicPdfSchemaAndRollback(string cs,DbMigrator migrator,string grade,string pdf)
        {
            const string topicColumns=@"SELECT CONCAT(name,'|',system_type_id,'|',max_length,'|',precision,'|',scale,'|',is_nullable)
 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.PracticeTopics') ORDER BY column_id";
            migrator.Update(grade);
            AssertExactMigrationStage(cs,50,grade,true,4,true,true);
            string[] oldColumns;
            int topicId;
            var legacy=new DateTime(2026,12,25,18,30,0,DateTimeKind.Unspecified);
            using(var db=OpenContext(cs))
            {
                oldColumns=db.Database.SqlQuery<string>(topicColumns).ToArray();
                Assert.That(oldColumns,Does.Contain("CreatedAt|61|8|23|3|0"),"Legacy datetime is copied without UTC relabel.");
                Assert.That(oldColumns.Any(c=>c.StartsWith("InstructionFileId|167|128|")&&c.EndsWith("|1")),Is.True);
                Assert.That(oldColumns.Any(c=>c.StartsWith("InstructionsHtml|231|-1|")&&c.EndsWith("|1")),Is.True);
                Assert.That(oldColumns.Any(c=>c.StartsWith("Title|231|600|")&&c.EndsWith("|0")),Is.True);
                var teacher=db.Users.First(u=>u.Username=="gv_tinhoc");
                var topic=new PracticeTopic{Title="QA topic PDF 51 ", InstructionsHtml="<p>legacy </p>",
                    InstructionFileId="synthetic-old-pdf",InstructionFileName="old.pdf ",TemplateFileId="synthetic-old-template",
                    UploadedTemplateName="old.docx ",SchoolId=teacher.SchoolId,SubjectId=db.Subjects.First().Id,
                    Grade=GradeLevel.Grade6,AppType=WorkspaceAppType.GoogleDocs,CreatedByUserId=teacher.Id,CreatedAt=legacy,
                    IsPublished=false,DefaultDurationMinutes=55};
                db.PracticeTopics.Add(topic);db.SaveChanges();topicId=topic.Id;
            }
            void OldTopic()
            {
                using(var db=OpenContext(cs))
                {
                    var p=db.PracticeTopics.Single(t=>t.Id==topicId);
                    Assert.That(p.Title,Is.EqualTo("QA topic PDF 51 "));
                    Assert.That(p.InstructionsHtml,Is.EqualTo("<p>legacy </p>"));
                    Assert.That(p.InstructionFileId,Is.EqualTo("synthetic-old-pdf"));
                    Assert.That(p.InstructionFileName,Is.EqualTo("old.pdf "));
                    Assert.That(p.TemplateFileId,Is.EqualTo("synthetic-old-template"));
                    Assert.That(p.UploadedTemplateName,Is.EqualTo("old.docx "));
                    Assert.That(p.CreatedAt,Is.EqualTo(legacy));
                    Assert.That(p.DefaultDurationMinutes,Is.EqualTo(55));
                    Assert.That(p.IsPublished,Is.False);
                }
            }
            migrator.Update(pdf);
            AssertExactMigrationStage(cs,51,pdf,true,4,true,true);
            OldTopic();
            using(var db=OpenContext(cs))
            {
                var cols=db.Database.SqlQuery<string>(topicColumns).ToArray();
                Assert.That(cols.Take(oldColumns.Length),Is.EqualTo(oldColumns));
                Assert.That(cols.Length,Is.EqualTo(oldColumns.Length+1));
                Assert.That(cols.Last(),Does.StartWith("AuthoringVersion|189|8|"));
                Assert.That(db.Database.CompatibleWithModel(true),Is.True);
                // Old EF can still insert, update and delete; raw token is generated by SQL.
                var p=db.PracticeTopics.Find(topicId);
                var token=db.Database.SqlQuery<byte[]>("SELECT AuthoringVersion FROM dbo.PracticeTopics WHERE Id=@p0",topicId).Single();
                p.Title="QA temp token";db.SaveChanges();
                var changed=db.Database.SqlQuery<byte[]>("SELECT AuthoringVersion FROM dbo.PracticeTopics WHERE Id=@p0",topicId).Single();
                Assert.That(changed,Is.Not.EqualTo(token));
                p.Title="QA topic PDF 51 ";db.SaveChanges();
                var oldEf=new PracticeTopic{Title="QA old EF PDF51 insert", CreatedByUserId=p.CreatedByUserId,SchoolId=p.SchoolId,
                    SubjectId=p.SubjectId,Grade=p.Grade,AppType=p.AppType};
                db.PracticeTopics.Add(oldEf);db.SaveChanges();
                Assert.That(db.Database.SqlQuery<byte[]>("SELECT AuthoringVersion FROM dbo.PracticeTopics WHERE Id=@p0",oldEf.Id).Single().Length,Is.EqualTo(8));
                db.PracticeTopics.Remove(oldEf);db.SaveChanges();
            }
            using(var c=new SqlConnection(cs))
            {
                c.Open();
                void Dormant()
                {
                    PdfSql(c,null,AddPracticeTopicPdfIntents.RollbackGuardSql);
                    AssertPdfBudget(c,null,0,0,0,0);
                }
                void Reject(string sql, params int[] numbers)
                {
                    var error=Assert.Throws<SqlException>(()=>PdfSql(c,null,sql));
                    Assert.That(error.Errors.Cast<SqlError>().Any(e=>numbers.Contains(e.Number)),Is.True,error.Number.ToString());
                }
                void Sandbox(Action<SqlTransaction> test)
                {
                    using(var tx=c.BeginTransaction())
                    {
                        try { PdfSql(c,tx,RelaxPdfDormantSql);test(tx); }
                        finally { if(tx.Connection!=null)tx.Rollback(); }
                    }
                    Dormant();
                }
                void Fault(string setup,string bad, params int[] numbers)
                {
                    Sandbox(tx=>{
                        if(!string.IsNullOrWhiteSpace(setup)) PdfSql(c,tx,setup);
                        var error=Assert.Throws<SqlException>(()=>PdfSql(c,tx,bad));
                        Assert.That(error.Errors.Cast<SqlError>().Any(e=>numbers.Contains(e.Number)),Is.True,error.Number.ToString());
                    });
                }
                Dormant();
                Reject(PdfInsert(1),547);
                Reject("UPDATE dbo.PracticeTopicPdfBudget SET [RowCount]=0 WHERE Id=1",51035);
                Sandbox(tx=>{
                    PdfSql(c,tx,PdfInsert(1,2));
                    AssertPdfBudget(c,tx,2,2,2,16);
                    var oldBytes=PdfScalar<long>(c,tx,"SELECT StoredBytes FROM dbo.PracticeTopicPdfBudget");
                    Assert.That(oldBytes,Is.GreaterThan(16));
                    PdfSql(c,tx,PdfVerified(1,1));
                    PdfSql(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET State=1,CompletedAtUtc='2026-12-26T04:00:04',
 AppliedAtUtc='2026-12-26T04:00:04',AppliedVersion=0x0203040506070809,Payload=NULL,
 AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL WHERE TopicId=1");
                    AssertPdfBudget(c,tx,2,1,1,8);
                    Assert.That(PdfScalar<long>(c,tx,"SELECT COUNT_BIG(*) FROM dbo.PracticeTopicPdfIntents WHERE State=1 AND VerifiedSha256=PayloadSha256 AND VerifiedLength=PayloadLength AND AppliedVersion<>ExpectedVersion"),Is.EqualTo(1L));
                    PdfSql(c,tx,@"UPDATE dbo.PracticeTopicPdfIntents SET FolderId='synthetic-folder',AllocatedFileId='synthetic-hold-2',
 LeaseToken=NEWID(),LeaseUntilUtc='2026-12-26T04:05:00' WHERE TopicId=2;
UPDATE dbo.PracticeTopicPdfIntents SET Attempts=1,AttemptStartedAtUtc='2026-12-26T04:00:01' WHERE TopicId=2;
UPDATE dbo.PracticeTopicPdfIntents SET State=2,AvailableAtUtc=NULL,LeaseToken=NULL,LeaseUntilUtc=NULL,Indeterminate=1 WHERE TopicId=2");
                    AssertPdfBudget(c,tx,2,1,1,8);
                    Assert.That(PdfScalar<long>(c,tx,"SELECT COUNT_BIG(*) FROM dbo.PracticeTopicPdfIntents WHERE State=2 AND CompletedAtUtc IS NULL AND Payload IS NOT NULL AND Indeterminate=1 AND VerifiedAtUtc IS NULL"),Is.EqualTo(1L));
                });
                Fault(PdfInsert(1),PdfInsert(1),2601,2627);
                Fault(PdfInsert(1,2),"UPDATE dbo.PracticeTopicPdfIntents SET FolderId='folder',AllocatedFileId='same' ",2601,2627);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET RequestedTitle=N'other' WHERE TopicId=1",51033);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET PriorTitle=N'old title' WHERE TopicId=1",51033);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET PriorInstructionFileId='OLD-PDF' WHERE TopicId=1",51033);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET RequestId=NEWID() WHERE TopicId=1",51032,51033);
                Fault(PdfInsert(1),"DELETE dbo.PracticeTopicPdfIntents WHERE TopicId=1",51032);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET VerifiedAtUtc='2026-12-26T04:00:02' WHERE TopicId=1",547);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET State=1,Payload=NULL,CompletedAtUtc='2026-12-26T04:00:04',AppliedAtUtc='2026-12-26T04:00:04',AppliedVersion=0x0203040506070809,AvailableAtUtc=NULL WHERE TopicId=1",547);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET PayloadSha256=0x0000000000000000000000000000000000000000000000000000000000000000 WHERE TopicId=1",547,51033);
                Fault(PdfInsert(1),"UPDATE dbo.PracticeTopicPdfIntents SET FolderId='folder',AllocatedFileId='file',Attempts=1,AttemptStartedAtUtc='2026-12-26T04:00:01',LeaseToken=NEWID(),LeaseUntilUtc='2026-12-26T04:05:00' WHERE TopicId=1",51033);
                Fault(PdfInsert(1)+PdfVerified(1,1),"UPDATE dbo.PracticeTopicPdfIntents SET VerifiedFileId='wrong' WHERE TopicId=1",547);
                Fault(PdfInsert(1)+PdfVerified(1,1),"UPDATE dbo.PracticeTopicPdfIntents SET VerifiedMarkerRole='topic-instruction-pdf ' WHERE TopicId=1",547);
                Fault(PdfInsert(1)+PdfVerified(1,1),"UPDATE dbo.PracticeTopicPdfIntents SET VerifiedRequestId=NEWID() WHERE TopicId=1",547);
                Fault(PdfInsert(1)+PdfVerified(1,1),"UPDATE dbo.PracticeTopicPdfIntents SET Indeterminate=1 WHERE TopicId=1;UPDATE dbo.PracticeTopicPdfIntents SET Indeterminate=0 WHERE TopicId=1",51033);
                Fault(PdfInsert(1)+PdfNoEffect(1,1),"UPDATE dbo.PracticeTopicPdfIntents SET CompletedAtUtc='2026-12-27T04:00:04' WHERE TopicId=1",51033);
                Fault(PdfInsert(1)+PdfNoEffect(1,1),AddPracticeTopicPdfIntents.RollbackGuardSql,51031);
                Fault("",AddPracticeTopicPdfIntents.RollbackGuardSql,51031); // missing dormant barrier alone refuses
                Fault("",PdfInsert(1,1,20971521),547);
                Fault("",PdfInsert(1,1,8,"REPLICATE(CAST(N'X' AS nvarchar(max)),4194305)"),547);
                Fault(PdfInsert(1,32),PdfInsert(33),547);
                Fault(PdfInsert(1,6,20971520),PdfInsert(7,1,20971520),547);
                // A multirow statement crossing the cap must leave no partial rows/budget.
                Fault(PdfInsert(1,31),PdfInsert(32,2),547);
                Sandbox(tx=>{
                    PdfSql(c,tx,PdfInsert(1,2)+PdfOrphan(1,2));
                    AssertPdfBudget(c,tx,2,0,2,16);
                    Assert.That(PdfScalar<long>(c,tx,"SELECT COUNT_BIG(*) FROM dbo.PracticeTopicPdfIntents WHERE State=4 AND Payload IS NULL AND AllocatedFileId IS NOT NULL"),Is.EqualTo(2L));
                    PdfSql(c,tx,PdfInsert(3)+PdfNoEffect(3,3));AssertPdfBudget(c,tx,3,0,2,16);
                });
                Fault(PdfInsert(1,32)+PdfOrphan(1,32)+PdfInsert(33,32)+PdfOrphan(33,64),PdfInsert(65),547);
                // 25 exact 20MiB owned-orphan shapes reserve 500MiB of potential remote
                // storage even though payloads are cleared; 26th must refuse, not delete.
                Sandbox(tx=>{
                    for(int id=1;id<=25;id++)PdfSql(c,tx,PdfInsert(id,1,20971520)+PdfOrphan(id,id));
                    AssertPdfBudget(c,tx,25,0,25,524288000);
                    var error=Assert.Throws<SqlException>(()=>PdfSql(c,tx,PdfInsert(26,1,20971520)));
                    Assert.That(error.Errors.Cast<SqlError>().Any(e=>e.Number==547),Is.True);
                });
                Sandbox(tx=>{
                    for(int id=1;id<=1024;id+=32)PdfSql(c,tx,PdfInsert(id,32)+PdfNoEffect(id,id+31));
                    AssertPdfBudget(c,tx,1024,0,0,0);
                    var error=Assert.Throws<SqlException>(()=>PdfSql(c,tx,PdfInsert(1025)));
                    Assert.That(error.Errors.Cast<SqlError>().Any(e=>e.Number==547),Is.True);
                });
                Dormant();
            }
            // Exact private 50→51→50→51 model and old row preservation.
            migrator.Update(grade);
            AssertExactMigrationStage(cs,50,grade,true,4,true,true); OldTopic();
            using(var db=OpenContext(cs)) Assert.That(db.Database.SqlQuery<string>(topicColumns).ToArray(),Is.EqualTo(oldColumns));
            migrator.Update(pdf);
            AssertExactMigrationStage(cs,51,pdf,true,4,true,true);OldTopic();
            using(var db=OpenContext(cs)){db.PracticeTopics.Remove(db.PracticeTopics.Find(topicId));db.SaveChanges();}
            AssertTopicPdfConcurrentBudget(cs,pdf);
            TestContext.WriteLine("Private schema51: exact rowversion old EF and 50→51→50→51 preserved; dormant trusted, all-state/immutable/rollback-only cap and history guards passed; no marker, provider or activation.");
        }

        private static void AssertTopicPdfConcurrentBudget(string sourceCs,string pdf)
        {
            // Actual two-connection test cannot see uncommitted DDL. Own a fresh,
            // uniquely named private LocalDB database, relax only its two barriers,
            // then drop that exact owned catalog even on assertion failure.
            var source=new SqlConnectionStringBuilder(sourceCs);
            Assert.That(source.DataSource,Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(source.IntegratedSecurity,Is.True);
            Assert.That(source.InitialCatalog,Does.StartWith("ITExam_Migration_"));
            Assert.That(source.AttachDBFilename,Is.Empty);Assert.That(source.FailoverPartner,Is.Empty);
            string name="ITExam_Migration_Pdf51_"+Guid.NewGuid().ToString("N");
            var master=new SqlConnectionStringBuilder(sourceCs){InitialCatalog="master",Pooling=false};
            var fixture=new SqlConnectionStringBuilder(sourceCs){InitialCatalog=name,Pooling=false};
            bool owned=false;
            using(var m=new SqlConnection(master.ConnectionString))
            {
                m.Open();
                Assert.That(PdfScalar<int>(m,null,"SELECT CONVERT(int,SERVERPROPERTY('IsLocalDB'))"),Is.EqualTo(1));
                Assert.That(PdfScalar<int>(m,null,"SELECT COUNT(*) FROM sys.databases WHERE name=N'"+name+"'"),Is.Zero);
                try
                {
                    PdfSql(m,null,"CREATE DATABASE ["+name+"]");owned=true;
                    var migration=new DbMigrator(new Configuration{TargetDatabase=new DbConnectionInfo(fixture.ConnectionString,"System.Data.SqlClient")});
                    migration.Update(pdf);
                    using(var c=new SqlConnection(fixture.ConnectionString))
                    {
                        c.Open();Assert.That(PdfScalar<string>(c,null,"SELECT DB_NAME()"),Is.EqualTo(name));
                        PdfSql(c,null,"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL=130");
                        PdfSql(c,null,AddPracticeTopicPdfIntents.RollbackGuardSql);
                        using(var tx=c.BeginTransaction()){PdfSql(c,tx,RelaxPdfDormantSql);tx.Commit();}
                        PdfSql(c,null,PdfInsert(1,31));AssertPdfBudget(c,null,31,31,31,248);
                    }
                    using(var a=new SqlConnection(fixture.ConnectionString))
                    using(var b=new SqlConnection(fixture.ConnectionString))
                    {
                        a.Open();b.Open();
                        using(var tx=a.BeginTransaction())
                        {
                            PdfSql(a,tx,PdfInsert(32));
                            var ready=new ManualResetEventSlim();
                            var competing=Task.Run(()=>{
                                ready.Set();
                                try { PdfSql(b,null,PdfInsert(33));return 0; }
                                catch(SqlException ex){return ex.Errors.Cast<SqlError>().Any(e=>e.Number==547)?547:ex.Number;}
                            });
                            Assert.That(ready.Wait(TimeSpan.FromSeconds(10)),Is.True);
                            // Once first transaction releases, second must see the new cap,
                            // not reserve from a stale count. Unique target IDs are distinct.
                            int aSpid=PdfScalar<int>(a,tx,"SELECT CONVERT(int,@@SPID)");
                            // b's connection is busy on another thread; find a request
                            // from this exact private database blocked on a's transaction.
                            var timer=System.Diagnostics.Stopwatch.StartNew();bool blocked=false;
                            while(timer.Elapsed<TimeSpan.FromSeconds(10)&&!competing.IsCompleted)
                            {
                                blocked=PdfScalar<int>(m,null,"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE database_id=DB_ID(N'"+name+"') AND blocking_session_id="+aSpid)>0;
                                if(blocked)break;
                                Thread.Sleep(50);
                            }
                            tx.Commit();
                            Assert.That(competing.GetAwaiter().GetResult(),Is.EqualTo(547));
                            Assert.That(blocked,Is.True,"Second private SQL admission genuinely waited on first reservation.");
                            ready.Dispose();
                        }
                        AssertPdfBudget(a,null,32,32,32,256);
                        Assert.That(PdfScalar<long>(a,null,"SELECT COUNT_BIG(*) FROM dbo.PracticeTopicPdfIntents WHERE TopicId=33"),Is.Zero);
                    }
                }
                finally
                {
                    if(owned)
                    {
                        PdfSql(m,null,"ALTER DATABASE ["+name+"] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ["+name+"];");
                        Assert.That(PdfScalar<int>(m,null,"SELECT COUNT(*) FROM sys.databases WHERE name=N'"+name+"'"),Is.Zero,
                            "Exact owned concurrent catalog must be dropped before PASS.");
                    }
                }
            }
            TestContext.WriteLine("Private schema51 concurrent distinct-topic cap race: one commit, one denied, exact 32 rows/counters and owned catalog dropped.");
        }

        // Raw schema50 is dormant: no grade runtime/UI/workers. Positive future
        // shapes are exercised only in rollback-only private SQL transaction with
        // the explicit activation barriers temporarily dropped. All current 48
        // receipts and the original single active fence must survive 49→50→49.
        private static void AssertGradeSchemaAndRollback(string cs, DbMigrator migrator, string import, string grade)
        {
            migrator.Update(import);
            AssertExactMigrationStage(cs, 49, import, true, 4, true, true);
            int topicId, practiceId, pauseId, studentId, teacherId, schoolId, subjectId, classId;
            Guid oldPause=Guid.NewGuid(), oldSubmit=Guid.NewGuid(), gradeRemote=Guid.NewGuid(), gradeSql=Guid.NewGuid();
            Guid pauseGeneration=Guid.NewGuid(), submitGeneration=Guid.NewGuid();
            DateTime utc=new DateTime(2026,12,26,4,0,0,DateTimeKind.Utc);
            DateTime legacyAt=new DateTime(2026,12,24,11,0,0,DateTimeKind.Unspecified);
            const decimal priorScore=3.25m;
            const string priorFeedback="  prior điểm thử  ";
            string pauseFile="synthetic-grade-pause-"+pauseGeneration.ToString("N");
            string submittedFile="synthetic-grade-submit-"+submitGeneration.ToString("N");
            using (var db=OpenContext(cs))
            {
                var student=db.Users.Include(u=>u.SchoolClass).Single(u=>u.Username=="hs_khoi6");
                var teacher=db.Users.Single(u=>u.Username=="gv_tinhoc");
                studentId=student.Id;teacherId=teacher.Id;schoolId=student.SchoolId.Value;classId=student.ClassId.Value;
                subjectId=db.Subjects.First(s=>s.IsActive).Id;
                var topic=new PracticeTopic { Title="QA raw grade revision schema", SchoolId=schoolId, SubjectId=subjectId,
                    Grade=student.SchoolClass.Grade, AppType=WorkspaceAppType.GoogleDocs, IsPublished=true, CreatedByUserId=teacherId };
                db.PracticeTopics.Add(topic);db.SaveChanges();topicId=topic.Id;
                StudentPractice Row(string file, Guid generation, PracticeStatus status, WorkspaceAccessMode access) =>
                    new StudentPractice { TopicId=topicId, StudentId=studentId,ClassId=classId, PracticeTitle="QA schema50 synthetic",
                        AppType=WorkspaceAppType.GoogleDocs, StorageVersion=PracticeStorageVersions.V2, CloudFileId=file,
                        FileUrl="https://example.invalid/edit",EmbedUrl="https://example.invalid/embed",PermissionId="u:link:synthetic",
                        WorkspaceOpenId=generation,Status=status,AccessMode=access,Score=priorScore,TeacherFeedback=priorFeedback,
                        GradedAt=legacyAt,GradedByUserId=teacherId,ClosedOrSubmittedAt=legacyAt,
                        EditExpiresAt=access==WorkspaceAccessMode.AnyoneCanEdit?legacyAt.AddMinutes(45):(DateTime?)null };
                var submitted=Row(submittedFile,submitGeneration,PracticeStatus.Graded,WorkspaceAccessMode.AnyoneViewOnly);
                var pause=Row(pauseFile,pauseGeneration,PracticeStatus.InProgress,WorkspaceAccessMode.AnyoneCanEdit);
                db.StudentPractices.AddRange(new[]{submitted,pause});db.SaveChanges();practiceId=submitted.Id;pauseId=pause.Id;
            }

            const string pauseInsert=@"INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,
AppType,StorageVersion,OpenGeneration,CloudFileId,PermissionId,ExpectedStatus,ExpectedAccessMode,
ActorId,ActorRole,ActorSchoolId,ActorClassId,RequestedSubmit,Operation,CreatedAtUtc,AvailableAtUtc)
VALUES(@pause,@pauseId,@student,@school,@topic,@subject,@class,1,2,@pauseGeneration,@pauseFile,N'u:link:synthetic',1,1,
@student,3,@school,@class,0,1,@utc,@utc)";
            const string submitInsert=@"INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,
AppType,StorageVersion,OpenGeneration,CloudFileId,PermissionId,ExpectedStatus,ExpectedAccessMode,
ActorId,ActorRole,ActorSchoolId,RequestedSubmit,Operation,State,CreatedAtUtc,ObservedAtUtc,VerifiedAtUtc,AppliedAtUtc,CompletedAtUtc,Indeterminate)
VALUES(@submit,@practice,@student,@school,@topic,@subject,@class,1,2,@submitGeneration,@submitFile,N'u:link:synthetic',1,1,
@teacher,2,@school,1,2,1,@utc,@utc,@utc,@utc,@utc,1)";
            const string gradeInsert=@"INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,
AppType,StorageVersion,OpenGeneration,CloudFileId,PermissionId,ExpectedStatus,ExpectedAccessMode,ExpectedGradedAt,
RequestedSubmit,ActorId,ActorRole,ActorSchoolId,Operation,State,CreatedAtUtc,AvailableAtUtc,
RequiresRemote,ExpectedGradeRevision,RequestedScore,RequestedFeedback,ExpectedScore,ExpectedFeedback,ExpectedGradedByUserId)
VALUES(@remote,@pauseId,@student,@school,@topic,@subject,@class,1,2,@pauseGeneration,@pauseFile,N'u:link:synthetic',1,1,@legacyAt,
0,@teacher,2,@school,3,0,@utc,@utc,1,0,8.26,N'new grade',@oldScore,@oldFeedback,@teacher)";
            const string sqlGradeInsert=@"INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,ClassId,
AppType,StorageVersion,OpenGeneration,CloudFileId,PermissionId,ExpectedStatus,ExpectedAccessMode,ExpectedGradedAt,
RequestedSubmit,ActorId,ActorRole,ActorSchoolId,Operation,State,CreatedAtUtc,AppliedAtUtc,CompletedAtUtc,
RequiresRemote,ExpectedGradeRevision,AppliedGradeRevision,RequestedScore,RequestedFeedback,ExpectedScore,ExpectedFeedback,ExpectedGradedByUserId)
VALUES(@sqlGrade,@pauseId,@student,@school,@topic,@subject,@class,1,2,@pauseGeneration,@pauseFile,N'u:link:synthetic',4,2,@legacyAt,
0,@teacher,2,@school,3,1,@utc,@utc,@utc,0,1,2,NULL,NULL,8.26,N'new grade',@teacher)";
            void Bind(SqlCommand c)
            {
                c.Parameters.AddWithValue("@pause",oldPause);c.Parameters.AddWithValue("@submit",oldSubmit);
                c.Parameters.AddWithValue("@remote",gradeRemote);c.Parameters.AddWithValue("@sqlGrade",gradeSql);
                c.Parameters.AddWithValue("@practice",practiceId);c.Parameters.AddWithValue("@pauseId",pauseId);
                c.Parameters.AddWithValue("@student",studentId);c.Parameters.AddWithValue("@teacher",teacherId);
                c.Parameters.AddWithValue("@school",schoolId);c.Parameters.AddWithValue("@topic",topicId);
                c.Parameters.AddWithValue("@subject",subjectId);c.Parameters.AddWithValue("@class",classId);
                c.Parameters.AddWithValue("@pauseGeneration",pauseGeneration);c.Parameters.AddWithValue("@submitGeneration",submitGeneration);
                c.Parameters.AddWithValue("@pauseFile",pauseFile);c.Parameters.AddWithValue("@submitFile",submittedFile);
                c.Parameters.Add("@utc",SqlDbType.DateTime2).Value=utc;
                c.Parameters.Add("@legacyAt",SqlDbType.DateTime).Value=legacyAt;
                var score=c.Parameters.Add("@oldScore",SqlDbType.Decimal);score.Precision=4;score.Scale=2;score.Value=priorScore;
                c.Parameters.Add("@oldFeedback",SqlDbType.NVarChar,1000).Value=priorFeedback;
            }
            using(var conn=new SqlConnection(cs))
            {
                conn.Open();using(var command=conn.CreateCommand())
                {
                    Bind(command);command.CommandText=pauseInsert;Assert.That(command.ExecuteNonQuery(),Is.EqualTo(1));
                    command.CommandText=submitInsert;Assert.That(command.ExecuteNonQuery(),Is.EqualTo(1));
                }
            }
            migrator.Update(grade);
            AssertExactMigrationStage(cs,50,grade,true,4,true,true);

            void AssertOldReceiptAndGrade(bool has50)
            {
                using(var db=OpenContext(cs))
                {
                    Assert.That(db.Database.CompatibleWithModel(true),Is.True,"Raw50 keeps EF model unchanged.");
                    var prior=db.StudentPractices.AsNoTracking().Single(p=>p.Id==practiceId);
                    Assert.That(prior.Score,Is.EqualTo(priorScore));
                    Assert.That(prior.TeacherFeedback,Is.EqualTo(priorFeedback),"Do not trim historical grade text.");
                    Assert.That(prior.GradedAt,Is.EqualTo(legacyAt));Assert.That(prior.GradedByUserId,Is.EqualTo(teacherId));
                    Assert.That(prior.Status,Is.EqualTo(PracticeStatus.Graded));
                    // The existing 48 runtime's SELECT * projection must still map old
                    // receipts correctly with extra raw columns; no worker invoked.
                    var pause=db.Database.SqlQuery<PracticeClosureIntent.Intent>("SELECT * FROM dbo.PracticeClosureIntents WHERE RequestId=@p0",oldPause).Single();
                    var submit=db.Database.SqlQuery<PracticeClosureIntent.Intent>("SELECT * FROM dbo.PracticeClosureIntents WHERE RequestId=@p0",oldSubmit).Single();
                    Assert.That(pause.Operation,Is.EqualTo((byte)PracticeClosureOperation.Pause));Assert.That(pause.State,Is.Zero);
                    Assert.That(pause.OpenGeneration,Is.EqualTo(pauseGeneration));Assert.That(pause.CompletedAtUtc,Is.Null);
                    Assert.That(submit.Operation,Is.EqualTo((byte)PracticeClosureOperation.Submit));
                    Assert.That(submit.State,Is.EqualTo((byte)PracticeClosureState.Applied));
                    Assert.That(submit.Indeterminate,Is.True);Assert.That(submit.AppliedAtUtc,Is.EqualTo(utc));
                    Assert.That(PracticeClosureIntent.Result(submit).IsSuccess,Is.True);
                    if(has50)
                    {
                        Assert.That(db.Database.SqlQuery<long>("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@p0",practiceId).Single(),Is.Zero);
                        Assert.That(db.Database.SqlQuery<long>("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@p0",pauseId).Single(),Is.Zero);
                        Assert.That(db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId IN(@p0,@p1)
AND RequiresRemote=1 AND ExpectedGradeRevision IS NULL AND AppliedGradeRevision IS NULL
AND RequestedScore IS NULL AND RequestedFeedback IS NULL AND ExpectedScore IS NULL AND ExpectedFeedback IS NULL AND ExpectedGradedByUserId IS NULL",oldPause,oldSubmit).Single(),Is.EqualTo(2));
                    }
                }
            }
            AssertOldReceiptAndGrade(true);

            using(var conn=new SqlConnection(cs))
            {
                conn.Open();using(var command=conn.CreateCommand())
                {
                    Bind(command);
                    int Run(string text){command.CommandText=text;return command.ExecuteNonQuery();}
                    object Scalar(string text){command.CommandText=text;return command.ExecuteScalar();}
                    void Reject(string text,params int[] numbers)
                    {
                        var error=Assert.Throws<SqlException>(()=>Run(text));
                        Assert.That(numbers.Contains(error.Number),Is.True,"Expected native SQL rejection.");
                    }
                    void Dormant()
                    {
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.check_constraints
WHERE name IN ('CK_ClosureIntent_Operation','CK_ClosureIntent_GradeDormant','CK_StudentPractice_GradeRevisionDormant')
AND is_disabled=0 AND is_not_trusted=0"),Is.EqualTo(3),"All activation barriers present, enabled and trusted.");
                        Assert.That(Scalar("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE Operation=3"),Is.Zero);
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.PracticeClosureIntents')
AND name='UX_ClosureIntent_ActivePractice' AND is_unique=1 AND has_filter=1 AND is_disabled=0"),Is.EqualTo(1));
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.StudentPractices') AND name='GradeRevision'
AND system_type_id=127 AND is_nullable=0 AND default_object_id<>0"),Is.EqualTo(1));
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.PracticeClosureIntents')
AND name IN('RequestedScore','ExpectedScore') AND system_type_id=106 AND precision=4 AND scale=2 AND is_nullable=1"),Is.EqualTo(2));
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.PracticeClosureIntents')
AND name IN('RequestedFeedback','ExpectedFeedback') AND system_type_id=231 AND max_length=2000 AND is_nullable=1
AND collation_name='Latin1_General_100_BIN2'"),Is.EqualTo(2));
                    }
                    Dormant();
                    // Reject before unique-index contention: use different target identity.
                    Reject(gradeInsert.Replace("@pauseId,@student","@practice,@student"),547);
                    Reject("UPDATE dbo.StudentPractices SET GradeRevision=1 WHERE Id=@practice",547);
                    Reject("UPDATE dbo.PracticeClosureIntents SET RequiresRemote=0 WHERE RequestId=@submit",547);
                    Reject("UPDATE dbo.PracticeClosureIntents SET RequestedFeedback=N'wrong operation' WHERE RequestId=@pause",547);
                    Reject(pauseInsert.Replace("@pause,@pauseId","NEWID(),@pauseId"),2601,2627);
                    Run("SET XACT_ABORT OFF");
                    // Never commit the temporary unlock. Native SQL checks exercise
                    // the future typed shape only; actual rollout is separate.
                    using(var tx=conn.BeginTransaction())
                    {
                        command.Transaction=tx;
                        Run("ALTER TABLE dbo.PracticeClosureIntents DROP CONSTRAINT CK_ClosureIntent_Operation,CK_ClosureIntent_GradeDormant");
                        Run("ALTER TABLE dbo.StudentPractices DROP CONSTRAINT CK_StudentPractice_GradeRevisionDormant");
                        Reject(gradeInsert,2601,2627); // same active PracticeId as old pause; common fence
                        Assert.That(Run("DELETE dbo.PracticeClosureIntents WHERE RequestId=@pause"),Is.EqualTo(1));
                        Assert.That(Run(gradeInsert),Is.EqualTo(1));
                        Reject(pauseInsert,2601,2627); // reverse direction: active Grade blocks old Pause
                        Reject("UPDATE dbo.PracticeClosureIntents SET ActorRole=1 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET ActorSchoolId=NULL WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET ActorSchoolId=SchoolId+1 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestedSubmit=1 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestId='00000000-0000-0000-0000-000000000000' WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET OpenGeneration='00000000-0000-0000-0000-000000000000' WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestedScore=10.01 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestedScore=-0.01 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestedFeedback=N'  padded ' WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequestedFeedback=REPLICATE(N'x',1001) WHERE RequestId=@remote",8152,2628);
                        Reject("UPDATE dbo.PracticeClosureIntents SET ExpectedGradeRevision=NULL WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET ExpectedGradeRevision=9223372036854775807 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET RequiresRemote=0 WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET CloudFileId=NULL WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET PermissionId=N'legacy' WHERE RequestId=@remote",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET AppType=4 WHERE RequestId=@remote",547);
                        Assert.That(Scalar("SELECT ExpectedFeedback FROM dbo.PracticeClosureIntents WHERE RequestId=@remote"),Is.EqualTo(priorFeedback));
                        Assert.That(Scalar("SELECT DATALENGTH(ExpectedFeedback) FROM dbo.PracticeClosureIntents WHERE RequestId=@remote"),Is.EqualTo(priorFeedback.Length*2));
                        Assert.That(Scalar("SELECT RequestedScore FROM dbo.PracticeClosureIntents WHERE RequestId=@remote"),Is.EqualTo(8.26m));
                        Reject(@"UPDATE dbo.PracticeClosureIntents SET State=1,AppliedAtUtc=@utc,CompletedAtUtc=@utc,AvailableAtUtc=NULL,
AppliedGradeRevision=1 WHERE RequestId=@remote",547);
                        Reject(@"UPDATE dbo.PracticeClosureIntents SET State=1,AppliedAtUtc=@utc,CompletedAtUtc=@utc,AvailableAtUtc=NULL,
AppliedGradeRevision=2,AttemptStartedAtUtc=@utc,Attempts=1,ObservedAtUtc=@utc,VerifiedAtUtc=@utc WHERE RequestId=@remote",547);
                        Assert.That(Run(@"UPDATE dbo.PracticeClosureIntents SET State=1,AppliedAtUtc=@utc,CompletedAtUtc=@utc,AvailableAtUtc=NULL,
AppliedGradeRevision=1,AttemptStartedAtUtc=@utc,Attempts=1,ObservedAtUtc=@utc,VerifiedAtUtc=@utc,Indeterminate=1 WHERE RequestId=@remote"),Is.EqualTo(1));
                        // Shape permits verified monotonic closure-only indeterminate ACK;
                        // future runtime must independently prove no unresolved writer.
                        Assert.That(Scalar("SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId=@remote AND Indeterminate=1 AND AppliedGradeRevision=1"),Is.EqualTo(1));
                        Reject(AddPracticeGradeIntents.RollbackGuardSql,51024);
                        Assert.That(Scalar("SELECT XACT_STATE()"),Is.EqualTo(1));
                        Reject("UPDATE dbo.StudentPractices SET GradeRevision=-1 WHERE Id=@pauseId",547);
                        // Native atomic revision+receipt shape, NOT grade runtime. This
                        // whole transaction is rolled back, so no actual grade is activated.
                        Assert.That(Run(@"UPDATE dbo.StudentPractices SET GradeRevision=GradeRevision+1,Score=8.26,TeacherFeedback=N'new grade',
GradedAt=@legacyAt,GradedByUserId=@teacher,Status=4,AccessMode=2,EditExpiresAt=NULL
WHERE Id=@pauseId AND GradeRevision=0"),Is.EqualTo(1));
                        Assert.That(Run("UPDATE dbo.StudentPractices SET GradeRevision=GradeRevision+1 WHERE Id=@pauseId AND GradeRevision=0"),Is.Zero);
                        Assert.That(Run(sqlGradeInsert),Is.EqualTo(1));
                        Assert.That(Run(@"UPDATE dbo.StudentPractices SET GradeRevision=GradeRevision+1,Score=NULL,TeacherFeedback=NULL
WHERE Id=@pauseId AND GradeRevision=1"),Is.EqualTo(1));
                        Assert.That(Scalar(@"SELECT COUNT(*) FROM dbo.PracticeClosureIntents WHERE RequestId=@sqlGrade AND RequiresRemote=0
AND State=1 AND RequestedScore IS NULL AND RequestedFeedback IS NULL AND AppliedGradeRevision=2
AND ObservedAtUtc IS NULL AND VerifiedAtUtc IS NULL AND AttemptStartedAtUtc IS NULL AND Attempts=0"),Is.EqualTo(1));
                        Reject("UPDATE dbo.PracticeClosureIntents SET ObservedAtUtc=@utc WHERE RequestId=@sqlGrade",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET VerifiedAtUtc=@utc WHERE RequestId=@sqlGrade",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET Attempts=1 WHERE RequestId=@sqlGrade",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET Indeterminate=1 WHERE RequestId=@sqlGrade",547);
                        Reject("UPDATE dbo.PracticeClosureIntents SET AppliedGradeRevision=NULL WHERE RequestId=@sqlGrade",547);
                        Assert.That(Run("DELETE dbo.PracticeClosureIntents WHERE RequestId IN(@remote,@sqlGrade) AND Operation=3"),Is.EqualTo(2));
                        Reject(AddPracticeGradeIntents.RollbackGuardSql,51024); // nonzero revision alone prevents evidence loss
                        Assert.That(Scalar("SELECT XACT_STATE()"),Is.EqualTo(1));
                        tx.Rollback();command.Transaction=null;
                    }
                    Dormant();
                    Assert.That(Scalar("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@pauseId"),Is.EqualTo(0L));
                    Assert.That(Scalar("SELECT Score FROM dbo.StudentPractices WHERE Id=@pauseId"),Is.EqualTo(priorScore));
                    Assert.That(Scalar("SELECT TeacherFeedback FROM dbo.StudentPractices WHERE Id=@pauseId"),Is.EqualTo(priorFeedback));
                    Reject(gradeInsert.Replace("@pauseId,@student","@practice,@student"),547);
                    Reject("UPDATE dbo.StudentPractices SET GradeRevision=1 WHERE Id=@practice",547);
                }
            }
            AssertOldReceiptAndGrade(true);
            // Actual native migration Down50 succeeds with old active Pause and sticky
            // terminal Submit intact, because only dormant grade columns are removed.
            migrator.Update(import);
            AssertExactMigrationStage(cs,49,import,true,4,true,true);
            AssertOldReceiptAndGrade(false);
            migrator.Update(grade);
            AssertExactMigrationStage(cs,50,grade,true,4,true,true);
            AssertOldReceiptAndGrade(true);
            using(var db=OpenContext(cs))
            {
                // Old EF insert still omits raw50 revision, SQL default produces zero.
                var legacyInsert=new StudentPractice{StudentId=studentId,ClassId=classId,PracticeTitle="QA old EF insert",
                    AppType=WorkspaceAppType.GoogleDocs,CloudFileId="",FileUrl="",EmbedUrl="",
                    AccessMode=WorkspaceAccessMode.AnyoneCanEdit,Status=PracticeStatus.InProgress};
                db.StudentPractices.Add(legacyInsert);db.SaveChanges();
                Assert.That(db.Database.SqlQuery<long>("SELECT GradeRevision FROM dbo.StudentPractices WHERE Id=@p0",legacyInsert.Id).Single(),Is.Zero);
                db.StudentPractices.Remove(legacyInsert);db.SaveChanges();
                // Only exact disposable test identities; production never deletes active/sticky receipts.
                Assert.That(db.Database.ExecuteSqlCommand("DELETE dbo.PracticeClosureIntents WHERE RequestId IN(@p0,@p1)",oldPause,oldSubmit),Is.EqualTo(2));
                db.StudentPractices.Remove(db.StudentPractices.Find(practiceId));db.StudentPractices.Remove(db.StudentPractices.Find(pauseId));db.SaveChanges();
                db.PracticeTopics.Remove(db.PracticeTopics.Find(topicId));db.SaveChanges();
            }
            TestContext.WriteLine("Private schema50: dormant grade activation barriers trusted; Pause/Submit receipts and exact old grade preserved, shared active fence, typed remote/SQL-only proof and revision CAS rehearsed rollback-only, Down guard exact native SQL; no grade activated.");
        }

        // Phase-one schema proof only. Opaque synthetic byte arrays do not prove encryption;
        // the exact MachineKey protector and atomic account+receipt worker are separate gates.
        private static void AssertImportLedgerSchemaAndRollback(string cs, DbMigrator migrator, string closure, string import)
        {
            var job = Guid.NewGuid(); var nonce = Guid.NewGuid(); var lease = Guid.NewGuid();
            var input = new byte[] { 5, 9, 2, 7 }; var result = new byte[] { 3, 8, 1 };
            byte[] hash;
            using (var sha = System.Security.Cryptography.SHA256.Create()) hash = sha.ComputeHash(input);
            DateTime created = DateTime.UtcNow.AddHours(-2), completed = created.AddMinutes(5);
            const string insert = @"INSERT dbo.AdminStudentImportJobs
(JobId,RequestNonce,OwnerUserId,OwnerRole,OwnerSchoolId,DestinationSchoolId,WorkbookSha256,SessionSha256,StampSha256,
 ProtectorVersion,TotalRows,ReservedCipherBytes,InputCipherBytes,CreatedAtUtc,AvailableAtUtc,DeadlineUtc)
VALUES(@job,@nonce,990001,1,990002,990002,@hash,@hash,@hash,1,1,128,4,@created,@created,DATEADD(hour,24,@created));";
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.Parameters.AddWithValue("@job", job);
                    command.Parameters.AddWithValue("@nonce", nonce);
                    command.Parameters.AddWithValue("@lease", lease);
                    command.Parameters.Add("@hash", SqlDbType.Binary, 32).Value = hash;
                    command.Parameters.Add("@input", SqlDbType.VarBinary, -1).Value = input;
                    command.Parameters.Add("@result", SqlDbType.VarBinary, -1).Value = result;
                    command.Parameters.Add("@created", SqlDbType.DateTime2).Value = created;
                    command.Parameters.Add("@completed", SqlDbType.DateTime2).Value = completed;
                    int Run(string sql) { command.CommandText = sql; return command.ExecuteNonQuery(); }
                    object Scalar(string sql) { command.CommandText = sql; return command.ExecuteScalar(); }
                    void Reject(string sql, params int[] numbers)
                    {
                        var error = Assert.Throws<SqlException>(() => Run(sql));
                        Assert.That(numbers.Contains(error.Number), Is.True, "Expected a native SQL constraint rejection.");
                    }
                    Assert.That(Run(insert), Is.EqualTo(1));
                    Reject(insert.Replace("@job,@nonce", "NEWID(),NEWID()"), 2601, 2627);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET OwnerRole=2 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET OwnerSchoolId=990003 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET DeadlineUtc=DATEADD(hour,25,@created) WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET TotalRows=1001 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ReservedCipherBytes=16777217 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ResultCipherBytes=129 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ProcessedRows=1 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET LeaseToken=@lease WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ReasonCode='not-an-allowed-code' WHERE JobId=@job", 547);
                    const string row = @"INSERT dbo.AdminStudentImportRows(JobId,RowOrdinal,InputCipherSha256,ReservedResultBytes,InputCipher)
VALUES(@job,1,@hash,16,@input);";
                    Assert.That(Run(row), Is.EqualTo(1)); Reject(row, 2601, 2627);
                    Reject("UPDATE dbo.AdminStudentImportRows SET RowOrdinal=1001 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportRows SET InputCipher=@result WHERE JobId=@job", 547);
                    Reject(@"UPDATE dbo.AdminStudentImportRows SET InputCipher=CONVERT(varbinary(max),REPLICATE(CONVERT(varchar(max),'X'),24577)),
InputCipherSha256=HASHBYTES('SHA2_256',CONVERT(varbinary(max),REPLICATE(CONVERT(varchar(max),'X'),24577))) WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportRows SET Outcome=1,InputCipher=NULL,ResultCipher=@result,CompletedAtUtc=@completed WHERE JobId=@job", 547);
                    Assert.That(Run(@"UPDATE dbo.AdminStudentImportJobs SET State=1,AvailableAtUtc=NULL,LeaseToken=@lease,
LeaseUntilUtc=DATEADD(second,120,SYSUTCDATETIME()) WHERE JobId=@job AND State=0 AND LeaseToken IS NULL"), Is.EqualTo(1));
                    Assert.That(Run("UPDATE dbo.AdminStudentImportJobs SET CancelRequestedAtUtc=SYSUTCDATETIME() WHERE JobId=@job AND LeaseToken=NEWID()"), Is.Zero);
                    Assert.That(Assert.Catch<Exception>(() => migrator.Update(closure)).ToString(), Does.Contain("Reconcile active imports"));
                    Assert.That((byte[])Scalar("SELECT InputCipher FROM dbo.AdminStudentImportRows WHERE JobId=@job"), Is.EqualTo(input));
                    const string finishRow = @"UPDATE dbo.AdminStudentImportRows SET Outcome=1,InputCipher=NULL,ResultCipher=@result,
CreatedUserId=990004,CompletedAtUtc=@completed WHERE JobId=@job AND Outcome=0";
                    const string finishJob = @"UPDATE dbo.AdminStudentImportJobs SET State=2,IsTerminal=1,ProcessedRows=1,CreatedRows=1,
InputCipherBytes=0,ResultCipherBytes=3,LeaseToken=NULL,LeaseUntilUtc=NULL,CompletedAtUtc=@completed,
ReceiptExpiresAtUtc=DATEADD(minute,30,@completed),MetadataExpiresAtUtc=DATEADD(day,7,@completed),ReasonCode='completed'
WHERE JobId=@job AND State=1 AND LeaseToken=@lease";
                    using (var tx = conn.BeginTransaction())
                    {
                        command.Transaction = tx; Assert.That(Run(finishRow), Is.EqualTo(1)); tx.Rollback(); command.Transaction = null;
                    }
                    Assert.That((byte[])Scalar("SELECT InputCipher FROM dbo.AdminStudentImportRows WHERE JobId=@job"), Is.EqualTo(input));
                    using (var tx = conn.BeginTransaction())
                    {
                        command.Transaction = tx;
                        Assert.That(Run(finishRow), Is.EqualTo(1)); Assert.That(Run(finishJob), Is.EqualTo(1)); tx.Commit(); command.Transaction = null;
                    }
                    Reject(insert.Replace("@job,@nonce", "NEWID(),@nonce"), 2601, 2627);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ReceiptExpiresAtUtc=DATEADD(minute,31,@completed) WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET MetadataExpiresAtUtc=DATEADD(day,8,@completed) WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET ReasonCode='arbitrary' WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportJobs SET PurgedAtUtc=@completed,ReservedCipherBytes=0,ResultCipherBytes=0 WHERE JobId=@job", 547);
                    Reject("UPDATE dbo.AdminStudentImportRows SET ResultCipher=CONVERT(varbinary(max),REPLICATE('X',17)) WHERE JobId=@job", 547);
                    Assert.That(Assert.Catch<Exception>(() => migrator.Update(closure)).ToString(), Does.Contain("Reconcile active imports"));
                    Assert.That((byte[])Scalar("SELECT ResultCipher FROM dbo.AdminStudentImportRows WHERE JobId=@job"), Is.EqualTo(result));
                    using (var tx = conn.BeginTransaction())
                    {
                        command.Transaction = tx;
                        Assert.That(Run(@"UPDATE dbo.AdminStudentImportRows SET ResultCipher=NULL,ReceiptPurgedAtUtc=SYSUTCDATETIME()
WHERE JobId=@job AND ResultCipher IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.AdminStudentImportJobs WHERE JobId=@job AND ReceiptExpiresAtUtc<=SYSUTCDATETIME())"), Is.EqualTo(1));
                        Assert.That(Run(@"UPDATE dbo.AdminStudentImportJobs SET PurgedAtUtc=SYSUTCDATETIME(),ReservedCipherBytes=0,ResultCipherBytes=0
WHERE JobId=@job AND IsTerminal=1 AND ReceiptExpiresAtUtc<=SYSUTCDATETIME()
AND NOT EXISTS(SELECT 1 FROM dbo.AdminStudentImportRows WHERE JobId=@job AND (InputCipher IS NOT NULL OR ResultCipher IS NOT NULL))"), Is.EqualTo(1));
                        tx.Commit(); command.Transaction = null;
                    }
                    Assert.That(Scalar("SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@job AND InputCipher IS NULL AND ResultCipher IS NULL AND ReceiptPurgedAtUtc IS NOT NULL"), Is.EqualTo(1));
                    Assert.That(Scalar(@"SELECT COUNT(*) FROM sys.columns WHERE object_id IN(OBJECT_ID('dbo.AdminStudentImportJobs'),OBJECT_ID('dbo.AdminStudentImportRows'))
AND name LIKE '%Utc' AND TYPE_NAME(user_type_id)='datetime2' AND scale=7"), Is.EqualTo(11));
                }
            }
            AssertImportMaxRows(cs, created, completed, input, hash);
            AssertImportBudgetSerialization(cs, created, completed, input, hash);
            migrator.Update(closure);
            AssertExactMigrationStage(cs, 48, closure, true, 4, true, true);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "SELECT CASE WHEN OBJECT_ID('dbo.AdminStudentImportJobs','U') IS NULL AND OBJECT_ID('dbo.AdminStudentImportRows','U') IS NULL THEN 1 ELSE 0 END";
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(1));
                }
            }
            migrator.Update(import);
            AssertExactMigrationStage(cs, 49, import, true, 4, true, true);
            TestContext.Progress.WriteLine("Private schema49: exact 48 Target, opaque byte/hash/bounds, owner/nonce/lease/state/TTL, rollback blocked until purge, budget lock; no worker or accounts activated.");
        }

        private static void AssertImportMaxRows(string cs, DateTime created, DateTime completed, byte[] input, byte[] hash)
        {
            // Logical 1,000-row schema limit only; real workbook/protector sizing is later.
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.Parameters.AddWithValue("@job", Guid.NewGuid());
                    cmd.Parameters.Add("@created", SqlDbType.DateTime2).Value=created;
                    cmd.Parameters.Add("@completed", SqlDbType.DateTime2).Value=completed;
                    cmd.Parameters.Add("@input", SqlDbType.VarBinary, -1).Value=input;
                    cmd.Parameters.Add("@hash", SqlDbType.Binary, 32).Value=hash;
                    cmd.CommandText=@"INSERT dbo.AdminStudentImportJobs(JobId,RequestNonce,OwnerUserId,OwnerRole,DestinationSchoolId,WorkbookSha256,SessionSha256,StampSha256,
ProtectorVersion,TotalRows,ReservedCipherBytes,InputCipherBytes,CreatedAtUtc,AvailableAtUtc,DeadlineUtc)
VALUES(@job,NEWID(),990005,1,990002,@hash,@hash,@hash,1,1000,20000,4000,@created,@created,DATEADD(hour,24,@created));
;WITH numbers AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM numbers WHERE n<1000)
INSERT dbo.AdminStudentImportRows(JobId,RowOrdinal,InputCipherSha256,ReservedResultBytes,InputCipher)
SELECT @job,n,@hash,16,@input FROM numbers OPTION(MAXRECURSION 1000);
SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@job;";
                    Assert.That(cmd.ExecuteScalar(),Is.EqualTo(1000));
                    cmd.CommandText=@"INSERT dbo.AdminStudentImportRows(JobId,RowOrdinal,InputCipherSha256,ReservedResultBytes,InputCipher)
VALUES(@job,1001,@hash,16,@input);";
                    Assert.That(Assert.Throws<SqlException>(()=>cmd.ExecuteNonQuery()).Number,Is.EqualTo(547));
                    cmd.CommandText=@"UPDATE dbo.AdminStudentImportRows SET Outcome=3,InputCipher=NULL,CompletedAtUtc=@completed WHERE JobId=@job;
UPDATE dbo.AdminStudentImportJobs SET State=3,IsTerminal=1,StoppedRows=1000,InputCipherBytes=0,AvailableAtUtc=NULL,
CompletedAtUtc=@completed,ReceiptExpiresAtUtc=DATEADD(minute,30,@completed),MetadataExpiresAtUtc=DATEADD(day,7,@completed),
ReasonCode='cancelled' WHERE JobId=@job;
UPDATE dbo.AdminStudentImportJobs SET PurgedAtUtc=SYSUTCDATETIME(),ReservedCipherBytes=0 WHERE JobId=@job AND ReceiptExpiresAtUtc<=SYSUTCDATETIME();
SELECT COUNT(*) FROM dbo.AdminStudentImportRows WHERE JobId=@job AND Outcome=3 AND InputCipher IS NULL;";
                    Assert.That(cmd.ExecuteScalar(),Is.EqualTo(1000));
                }
            }
        }

        private static void AssertImportBudgetSerialization(string cs, DateTime created, DateTime completed, byte[] input, byte[] hash)
        {
            // Rehearsal of the intended admission lock/aggregate, not an implemented runtime quota.
            int Lock(SqlConnection c, SqlTransaction tx, int timeout)
            {
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = @"DECLARE @rc int; EXEC @rc=sys.sp_getapplock @Resource='ITExam.AdminStudentImport.Budget',
@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=@timeout; SELECT @rc;";
                    cmd.Parameters.AddWithValue("@timeout", timeout); return (int)cmd.ExecuteScalar();
                }
            }
            using (var a = new SqlConnection(cs))
            using (var b = new SqlConnection(cs))
            {
                a.Open(); b.Open();
                using (var tx = a.BeginTransaction())
                {
                    Assert.That(Lock(a, tx, 1000), Is.GreaterThanOrEqualTo(0));
                    using (var contender = b.BeginTransaction())
                    {
                        Assert.That(Lock(b, contender, 100), Is.LessThan(0)); contender.Rollback();
                    }
                    using (var cmd = a.CreateCommand())
                    {
                        cmd.Transaction = tx;
                        cmd.Parameters.Add("@created", SqlDbType.DateTime2).Value=created;
                        cmd.Parameters.Add("@input", SqlDbType.VarBinary, -1).Value=input;
                        cmd.Parameters.Add("@hash", SqlDbType.Binary, 32).Value=hash;
                        cmd.CommandText = @"DECLARE @i int=0;
WHILE @i<4 BEGIN
 DECLARE @job uniqueidentifier=NEWID();
 INSERT dbo.AdminStudentImportJobs(JobId,RequestNonce,OwnerUserId,OwnerRole,DestinationSchoolId,WorkbookSha256,SessionSha256,StampSha256,
 ProtectorVersion,TotalRows,ReservedCipherBytes,InputCipherBytes,CreatedAtUtc,AvailableAtUtc,DeadlineUtc)
 VALUES(@job,NEWID(),990010+@i,1,990002,@hash,@hash,@hash,1,1,16777216,4,@created,@created,DATEADD(hour,24,@created));
 INSERT dbo.AdminStudentImportRows(JobId,RowOrdinal,InputCipherSha256,ReservedResultBytes,InputCipher) VALUES(@job,1,@hash,16,@input);
 SET @i+=1;
END;";
                        cmd.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                using (var tx = b.BeginTransaction())
                {
                    Assert.That(Lock(b, tx, 1000), Is.GreaterThanOrEqualTo(0));
                    using (var cmd = b.CreateCommand())
                    {
                        cmd.Transaction=tx;
                        cmd.CommandText="SELECT SUM(ReservedCipherBytes) FROM dbo.AdminStudentImportJobs";
                        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(67108864L));
                        cmd.CommandText="SELECT CASE WHEN SUM(ReservedCipherBytes)+1<=67108864 THEN 1 ELSE 0 END FROM dbo.AdminStudentImportJobs";
                        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(0), "Fifth admission cannot fit the intended global budget.");
                        cmd.Parameters.Add("@completed", SqlDbType.DateTime2).Value=completed;
                        cmd.CommandText=@"UPDATE r SET Outcome=3,InputCipher=NULL,CompletedAtUtc=@completed
FROM dbo.AdminStudentImportRows r JOIN dbo.AdminStudentImportJobs j ON j.JobId=r.JobId WHERE j.OwnerUserId BETWEEN 990010 AND 990013;
UPDATE dbo.AdminStudentImportJobs SET State=3,IsTerminal=1,StoppedRows=1,InputCipherBytes=0,AvailableAtUtc=NULL,
CompletedAtUtc=@completed,ReceiptExpiresAtUtc=DATEADD(minute,30,@completed),MetadataExpiresAtUtc=DATEADD(day,7,@completed),
ReasonCode='cancelled' WHERE OwnerUserId BETWEEN 990010 AND 990013;
UPDATE dbo.AdminStudentImportJobs SET PurgedAtUtc=SYSUTCDATETIME(),ReservedCipherBytes=0
WHERE OwnerUserId BETWEEN 990010 AND 990013 AND ReceiptExpiresAtUtc<=SYSUTCDATETIME();";
                        cmd.ExecuteNonQuery();
                        cmd.CommandText="SELECT SUM(ReservedCipherBytes) FROM dbo.AdminStudentImportJobs";
                        Assert.That(cmd.ExecuteScalar(), Is.EqualTo(0L));
                    }
                    tx.Commit();
                }
            }
        }

        private static void AssertClosureRollbackRequiresReconciliation(string cs, DbMigrator migrator, string snapshot, string closure)
        {
            Guid request = Guid.NewGuid();
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = @"INSERT dbo.PracticeClosureIntents(RequestId,PracticeId,StudentId,SchoolId,TopicId,SubjectId,AppType,StorageVersion,ExpectedStatus,ExpectedAccessMode,ActorId,ActorRole,RequestedSubmit,Operation,CreatedAtUtc)
VALUES(@id,-1,-1,-1,-1,-1,1,1,1,1,-1,1,1,2,SYSUTCDATETIME())";
                    command.Parameters.AddWithValue("@id", request);
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                    Assert.That(Assert.Catch<Exception>(() => migrator.Update(snapshot)).ToString(), Does.Contain("Reconcile active or indeterminate practice closure intents"));
                    command.CommandText = "UPDATE dbo.PracticeClosureIntents SET State=1,Indeterminate=1,ObservedAtUtc=SYSUTCDATETIME(),VerifiedAtUtc=SYSUTCDATETIME(),AppliedAtUtc=SYSUTCDATETIME(),CompletedAtUtc=SYSUTCDATETIME() WHERE RequestId=@id";
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                    Assert.That(Assert.Catch<Exception>(() => migrator.Update(snapshot)).ToString(), Does.Contain("Reconcile active or indeterminate practice closure intents"));
                    command.CommandText = "SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.PracticeClosureIntents') AND name LIKE '%Utc' AND system_type_id=42";
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(8));
                    command.CommandText = "DELETE dbo.PracticeClosureIntents WHERE RequestId=@id AND Indeterminate=1 AND CompletedAtUtc IS NOT NULL";
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                }
            }
            migrator.Update(snapshot);
            AssertExactMigrationStage(cs, 47, snapshot, true, 4, true, true);
            migrator.Update(closure);
            AssertExactMigrationStage(cs, 48, closure, true, 4, true, true);
        }

        private static void AssertWriterRollbackRequiresReconciliation(string cs, DbMigrator migrator, string drawing, string journal,
            params string[] expectedPending)
        {
            // Private LocalDB, synthetic journal identity only: never a live Drive object/permission.
            Guid generation = Guid.NewGuid();
            const string request = "synthetic-writer-intent";
            DateTime created;
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = @"INSERT dbo.PracticeWriterIntents(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,RequestKey,CreatedAtUtc,AvailableAtUtc)
VALUES(@id,-1,1,-1,-1,-1,1,@request,SYSUTCDATETIME(),SYSUTCDATETIME());
SELECT CreatedAtUtc FROM dbo.PracticeWriterIntents WHERE GenerationId=@id;";
                    command.Parameters.AddWithValue("@id", generation);
                    command.Parameters.AddWithValue("@request", request);
                    created = (DateTime)command.ExecuteScalar();
                }
            }
            var blocked = Assert.Catch<Exception>(() => migrator.Update(drawing));
            Assert.That(blocked.ToString(), Does.Contain("Reconcile unresolved writer intents"));
            AssertExactMigrationStage(cs, 46, journal, true, 4, true, true);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = @"SELECT CreatedAtUtc FROM dbo.PracticeWriterIntents
WHERE GenerationId=@id AND RequestKey=@request AND CompletedAtUtc IS NULL AND ObservedAtUtc IS NULL AND RecoveryUncertain=0;";
                    command.Parameters.AddWithValue("@id", generation);
                    command.Parameters.AddWithValue("@request", request);
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(created), "Unresolved original intent unchanged after refused Down.");
                    // Drain only the exact synthetic fixture, which has never invoked Drive.
                    command.CommandText = "DELETE dbo.PracticeWriterIntents WHERE GenerationId=@id AND RequestKey=@request;";
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                }
            }
            migrator.Update(drawing);
            AssertExactMigrationStage(cs, 45, drawing, true, 4, true);
            migrator.Update(journal);
            AssertExactMigrationStage(cs, 46, journal, true, 4, true, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(expectedPending), "Only the explicitly reviewed later migrations remain pending.");
        }

        private static void AssertDrawingRollbackRequiresDrain(string cs, DbMigrator migrator, string publication, string drawing,
            params string[] expectedPending)
        {
            // Isolated raw migration test only: no real student/file IDs, no provider or worker.
            var request = Guid.NewGuid();
            var payload = new byte[] { 1, 2, 3, 4, 5 };
            string hash = PracticeDrawingUploadOutbox.Digest(payload);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = @"INSERT dbo.PracticeDrawingUploadIntents
(RequestId,TargetKind,TargetId,QuestionId,StudentId,SchoolId,Payload,PayloadSha256,PayloadLength,FolderPathJson,FileName,CreatedAtUtc,AvailableAtUtc)
VALUES(@id,1,-1,0,-1,-1,@bytes,@sha,@length,N'[]',N'synthetic.png',SYSUTCDATETIME(),SYSUTCDATETIME());";
                    command.Parameters.AddWithValue("@id", request);
                    command.Parameters.AddWithValue("@bytes", payload);
                    command.Parameters.AddWithValue("@sha", hash);
                    command.Parameters.AddWithValue("@length", payload.Length);
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                }
            }
            var blocked = Assert.Catch<Exception>(() => migrator.Update(publication));
            Assert.That(blocked.ToString(), Does.Contain("Drain drawing upload intents"));
            AssertExactMigrationStage(cs, 45, drawing, true, 4, true);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "SELECT Payload FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@id AND TerminalState=0";
                    command.Parameters.AddWithValue("@id", request);
                    Assert.That((byte[])command.ExecuteScalar(), Is.EqualTo(payload), "Pending bytes remain unchanged after rejected Down.");
                    command.CommandText = @"UPDATE dbo.PracticeDrawingUploadIntents SET TerminalState=2,Payload=NULL,
CompletedAtUtc=SYSUTCDATETIME(),CleanupFileId=N'synthetic-cleanup',CleanupRequestId=@id,CleanupSha256=@sha
WHERE RequestId=@id;";
                    command.Parameters.AddWithValue("@sha", hash);
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
                }
            }
            blocked = Assert.Catch<Exception>(() => migrator.Update(publication));
            Assert.That(blocked.ToString(), Does.Contain("Drain drawing upload intents"));
            AssertExactMigrationStage(cs, 45, drawing, true, 4, true);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@id AND TerminalState=2 AND Payload IS NULL AND CleanupFileId=N'synthetic-cleanup' AND CleanupRequestId=@id AND CleanupSha256=@sha";
                    command.Parameters.AddWithValue("@id", request);
                    command.Parameters.AddWithValue("@sha", hash);
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(1), "Pending cleanup survives rejected Down.");
                    command.CommandText = "DELETE dbo.PracticeDrawingUploadIntents WHERE RequestId=@id;";
                    Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1), "Drain only synthetic fixture row.");
                }
            }
            migrator.Update(publication);
            AssertExactMigrationStage(cs, 44, publication, true, 4);
            migrator.Update(drawing);
            AssertExactMigrationStage(cs, 45, drawing, true, 4, true);
            Assert.That(migrator.GetPendingMigrations().ToArray(), Is.EqualTo(expectedPending), "Only the explicitly reviewed later migrations remain pending.");
        }

        private static void AssertExactMigrationStage(string cs, int count, string latest,
            bool hasThrottle, int publicationColumns, bool hasDrawing = false, bool hasJournal = false)
        {
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText = @"
SELECT COUNT_BIG(*), MAX(MigrationId),
    SUM(CASE WHEN ContextKey=N'itexam_v2.Migrations.Configuration' THEN 1 ELSE 0 END),
    CASE WHEN OBJECT_ID(N'dbo.LocalLoginThrottleBuckets',N'U') IS NULL THEN 0 ELSE 1 END,
    CASE WHEN COL_LENGTH(N'dbo.ExamPracticeArtifacts',N'SubmittedViewerVerifiedAtUtc') IS NULL THEN 0 ELSE 1 END +
    CASE WHEN COL_LENGTH(N'dbo.ExamPracticeArtifacts',N'SubmittedViewerError') IS NULL THEN 0 ELSE 1 END +
    CASE WHEN COL_LENGTH(N'dbo.ExamPracticeCaptureJobs',N'PublicationAttempts') IS NULL THEN 0 ELSE 1 END +
    CASE WHEN COL_LENGTH(N'dbo.ExamPracticeCaptureJobs',N'PublicationOnly') IS NULL THEN 0 ELSE 1 END
, (SELECT CAST(compatibility_level AS int) FROM sys.databases WHERE database_id=DB_ID())
, CASE WHEN OBJECT_ID(N'dbo.PracticeDrawingUploadIntents',N'U') IS NULL THEN 0 ELSE 1 END
, CASE WHEN EXISTS (SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.PracticeDrawingUploadIntents',N'U')
    AND name=N'AppliedAtUtc' AND TYPE_NAME(user_type_id)=N'datetime2' AND scale=7 AND is_nullable=1) THEN 1 ELSE 0 END
, CASE WHEN COL_LENGTH(N'dbo.PracticeDrawingUploadIntents',N'AppliedAtLocal') IS NULL THEN 0 ELSE 1 END
, CASE WHEN OBJECT_ID(N'dbo.PracticeWriterIntents',N'U') IS NULL THEN 0 ELSE 1 END
, (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.PracticeWriterIntents',N'U') AND TYPE_NAME(user_type_id)=N'datetime2' AND scale=7
    AND name IN(N'CreatedAtUtc',N'ObservedAtUtc',N'AppliedAtUtc',N'CompletedAtUtc',N'VerifiedAtUtc',N'AvailableAtUtc',N'RecoveryLeaseUntilUtc'))
, CASE WHEN COL_LENGTH(N'dbo.StudentPractices',N'GradeRevision') IS NULL THEN 0 ELSE 1 END
, CASE WHEN COL_LENGTH(N'dbo.PracticeClosureIntents',N'RequiresRemote') IS NULL THEN 0 ELSE 1 END
, CASE WHEN COL_LENGTH(N'dbo.PracticeTopics',N'AuthoringVersion') IS NULL THEN 0 ELSE 1 END
, CASE WHEN OBJECT_ID(N'dbo.PracticeTopicPdfIntents',N'U') IS NULL THEN 0 ELSE 1 END
, CASE WHEN OBJECT_ID(N'dbo.PracticeTopicPdfBudget',N'U') IS NULL THEN 0 ELSE 1 END
FROM dbo.__MigrationHistory;";
                    using (var reader = command.ExecuteReader())
                    {
                        Assert.That(reader.Read(), Is.True);
                        Assert.That(reader.GetInt64(0), Is.EqualTo((long)count));
                        Assert.That(reader.GetString(1), Is.EqualTo(latest));
                        Assert.That(reader.GetInt32(2), Is.EqualTo(count));
                        Assert.That(reader.GetInt32(3), Is.EqualTo(hasThrottle ? 1 : 0));
                        Assert.That(reader.GetInt32(4), Is.EqualTo(publicationColumns));
                        Assert.That(reader.GetInt32(5), Is.EqualTo(130));
                        Assert.That(reader.GetInt32(6), Is.EqualTo(hasDrawing ? 1 : 0));
                        Assert.That(reader.GetInt32(7), Is.EqualTo(hasDrawing ? 1 : 0), "UTC receipt must be nullable datetime2(7).");
                        Assert.That(reader.GetInt32(8), Is.Zero, "Never introduce a new host-local receipt column.");
                        Assert.That(reader.GetInt32(9), Is.EqualTo(hasJournal ? 1 : 0));
                        Assert.That(reader.GetInt32(10), Is.EqualTo(hasJournal ? 7 : 0), "Journal uses seven UTC datetime2(7) timestamps.");
                        Assert.That(reader.GetInt32(11), Is.EqualTo(count >= 50 ? 1 : 0), "Grade revision column begins at50.");
                        Assert.That(reader.GetInt32(12), Is.EqualTo(count >= 50 ? 1 : 0), "Grade proof mode begins at50.");
                        for(int ordinal=13;ordinal<=15;ordinal++) Assert.That(reader.GetInt32(ordinal),Is.EqualTo(count==51?1:0),"Raw PDF schema only at51.");
                        Assert.That(reader.Read(), Is.False);
                    }
                }
            }
            TestContext.Progress.WriteLine("Integrated private SQL migration stage: " + count +
                "; raw throttle=" + hasThrottle + "; publication columns=" + publicationColumns + "; drawing=" + hasDrawing + "; journal=" + hasJournal);
        }

        private static void AssertSnapshotIdentityColumn(string cs, bool present)
        {
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var command = conn.CreateCommand())
                {
                    command.CommandText=@"SELECT COUNT(*) FROM sys.columns c
WHERE c.object_id=OBJECT_ID(N'dbo.StudentWrongQuestionProgresses') AND c.name=N'LastPracticedSnapshotAnswerId'
AND c.is_nullable=1 AND c.system_type_id=56 AND c.default_object_id=0
AND NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns f WHERE f.parent_object_id=c.object_id AND f.parent_column_id=c.column_id)";
                    Assert.That(command.ExecuteScalar(), Is.EqualTo(present?1:0));
                    if (!present)
                    {
                        command.CommandText="SELECT CASE WHEN COL_LENGTH(N'dbo.StudentWrongQuestionProgresses', N'LastPracticedSnapshotAnswerId') IS NULL THEN 1 ELSE 0 END";
                        Assert.That(command.ExecuteScalar(), Is.EqualTo(1));
                    }
                }
            }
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

        [TestCase(0,-1)]
        [TestCase(0,0)]
        [TestCase(0,1)]
        [TestCase(3,-1)]
        [TestCase(3,0)]
        [TestCase(3,1)]
        [TestCase(7,-1)]
        [TestCase(7,0)]
        [TestCase(7,1)]
        public async Task PersistedSqlGraceBoundaryMatchesCasAndSweepAtFirstTickAfterDeadline(int ms,int ticksPastGrace)
        {
            string cs=RouteSqlFixture();
            var student=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6};
            const string a="{\"selectedId\":\"A\"}", b="{\"selectedId\":\"B\"}";
            const string options="{\"options\":[{\"id\":\"A\",\"text\":\"Yes\"},{\"id\":\"B\",\"text\":\"No\"}]}";
            // SQL datetime has fractional steps; use its rehydrated actual value, not
            // an input DateTime before SQL rounds it. No VM/browser timezone is changed.
            int attemptId,questionId;
            using(var db=OpenContext(cs))
            {
                var user=db.Users.Single(x=>x.Username=="hs_khoi6");
                student.UserId=user.Id; student.SchoolId=user.SchoolId; student.ClassId=user.ClassId;
                var q=new Question {Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,CreatedByUserId=student.UserId,
                    QuestionType=QuestionType.SingleChoice,ContentHtml="<p>QA deadline precision</p>",OptionsJson=options,AnswerKeyJson=a};
                var exam=new Exam {Title="QA persisted grace "+ms+"/"+ticksPastGrace,Grade=GradeLevel.Grade6,IsPublished=true,
                    SchoolId=student.SchoolId,CreatedByUserId=student.UserId,AllowStudentViewResult=true};
                var eq=new ExamQuestion {Question=q,Score=1m,OrderIndex=1};
                exam.ExamQuestions.Add(eq); db.Exams.Add(exam); await db.SaveChangesAsync(); questionId=q.Id;
                var expires=new DateTime(2026,12,25,9,0,0).AddMilliseconds(ms);
                var attempt=new ExamAttempt {ExamId=exam.Id,StudentId=student.UserId,ClassId=student.ClassId,StartTime=expires.AddMinutes(-5),
                    ExpiresAt=expires,Status=ExamAttemptStatus.Doing};
                db.ExamAttempts.Add(attempt); await db.SaveChangesAsync(); attemptId=attempt.Id;
                var answer=ExamWorkflowService.NewPinnedAnswer(attemptId,eq,expires.AddSeconds(-1));
                answer.StudentAnswerJson=a; answer.AnswerRevision=1; db.ExamAttemptAnswers.Add(answer); await db.SaveChangesAsync();
            }
            using(var db=OpenContext(cs))
            {
                var persisted=db.ExamAttempts.AsNoTracking().Single(x=>x.Id==attemptId);
                DateTime now=DateTime.SpecifyKind(persisted.ExpiresAt.AddSeconds(30).AddTicks(ticksPastGrace),DateTimeKind.Local);
                var clock=new SqlGraceClock {UtcNow=now.ToUniversalTime()};
                Assert.That(clock.LegacyLocalNow().Ticks,Is.EqualTo(now.Ticks),"Round-trip legacy clock.");
                bool accepts=ticksPastGrace<=0;
                Assert.That(ExamExpiryPolicy.AcceptsAnswers(persisted,clock.LegacyLocalNow()),Is.EqualTo(accepts));
                var service=new ExamWorkflowService(db,new StudentAuth(student),new QuestionStrategyFactory(),clock:clock);
                var save=await service.SaveSingleAnswerAsync(new SaveAnswerInputModel {AttemptId=attemptId,QuestionId=questionId,
                    StudentAnswerJson=b,ExpectedAnswerRevision=1});
                var answer=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==attemptId);
                TestContext.WriteLine("EXAM04 persisted datetime fractional ticks="+(persisted.ExpiresAt.Ticks%TimeSpan.TicksPerSecond)+
                    " grace delta ticks="+ticksPastGrace+" CAS="+save.IsSuccess+" revision="+answer.AnswerRevision);
                Assert.That(save.IsSuccess,Is.EqualTo(accepts),"Actual SQL CAS and exact in-memory grace boundary must agree.");
                Assert.That(answer.StudentAnswerJson,Is.EqualTo(accepts?b:a));
                Assert.That(answer.AnswerRevision,Is.EqualTo(accepts?2L:1L));
                bool swept=await service.FinalizeExpiredAttemptAsync(attemptId);
                Assert.That(swept,Is.EqualTo(!accepts),"Exact locked worker cutoff must agree.");
                var done=db.ExamAttempts.AsNoTracking().Single(x=>x.Id==attemptId);
                Assert.That(done.Status,Is.EqualTo(accepts?ExamAttemptStatus.Doing:ExamAttemptStatus.TimeoutSubmitted));
                if(!accepts)
                {
                    Assert.That(done.TotalScore,Is.EqualTo(1m));
                    Assert.That(done.SubmitTime,Is.EqualTo(persisted.ExpiresAt));
                }
                else Assert.That(done.SubmitTime,Is.Null);
            }
        }

        private sealed class SqlGraceClock : itexam_v2.Helpers.IClock
        {
            public DateTime UtcNow { get; set; }
        }

        [Test]
        public async Task OrderingEditSweepUsesSameExpirySchoolAndVoidHoldWithinCallerTransaction()
        {
            string cs=RouteSqlFixture();
            const string options="{\"items\":[{\"id\":\"A\",\"content\":\"a\"},{\"id\":\"B\",\"content\":\"b\"},{\"id\":\"C\",\"content\":\"c\"}]}";
            const string key="{\"order\":[\"A\",\"B\",\"C\"]}";
            var ids=new System.Collections.Generic.Dictionary<string,int>();
            DateTime expired=DateTime.Now.AddMinutes(-2);
            int questionId;
            using(var db=OpenContext(cs))
            {
                var seed=db.Users.Single(x=>x.Username=="hs_khoi6");
                int school=seed.SchoolId.Value, originalClass=seed.ClassId.Value;
                var teacher=db.Users.Single(x=>x.Username=="gv_tinhoc");
                var foreign=new School {SchoolCode="SWE"+Guid.NewGuid().ToString("N").Substring(0,10),SchoolName="Synthetic transfer school"};
                var foreignClass=new SchoolClass {School=foreign,ClassName="QA transfer",Grade=GradeLevel.Grade6,SchoolYear="2026-2027"};
                string identity=Guid.NewGuid().ToString("N");
                var moved=new AppUser {Username="qa_sweep_"+identity,FullName="Synthetic transferred pupil",
                    Email="qa_sweep_"+identity+"@example.invalid",Role=UserRole.Student,School=foreign,SchoolClass=foreignClass};
                db.Users.Add(moved); await db.SaveChangesAsync();
                var q=new Question {Grade=GradeLevel.Grade6,SchoolId=school,CreatedByUserId=teacher.Id,SubjectId=1,
                    QuestionType=QuestionType.Ordering,ContentHtml="<p>Synthetic ordering sweep</p>",OptionsJson=options,AnswerKeyJson=key};
                db.Questions.Add(q); await db.SaveChangesAsync(); questionId=q.Id;
                foreach(var scenario in new[]{"resolved-original-class","unresolved-school","mismatch-class","unresolved-legacy","voided-doing"})
                {
                    var exam=new Exam {Title="QA ordering edit "+scenario,Grade=GradeLevel.Grade6,SubjectId=1,
                        SchoolId=scenario=="unresolved-school"?(int?)null:school,CreatedByUserId=teacher.Id,IsPublished=true};
                    var eq=new ExamQuestion {QuestionId=q.Id,Question=q,Score=1.25m,OrderIndex=1};
                    exam.ExamQuestions.Add(eq); db.Exams.Add(exam); await db.SaveChangesAsync();
                    var attempt=new ExamAttempt {ExamId=exam.Id,StudentId=moved.Id,
                        ClassId=scenario=="unresolved-legacy"?(int?)null:scenario=="mismatch-class"?foreignClass.Id:originalClass,
                        StartTime=expired.AddMinutes(-5),ExpiresAt=expired,Status=ExamAttemptStatus.Doing,
                        VoidedAtUtc=scenario=="voided-doing"?(DateTime?)DateTime.UtcNow:null};
                    db.ExamAttempts.Add(attempt); await db.SaveChangesAsync();
                    var pin=ExamWorkflowService.NewPinnedAnswer(attempt.Id,eq,expired.AddMinutes(-1));
                    pin.StudentAnswerJson=key; pin.AnswerRevision=3; db.ExamAttemptAnswers.Add(pin);
                    await db.SaveChangesAsync(); ids[scenario]=attempt.Id;
                }
            }
            int resolved=ids["resolved-original-class"];
            foreach(bool commit in new[]{false,true})
            {
                using(var db=OpenContext(cs))
                using(var tx=db.Database.BeginTransaction(System.Data.IsolationLevel.Serializable))
                {
                    var service=new ExamWorkflowService(db,new AuthVerificationService(db,new itexam_v2.Helpers.Session.SessionHelper()),
                        new QuestionStrategyFactory());
                    Assert.That(await service.FinalizeAbandonedAttemptsAsync(questionId,DateTime.Now),Is.False,"Ordinary question must not enqueue any Drive work.");
                    foreach(var pair in ids)
                    {
                        var row=db.ExamAttempts.AsNoTracking().Single(x=>x.Id==pair.Value);
                        var answer=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==pair.Value);
                        bool allowed=pair.Value==resolved;
                        Assert.That(row.Status,Is.EqualTo(allowed?ExamAttemptStatus.TimeoutSubmitted:ExamAttemptStatus.Doing),pair.Key);
                        Assert.That(row.TotalScore,Is.EqualTo(allowed?1.25m:0m),pair.Key);
                        Assert.That(row.SubmitTime.HasValue,Is.EqualTo(allowed),pair.Key);
                        Assert.That(answer.AnswerRevision,Is.EqualTo(3L)); Assert.That(answer.StudentAnswerJson,Is.EqualTo(key));
                        Assert.That(answer.EarnedScore,Is.EqualTo(allowed?1.25m:0m),pair.Key);
                    }
                    // Exact existing teacher edit blocker: held attempts still Doing,
                    // thus the actual editing caller refuses the change and rolls back.
                    Assert.That(await db.ExamAttemptAnswers.AnyAsync(a=>a.QuestionId==questionId && a.Attempt.Status==ExamAttemptStatus.Doing),Is.True);
                    if(commit) tx.Commit(); else tx.Rollback();
                }
                using(var db=OpenContext(cs))
                {
                    foreach(var pair in ids)
                    {
                        var row=db.ExamAttempts.AsNoTracking().Single(x=>x.Id==pair.Value);
                        var answer=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==pair.Value);
                        bool finalized=commit&&pair.Value==resolved;
                        Assert.That(row.Status,Is.EqualTo(finalized?ExamAttemptStatus.TimeoutSubmitted:ExamAttemptStatus.Doing),pair.Key);
                        Assert.That(row.SubmitTime.HasValue,Is.EqualTo(finalized));
                        if(finalized) Assert.That(row.SubmitTime,Is.EqualTo(row.ExpiresAt),"Ordering sweep retains existing expiry timestamp.");
                        Assert.That(answer.StudentAnswerJson,Is.EqualTo(key)); Assert.That(answer.AnswerRevision,Is.EqualTo(3L));
                        Assert.That(answer.EarnedScore,Is.EqualTo(finalized?1.25m:0m));
                    }
                }
            }
            TestContext.WriteLine("EXAM04 ordering edit sweep private SQL: original class survives transfer, unresolved school/class/legacy and void hold, caller-owned rollback intact, no Drive or mutation of held ACKs.");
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

            // GET's service path must never create an attempt, even for a known room.
            using (var db = OpenContext(connectionString))
            {
                var service = Service(db, student);
                Assert.That((await service.ReadExistingAttemptAsync(examId)).IsSuccess, Is.False);
                Assert.That((await service.StartOrResumeAttemptAsync(examId, "incorrect")).IsSuccess, Is.False);
                Assert.That(db.ExamAttempts.Count(a => a.ExamId == examId), Is.Zero);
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
                var service = Service(db, student);
                var read = await service.ReadExistingAttemptAsync(examId);
                Assert.That(read.IsSuccess, Is.True, read.Message);
                Assert.That(read.Data.AttemptId, Is.EqualTo(first.Id));
                var resumed = await service.StartOrResumeAttemptAsync(examId, resumeOnly: true);
                Assert.That(resumed.IsSuccess, Is.True, resumed.Message);
                Assert.That(resumed.Data.AttemptId, Is.EqualTo(first.Id));

                // An expired read cannot grade/submit; an explicit resume command or expiry worker must do it.
                first.ExpiresAt = DateTime.Now.AddMinutes(-2);
                await db.SaveChangesAsync();
                Assert.That((await service.ReadExistingAttemptAsync(examId)).IsSuccess, Is.False);
                using (var verification = OpenContext(connectionString))
                {
                    var unchanged = verification.ExamAttempts.Include(a => a.Answers).Single(a => a.Id == first.Id);
                    Assert.That(unchanged.Status, Is.EqualTo(ExamAttemptStatus.Doing));
                    Assert.That(unchanged.SubmitTime.HasValue, Is.False);
                    Assert.That(unchanged.Answers.Single().AnswerRevision, Is.EqualTo(1L));
                    Assert.That(unchanged.Answers.Single().StudentAnswerJson, Is.EqualTo(committed));
                }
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

                var finalizedRead = await service.ReadExistingAttemptAsync(examId);
                Assert.That(finalizedRead.IsSuccess, Is.True);
                Assert.That(finalizedRead.Data.IsFinalized, Is.True);
                Assert.That(finalizedRead.Data.AttemptId, Is.EqualTo(first.Id));
                Assert.That(db.ExamAttempts.Count(a => a.ExamId == examId), Is.EqualTo(1));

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

        [Test]
        public async Task MalformedStoredMatrixHoldsNewStartAndTeacherPreviewButKeepsPinnedAttempt()
        {
            string cs=RouteSqlFixture();
            var student=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6};
            var teacher=new UserSessionModel {Role=UserRole.Teacher};
            const string a="{\"selectedId\":\"A\"}";
            const string options="{\"options\":[{\"id\":\"A\",\"text\":\"Yes\"},{\"id\":\"B\",\"text\":\"No\"}]}";
            int examId,attemptId,questionId,otherId;
            using(var db=OpenContext(cs))
            {
                var st=db.Users.Single(x=>x.Username=="hs_khoi6"); var t=db.Users.Single(x=>x.Username=="gv_tinhoc");
                student.UserId=st.Id; student.SchoolId=st.SchoolId; student.ClassId=st.ClassId;
                teacher.UserId=t.Id; teacher.SchoolId=t.SchoolId;
                var exam=new Exam {Title="QA matrix history",Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,SubjectId=1,
                    CreatedByUserId=teacher.UserId,IsPublished=true,MaxAttempts=3,QuestionMatrixJson="{\"1\":1}",AllowStudentViewResult=true};
                for(int i=1;i<=2;i++)
                    exam.ExamQuestions.Add(new ExamQuestion {Question=new Question {Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,
                        CreatedByUserId=teacher.UserId,SubjectId=1,QuestionType=QuestionType.SingleChoice,ContentHtml="<p>Matrix "+i+"</p>",
                        OptionsJson=options,AnswerKeyJson=a},Score=1m,OrderIndex=i});
                db.Exams.Add(exam); await db.SaveChangesAsync(); examId=exam.Id;
            }
            using(var db=OpenContext(cs))
            {
                var svc=Service(db,student);
                var start=await svc.StartOrResumeAttemptAsync(examId);
                Assert.That(start.IsSuccess,Is.True,start.Message); Assert.That(start.Data.Questions.Count,Is.EqualTo(1));
                attemptId=start.Data.AttemptId; questionId=start.Data.Questions.Single().QuestionId;
                otherId=db.ExamQuestions.Single(x=>x.ExamId==examId&&x.QuestionId!=questionId).QuestionId;
                var save=await svc.SaveSingleAnswerAsync(new SaveAnswerInputModel {AttemptId=attemptId,QuestionId=questionId,
                    StudentAnswerJson=a,ExpectedAnswerRevision=0});
                Assert.That(save.IsSuccess,Is.True,save.Message);
            }
            foreach(var malformed in new[]{"{\"1\":\"1\"}","{\"1\":1,\"1\":2}","{}","not json"})
            {
                using(var db=OpenContext(cs))
                {
                    var exam=db.Exams.Single(x=>x.Id==examId); exam.QuestionMatrixJson=malformed; await db.SaveChangesAsync();
                    var svc=Service(db,student);
                    var stranger=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,
                        ClassId=student.ClassId,UserId=student.UserId+1000000};
                    var denied=await Service(db,stranger).StartOrResumeAttemptAsync(examId);
                    Assert.That(denied.IsSuccess,Is.False); Assert.That(denied.Message,Does.Contain("Ma trận"));
                    var preview=await Service(db,teacher).BuildExamPreviewForTeacherAsync(examId,teacher);
                    Assert.That(preview.IsSuccess,Is.False); Assert.That(preview.Message,Does.Contain("Ma trận"));
                    var grade=await Service(db,teacher).GradeExamPreviewAsync(new TeacherPreviewGradeInputModel
                    {ExamId=examId,Answers=new System.Collections.Generic.List<TeacherPreviewAnswerItem>
                        {new TeacherPreviewAnswerItem {QuestionId=otherId,StudentAnswerJson=a}}},teacher);
                    Assert.That(grade.IsSuccess,Is.False); Assert.That(grade.Message,Does.Contain("Ma trận"));
                    var resumed=await svc.ReadExistingAttemptAsync(examId);
                    Assert.That(resumed.IsSuccess,Is.True,resumed.Message); Assert.That(resumed.Data.AttemptId,Is.EqualTo(attemptId));
                    Assert.That(resumed.Data.Questions.Single().QuestionId,Is.EqualTo(questionId));
                    Assert.That(resumed.Data.Questions.Single().SavedAnswerVersion,Is.EqualTo("1"));
                    Assert.That(db.ExamAttempts.Count(x=>x.ExamId==examId),Is.EqualTo(1));
                    Assert.That(db.Exams.AsNoTracking().Single(x=>x.Id==examId).QuestionMatrixJson,Is.EqualTo(malformed));
                }
            }
            using(var db=OpenContext(cs))
            {
                var svc=Service(db,student);
                var submitted=await svc.SubmitAndGradeExamAsync(new SubmitExamInputModel {AttemptId=attemptId});
                Assert.That(submitted.IsSuccess,Is.True,submitted.Message); Assert.That(submitted.Data.TotalScore,Is.EqualTo(1m));
                var held=await svc.StartOrResumeAttemptAsync(examId);
                Assert.That(held.IsSuccess,Is.False); Assert.That(held.Message,Does.Contain("Ma trận"));
                Assert.That(db.ExamAttempts.Count(x=>x.ExamId==examId),Is.EqualTo(1));
                var saved=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==attemptId);
                Assert.That(saved.StudentAnswerJson,Is.EqualTo(a)); Assert.That(saved.AnswerRevision,Is.EqualTo(1L)); Assert.That(saved.EarnedScore,Is.EqualTo(1m));
            }
            using(var db=OpenContext(cs))
            {
                var edit=db.Exams.Single(x=>x.Id==examId);
                foreach(var valid in new[]{null,"  ","{\"1\":3}"})
                {
                    edit.QuestionMatrixJson=valid; await db.SaveChangesAsync();
                    var preview=await Service(db,teacher).BuildExamPreviewForTeacherAsync(examId,teacher);
                    Assert.That(preview.IsSuccess,Is.True,preview.Message); Assert.That(preview.Data.Questions.Count,Is.EqualTo(2));
                }
                var second=await Service(db,student).StartOrResumeAttemptAsync(examId);
                Assert.That(second.IsSuccess,Is.True,second.Message); Assert.That(second.Data.Questions.Count,Is.EqualTo(2));
                Assert.That(db.ExamAttempts.Count(x=>x.ExamId==examId),Is.EqualTo(2));
                TestContext.WriteLine("EXAM01 malformed stored matrix new start/teacher preview HOLD, pinned ACK/score remain immutable, valid full-pool/quota-shortage unchanged.");
            }
        }

        [TestCase("retired")]
        [TestCase("removed")]
        [TestCase("expired")]
        [TestCase("legacy")]
        [TestCase("incomplete")]
        public async Task EmptyLivePoolResumesOnlyCompletePinnedDoingAttemptWithoutLosingAcknowledgedAnswer(string scenario)
        {
            string cs=RouteSqlFixture();
            var student=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6};
            const string original="<p>Immutable QA question</p>";
            const string options="{\"options\":[{\"id\":\"A\",\"text\":\"Yes\"},{\"id\":\"B\",\"text\":\"No\"}]}";
            const string a="{\"selectedId\":\"A\"}", b="{\"selectedId\":\"B\"}";
            int examId,questionId,attemptId;
            using(var db=OpenContext(cs))
            {
                var account=db.Users.Single(x=>x.Username=="hs_khoi6");
                student.UserId=account.Id; student.SchoolId=account.SchoolId; student.ClassId=account.ClassId;
                var q=new Question {Grade=GradeLevel.Grade6,SchoolId=student.SchoolId,CreatedByUserId=student.UserId,
                    QuestionType=QuestionType.SingleChoice,ContentHtml=original,OptionsJson=options,AnswerKeyJson=a};
                var exam=new Exam {Title="QA retired live pool "+scenario,Grade=GradeLevel.Grade6,IsPublished=true,MaxAttempts=2,
                    SchoolId=student.SchoolId,CreatedByUserId=student.UserId,AllowStudentViewResult=true,ShuffleOptions=false};
                exam.ExamQuestions.Add(new ExamQuestion {Question=q,Score=1.25m,OrderIndex=1});
                db.Exams.Add(exam); await db.SaveChangesAsync(); examId=exam.Id; questionId=q.Id;
            }
            using(var db=OpenContext(cs))
            {
                var service=Service(db,student);
                var started=await service.StartOrResumeAttemptAsync(examId);
                Assert.That(started.IsSuccess,Is.True,started.Message); attemptId=started.Data.AttemptId;
                var saved=await service.SaveSingleAnswerAsync(new SaveAnswerInputModel {AttemptId=attemptId,QuestionId=questionId,
                    StudentAnswerJson=a,ExpectedAnswerRevision=0});
                Assert.That(saved.IsSuccess,Is.True,saved.Message); Assert.That(saved.Data,Is.EqualTo("1"));
            }
            using(var db=OpenContext(cs))
            {
                var q=db.Questions.Single(x=>x.Id==questionId);
                q.IsActive=false; q.ContentHtml="<p>Changed live question</p>"; q.AnswerKeyJson=b;
                if(scenario=="removed") db.ExamQuestions.Remove(db.ExamQuestions.Single(x=>x.ExamId==examId));
                var answer=db.ExamAttemptAnswers.Single(x=>x.AttemptId==attemptId);
                if(scenario=="legacy") answer.QuestionTypeAtStart=null;
                if(scenario=="incomplete") answer.OptionsJsonAtStart=null;
                if(scenario=="expired") db.ExamAttempts.Single(x=>x.Id==attemptId).ExpiresAt=DateTime.Now.AddMinutes(-2);
                await db.SaveChangesAsync();
            }
            using(var db=OpenContext(cs))
            {
                var foreign=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6,UserId=student.UserId,
                    SchoolId=student.SchoolId+1,ClassId=student.ClassId};
                Assert.That((await Service(db,foreign).ReadExistingAttemptAsync(examId)).IsSuccess,Is.False);
                Assert.That((await Service(db,foreign).StartOrResumeAttemptAsync(examId)).IsSuccess,Is.False);
                var stranger=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6,UserId=student.UserId+1000000,
                    SchoolId=student.SchoolId,ClassId=student.ClassId};
                // New start with no eligible live questions must not manufacture an attempt.
                Assert.That((await Service(db,stranger).StartOrResumeAttemptAsync(examId)).IsSuccess,Is.False);
                var service=Service(db,student);
                var read=await service.ReadExistingAttemptAsync(examId);
                bool hold=scenario=="legacy"||scenario=="incomplete";
                if(hold||scenario=="expired")
                    Assert.That(read.IsSuccess,Is.False);
                else
                {
                    Assert.That(read.IsSuccess,Is.True,read.Message); Assert.That(read.Data.AttemptId,Is.EqualTo(attemptId));
                    var pinned=read.Data.Questions.Single();
                    Assert.That(pinned.ContentHtml,Is.EqualTo(original)); Assert.That(pinned.SavedStudentAnswerJson,Is.EqualTo(a));
                    Assert.That(pinned.SavedAnswerVersion,Is.EqualTo("1"));
                    Assert.That(pinned.MaxScore,Is.EqualTo(1.25m));
                }
                var unmodified=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==attemptId);
                Assert.That(unmodified.StudentAnswerJson,Is.EqualTo(a)); Assert.That(unmodified.AnswerRevision,Is.EqualTo(1L));
                Assert.That(db.ExamAttempts.AsNoTracking().Single(x=>x.Id==attemptId).Status,Is.EqualTo(ExamAttemptStatus.Doing));
                var resumed=await service.StartOrResumeAttemptAsync(examId,resumeOnly:true);
                Assert.That(resumed.IsSuccess,Is.EqualTo(!hold),resumed.Message);
                if(!hold)
                {
                    Assert.That(resumed.Data.AttemptId,Is.EqualTo(attemptId));
                    Assert.That(resumed.Data.IsFinalized,Is.EqualTo(scenario=="expired"));
                    if(scenario!="expired")
                    {
                        Assert.That(resumed.Data.Questions.Single().SavedStudentAnswerJson,Is.EqualTo(a));
                        var submitted=await service.SubmitAndGradeExamAsync(new SubmitExamInputModel {AttemptId=attemptId});
                        Assert.That(submitted.IsSuccess,Is.True,submitted.Message);
                        Assert.That(submitted.Data.TotalScore,Is.EqualTo(1.25m));
                    }
                }
            }
            using(var db=OpenContext(cs))
            {
                var attempt=db.ExamAttempts.AsNoTracking().Single(x=>x.Id==attemptId);
                var answer=db.ExamAttemptAnswers.AsNoTracking().Single(x=>x.AttemptId==attemptId);
                Assert.That(answer.StudentAnswerJson,Is.EqualTo(a)); Assert.That(answer.AnswerRevision,Is.EqualTo(1L));
                bool hold=scenario=="legacy"||scenario=="incomplete";
                Assert.That(attempt.Status,Is.EqualTo(hold?ExamAttemptStatus.Doing:
                    scenario=="expired"?ExamAttemptStatus.TimeoutSubmitted:ExamAttemptStatus.Submitted));
                Assert.That(attempt.TotalScore,Is.EqualTo(hold?0m:1.25m));
                Assert.That(attempt.SubmitTime.HasValue,Is.EqualTo(!hold));
                Assert.That(db.ExamAttempts.Count(x=>x.ExamId==examId),Is.EqualTo(1));
                if(!hold)
                {
                    Assert.That((await Service(db,student).StartOrResumeAttemptAsync(examId)).IsSuccess,Is.False);
                    var result=await Service(db,student).GetAttemptResultAsync(attemptId,student);
                    Assert.That(result.IsSuccess,Is.True,result.Message);
                    Assert.That(result.Data.TotalScore,Is.EqualTo(1.25m));
                }
                TestContext.WriteLine("EXAM01 pinned empty live pool "+scenario+" scope/deadline/ACK/grade invariant pass.");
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


        [Test]
        public async Task ReleasedHistoricalReviewNeverRevealsReusedHiddenQuestionRevision()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for a fresh private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(sql.AttachDBFilename, Is.Empty);
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient") }).Update();

            const string a = "{\"selectedId\":\"A\"}", b = "{\"selectedId\":\"B\"}";
            const string oldOptions = "{\"options\":[{\"id\":\"A\",\"text\":\"Released A\"},{\"id\":\"B\",\"text\":\"Released B\"}]}";
            const string newOptions = "{\"options\":[{\"id\":\"A\",\"text\":\"Unreleased A\"},{\"id\":\"B\",\"text\":\"Unreleased B\",\"isCorrect\":true}]}";
            var student = new UserSessionModel { Role = UserRole.Student, Grade = GradeLevel.Grade6 };
            int questionId, oldExamId, newExamId, legacyExamId, oldAttemptId, newAttemptId, legacyAttemptId, oldSnapshotId, newSnapshotId;
            using (var db = OpenContext(sql.ConnectionString))
            {
                var account = db.Users.Single(u => u.Username == "hs_khoi6");
                student.UserId = account.Id; student.SchoolId = account.SchoolId; student.ClassId = account.ClassId;
                var question = new Question { Grade = GradeLevel.Grade6, SchoolId = student.SchoolId,
                    CreatedByUserId = student.UserId, QuestionType = QuestionType.SingleChoice,
                    ContentHtml = "<p>Released original stem</p>", OptionsJson = oldOptions,
                    AnswerKeyJson = a, ExplanationHtml = "<p>Released original explanation</p>" };
                db.Questions.Add(question);
                await db.SaveChangesAsync();
                questionId = question.Id;
                var now = DateTime.Now.AddHours(-3);
                Func<string,bool,Exam> makeExam = (title, published) => new Exam
                {
                    Title = title, Grade = GradeLevel.Grade6, IsPublished = true, MaxAttempts = 1,
                    SchoolId = student.SchoolId, CreatedByUserId = student.UserId, AllowStudentViewResult = published,
                    ExamQuestions = new System.Collections.Generic.HashSet<ExamQuestion>
                    { new ExamQuestion { QuestionId = questionId, Score = 1m, OrderIndex = 1 } }
                };
                var oldExam = makeExam("QA released original", true);
                var newExam = makeExam("QA hidden revision", false);
                var legacyExam = makeExam("QA released legacy", true);
                db.Exams.AddRange(new[] { oldExam, newExam, legacyExam }); await db.SaveChangesAsync();
                oldExamId=oldExam.Id; newExamId=newExam.Id; legacyExamId=legacyExam.Id;
                Func<int,DateTime,ExamAttempt> makeAttempt = (id, start) => new ExamAttempt
                {
                    ExamId=id, StudentId=student.UserId, ClassId=student.ClassId, StartTime=start,
                    ExpiresAt=start.AddMinutes(30), SubmitTime=start.AddMinutes(5), Status=ExamAttemptStatus.Submitted
                };
                var oldAttempt = makeAttempt(oldExamId, now);
                var newAttempt = makeAttempt(newExamId, now.AddHours(1));
                // Intentional same submitted timestamp: answer ID resolves the release ordering.
                newAttempt.SubmitTime = oldAttempt.SubmitTime;
                var legacyAttempt = makeAttempt(legacyExamId, now.AddHours(2));
                db.ExamAttempts.AddRange(new[] { oldAttempt, newAttempt, legacyAttempt }); await db.SaveChangesAsync();
                oldAttemptId=oldAttempt.Id; newAttemptId=newAttempt.Id; legacyAttemptId=legacyAttempt.Id;
                var oldAnswer = ExamWorkflowService.NewPinnedAnswer(oldAttemptId,
                    new ExamQuestion { QuestionId=questionId, Question=question, Score=1m }, now);
                oldAnswer.StudentAnswerJson=b; oldAnswer.AnswerRevision=1;
                question.ContentHtml="<p>Unreleased revised stem</p>"; question.OptionsJson=newOptions;
                question.AnswerKeyJson=b; question.ExplanationHtml="<p>Unreleased revised explanation</p>";
                var newAnswer = ExamWorkflowService.NewPinnedAnswer(newAttemptId,
                    new ExamQuestion { QuestionId=questionId, Question=question, Score=1m }, now.AddHours(1));
                newAnswer.StudentAnswerJson=a; newAnswer.AnswerRevision=1;
                var legacyAnswer = new ExamAttemptAnswer { AttemptId=legacyAttemptId, QuestionId=questionId,
                    StudentAnswerJson=b, AnswerRevision=7, EarnedScore=0.25m, MaxScoreAtStart=1m };
                legacyAttempt.TotalScore=0.25m;
                db.ExamAttemptAnswers.AddRange(new[] { oldAnswer, newAnswer, legacyAnswer }); await db.SaveChangesAsync();
                oldSnapshotId=oldAnswer.Id; newSnapshotId=newAnswer.Id;
                db.StudentWrongQuestionProgresses.Add(new StudentWrongQuestionProgress { StudentId=student.UserId, QuestionId=questionId,
                    PracticeAttempts=4, CorrectPracticeCount=2, IsMastered=true, LastWrongAtUtc=DateTime.UtcNow.AddDays(-1),
                    LastPracticedAtUtc=DateTime.UtcNow, LastPracticedSnapshotAnswerId=null });
                await db.SaveChangesAsync();
            }

            using (var db = OpenContext(sql.ConnectionString))
            {
                var workflow = Service(db, student);
                var review = await workflow.GetAttemptResultAsync(oldAttemptId, student);
                Assert.That(review.IsSuccess, Is.True, review.Message);
                Assert.That(review.Data.QuestionReviews.Single().AnswerKeyJson, Is.EqualTo(a));
                var hidden = await workflow.GetAttemptResultAsync(newAttemptId, student);
                Assert.That(hidden.IsSuccess, Is.True, hidden.Message);
                Assert.That(hidden.Data.ResultWithheld, Is.True);
                Assert.That(hidden.Data.QuestionReviews, Is.Empty);
                var legacy = await workflow.GetAttemptResultAsync(legacyAttemptId, student);
                Assert.That(legacy.IsSuccess, Is.True, legacy.Message);
                var row = legacy.Data.QuestionReviews.Single();
                Assert.That(row.HistoricalContentUnavailable, Is.True);
                Assert.That(new[] { row.ContentHtml,row.OptionsJson,row.AnswerKeyJson,row.ExplanationHtml }, Is.All.Null);
                Assert.That(row.StudentAnswerJson, Is.EqualTo(b));
                Assert.That(row.EarnedScore, Is.EqualTo(0.25m)); Assert.That(legacy.Data.TotalScore, Is.EqualTo(0.25m));
                var staff = await workflow.GetAttemptResultAsync(legacyAttemptId, new UserSessionModel { Role=UserRole.Admin });
                Assert.That(staff.IsSuccess, Is.True, staff.Message);
                Assert.That(staff.Data.QuestionReviews.Single().AnswerKeyJson, Is.EqualTo(b), "Authorized staff legacy behavior remains unchanged.");

                var practice = new WrongQuestionPracticeService(db, new QuestionStrategyFactory());
                var page = await practice.GetWrongQuestionsAsync(student, oldExamId, true);
                Assert.That(page.IsSuccess, Is.True, page.Message);
                var item = page.Data.Items.Single(x=>x.QuestionId==questionId);
                Assert.That(item.ContentHtml, Does.Contain("Released original stem"));
                Assert.That(item.ClientOptionsJson, Does.Contain("Released A").And.Not.Contain("Unreleased").And.Not.Contain("isCorrect"));
                Assert.That(item.WrongTimesInExams, Is.EqualTo(1));
                Assert.That(item.SnapshotAnswerId, Is.EqualTo(oldSnapshotId));
                Assert.That(item.IsMastered, Is.False, "Legacy unknown identity cannot imply mastery.");
                Assert.That(item.PracticeAttempts, Is.EqualTo(4)); Assert.That(item.CorrectPracticeCount, Is.EqualTo(2));
                Assert.That(page.Data.ExamFilters.Any(x=>x.ExamId==newExamId||x.ExamId==legacyExamId), Is.False);
                var wrong = await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel { QuestionId=questionId, SnapshotAnswerId=oldSnapshotId, StudentAnswerJson=b }, student);
                Assert.That(wrong.IsSuccess, Is.True, wrong.Message); Assert.That(wrong.Data.IsCorrect, Is.False);
                Assert.That(wrong.Data.ExplanationHtml, Is.EqualTo("<p>Released original explanation</p>"));
                var right = await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel { QuestionId=questionId, SnapshotAnswerId=oldSnapshotId, StudentAnswerJson=a }, student);
                Assert.That(right.IsSuccess, Is.True, right.Message); Assert.That(right.Data.IsCorrect, Is.True);
                Assert.That(right.Data.PracticeAttempts, Is.EqualTo(6));
                Assert.That(right.Data.SnapshotAnswerId, Is.EqualTo(oldSnapshotId));
                Assert.That(right.Data.IsMastered, Is.True);
                var foreign = new UserSessionModel { Role=UserRole.Student, UserId=student.UserId+999999, SchoolId=student.SchoolId, Grade=student.Grade };
                Assert.That((await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel { QuestionId=questionId, SnapshotAnswerId=oldSnapshotId, StudentAnswerJson=b }, foreign)).IsSuccess, Is.False);
                Assert.That((await workflow.GetAttemptResultAsync(newAttemptId, foreign)).IsSuccess, Is.False);

                var dashboard = new itexam_v2.Services.Dashboard.DashboardService(db, new StudentAuth(student),
                    new GoogleDriveStorageProvider(() => { throw new InvalidOperationException("No Drive access in disclosure fixture."); }));
                var catalog = await workflow.GetAvailableExamsForStudentAsync(student);
                Assert.That(catalog.Data.Single(x=>x.ExamId==newExamId).HighestScore, Is.Null);
                Assert.That(catalog.Data.Single(x=>x.ExamId==legacyExamId).HighestScore, Is.EqualTo(0.25m));
                var history = await dashboard.GetStudentExamHistoryAsync(student, 1);
                Assert.That(history.Data.Attempts.Single(x=>x.AttemptId==newAttemptId).TotalScore, Is.Null);
                Assert.That(history.Data.Attempts.Single(x=>x.AttemptId==legacyAttemptId).TotalScore, Is.EqualTo(0.25m));
                Assert.That((await dashboard.ExportExamResultsAsync(newExamId, student)).IsSuccess, Is.False);
                Assert.That((await workflow.GetAttemptPracticeGradeDetailsAsync(newAttemptId, student)).IsSuccess, Is.False);

                // Hidden guessed ID and legacy browser without identity do not mutate practice.
                foreach (int invalidSnapshot in new[] { 0, newSnapshotId })
                    Assert.That((await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel
                        { QuestionId=questionId, SnapshotAnswerId=invalidSnapshot, StudentAnswerJson=b }, student)).Message,
                        Is.EqualTo(WrongQuestionPracticeService.StaleSnapshotMessage));
                // The later snapshot becomes eligible despite equal submit timestamps. Old mastery
                // does not carry over and the old rendered page must reload without a practice write.
                db.Exams.Single(x=>x.Id==newExamId).AllowStudentViewResult=true; await db.SaveChangesAsync();
                var newerPage = await practice.GetWrongQuestionsAsync(student, null, true);
                var newerItem = newerPage.Data.Items.Single(x=>x.QuestionId==questionId);
                Assert.That(newerItem.SnapshotAnswerId, Is.EqualTo(newSnapshotId));
                Assert.That(newerItem.IsMastered, Is.False);
                Assert.That(newerItem.PracticeAttempts, Is.EqualTo(6));
                Assert.That((await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel
                    { QuestionId=questionId, SnapshotAnswerId=oldSnapshotId, StudentAnswerJson=a }, student)).Message,
                    Is.EqualTo(WrongQuestionPracticeService.StaleSnapshotMessage));
                db.Exams.Single(x=>x.Id==newExamId).AllowStudentViewResult=false; await db.SaveChangesAsync();
                Assert.That((await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel
                    { QuestionId=questionId, SnapshotAnswerId=newSnapshotId, StudentAnswerJson=b }, student)).Message,
                    Is.EqualTo(WrongQuestionPracticeService.StaleSnapshotMessage));
                db.Exams.Single(x=>x.Id==oldExamId).AllowStudentViewResult=false; await db.SaveChangesAsync();
                Assert.That((await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel
                    { QuestionId=questionId, SnapshotAnswerId=oldSnapshotId, StudentAnswerJson=a }, student)).Message,
                    Is.EqualTo(WrongQuestionPracticeService.StaleSnapshotMessage));
                var unchanged = await db.StudentWrongQuestionProgresses.AsNoTracking().SingleAsync(x=>x.StudentId==student.UserId&&x.QuestionId==questionId);
                Assert.That(unchanged.PracticeAttempts, Is.EqualTo(6));
                Assert.That(unchanged.LastPracticedSnapshotAnswerId, Is.EqualTo(oldSnapshotId));
                db.Exams.Single(x=>x.Id==newExamId).AllowStudentViewResult=true; await db.SaveChangesAsync();
                var nowReleased = await practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel { QuestionId=questionId, SnapshotAnswerId=newSnapshotId, StudentAnswerJson=b }, student);
                Assert.That(nowReleased.IsSuccess, Is.True, nowReleased.Message); Assert.That(nowReleased.Data.IsCorrect, Is.True);
                Assert.That(nowReleased.Data.ExplanationHtml, Is.EqualTo("<p>Unreleased revised explanation</p>"));
                Assert.That(nowReleased.Data.SnapshotAnswerId, Is.EqualTo(newSnapshotId));
                Assert.That(nowReleased.Data.PracticeAttempts, Is.EqualTo(7));
            }
            await AssertConcurrentPracticePolicyChangeWaitsAsync(sql.ConnectionString,student,questionId,newSnapshotId,newExamId,oldExamId,b);
            using (var db = OpenContext(sql.ConnectionString))
            {
                var attempts=db.ExamAttempts.AsNoTracking().Where(x=>x.Id==oldAttemptId||x.Id==newAttemptId||x.Id==legacyAttemptId).ToList();
                Assert.That(attempts.Single(x=>x.Id==legacyAttemptId).TotalScore, Is.EqualTo(0.25m));
                Assert.That(attempts.All(x=>x.Status==ExamAttemptStatus.Submitted), Is.True);
                var answers=db.ExamAttemptAnswers.AsNoTracking().Where(x=>x.AttemptId==oldAttemptId||x.AttemptId==newAttemptId||x.AttemptId==legacyAttemptId).ToList();
                Assert.That(answers.Single(x=>x.AttemptId==oldAttemptId).StudentAnswerJson, Is.EqualTo(b));
                Assert.That(answers.Single(x=>x.AttemptId==newAttemptId).AnswerKeyJsonAtStart, Is.EqualTo(b));
                Assert.That(answers.Single(x=>x.AttemptId==legacyAttemptId).AnswerRevision, Is.EqualTo(7));
                Assert.That(answers.Single(x=>x.AttemptId==legacyAttemptId).EarnedScore, Is.EqualTo(0.25m));
                Assert.That(answers.Single(x=>x.AttemptId==legacyAttemptId).QuestionTypeAtStart, Is.Null);
                var progress = db.StudentWrongQuestionProgresses.AsNoTracking().Single(x=>x.StudentId==student.UserId&&x.QuestionId==questionId);
                Assert.That(progress.LastPracticedSnapshotAnswerId, Is.EqualTo(newSnapshotId));
                Assert.That(progress.PracticeAttempts, Is.EqualTo(8));
                TestContext.WriteLine("EXAM03 synthetic released historical snapshot, hidden reused revision, legacy receipt, catalog/history, student export denial, snapshot-bound stale/revoked/unknown denied, same-timestamp identity mastery, concurrent policy SQL locks: pass; official scores/revisions unchanged.");
            }
        }

        private static async Task AssertConcurrentPracticePolicyChangeWaitsAsync(string cs, UserSessionModel student,
            int questionId, int snapshotId, int releasedExam, int withheldExam, string answer)
        {
            using (var db = OpenContext(cs))
            using (var barrier = new PracticeSnapshotReadBarrier(db))
            {
                DbInterception.Add(barrier);
                Task<model_Result<WrongQuestionPracticeCheckResultViewModel>> check = null;
                try
                {
                    var practice = new WrongQuestionPracticeService(db, new QuestionStrategyFactory());
                    check=Task.Run(()=>practice.CheckPracticeAnswerAsync(new WrongQuestionPracticeCheckInputModel
                        { QuestionId=questionId, SnapshotAnswerId=snapshotId, StudentAnswerJson=answer },student));
                    Assert.That(await Task.Run(()=>barrier.Loaded.Wait(TimeSpan.FromSeconds(15))), Is.True,
                        "Expected synthetic SQL snapshot read in grading transaction.");
                    foreach (var change in new[] { new { Id=releasedExam, Release=false }, new { Id=withheldExam, Release=true } })
                    {
                        using (var conn = new SqlConnection(cs))
                        {
                            conn.Open();
                            using (var tran=conn.BeginTransaction())
                            using (var command=conn.CreateCommand())
                            {
                                command.Transaction=tran;
                                command.CommandText="SET LOCK_TIMEOUT 1000; UPDATE dbo.Exams SET AllowStudentViewResult=@release WHERE Id=@id";
                                command.Parameters.AddWithValue("@id",change.Id); command.Parameters.AddWithValue("@release",change.Release);
                                try
                                {
                                    var denied=Assert.Throws<SqlException>(()=>command.ExecuteNonQuery(),
                                        "Concurrent revoke/release must wait until the selected practice transaction commits.");
                                    Assert.That(denied.Number, Is.EqualTo(1222));
                                }
                                finally { tran.Rollback(); }
                            }
                        }
                    }
                }
                finally
                {
                    barrier.Resume.Set();
                    try
                    {
                        if(check!=null)
                        {
                            var result=await check;
                            Assert.That(result.IsSuccess, Is.True, result.Message);
                            Assert.That(result.Data.SnapshotAnswerId, Is.EqualTo(snapshotId));
                        }
                    }
                    finally { DbInterception.Remove(barrier); }
                }
            }
        }

        private sealed class PracticeSnapshotReadBarrier : DbCommandInterceptor, IDisposable
        {
            private readonly ItExamDbContext _context;
            internal readonly ManualResetEventSlim Loaded=new ManualResetEventSlim(false);
            internal readonly ManualResetEventSlim Resume=new ManualResetEventSlim(false);
            internal PracticeSnapshotReadBarrier(ItExamDbContext context) { _context=context; }

            public override void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> context)
            {
                if(command.Transaction==null||!context.DbContexts.Any(c=>c==_context)||
                    !command.CommandText.Contains("ContentHtmlAtStart")||!command.CommandText.Contains("AllowStudentViewResult")) return;
                Loaded.Set();
                if(!Resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Synthetic practice lock test barrier.");
            }

            public void Dispose() { Loaded.Dispose(); Resume.Dispose(); }
        }

        [Test]
        public void StateChangingNavigationActionsRequirePostRoleAndCsrf()
        {
            foreach (var entry in new[]
            {
                Tuple.Create(typeof(ExamController), nameof(ExamController.StartExam)),
                Tuple.Create(typeof(PracticeController), nameof(PracticeController.OpenWorkspace)),
                Tuple.Create(typeof(ExamController), nameof(ExamController.OpenOriginalPractice)),
                Tuple.Create(typeof(LessonController), nameof(LessonController.StudyStart)),
                Tuple.Create(typeof(TeacherExamController), nameof(TeacherExamController.FilterExams))
            })
            {
                var method = entry.Item1.GetMethod(entry.Item2);
                Assert.That(method.IsDefined(typeof(HttpPostAttribute), true), Is.True, entry.Item2);
                Assert.That(method.IsDefined(typeof(HttpGetAttribute), true), Is.False, entry.Item2);
                Assert.That(method.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), true), Is.True, entry.Item2);
                Assert.That(method.IsDefined(typeof(CustomAuthAttribute), true) ||
                    entry.Item1.IsDefined(typeof(CustomAuthAttribute), true), Is.True, entry.Item2);

                // Use MVC's actual reflected async selector, not just attribute presence.
                var descriptor = new ReflectedAsyncControllerDescriptor(entry.Item1);
                var previous = HttpContext.Current;
                try
                {
                    foreach (var verb in new[] { "GET", "HEAD", "POST" })
                    {
                        var request = new HttpContext(new RouteWorkerRequest(verb));
                        HttpContext.Current = request;
                        var context = new ControllerContext(new HttpContextWrapper(request), new RouteData(), new RouteFixtureController());
                        var selected = descriptor.FindAction(context, entry.Item2);
                        if (verb != "POST")
                        {
                            Assert.That(selected, Is.Not.Null, entry.Item2 + " " + verb);
                            Assert.That(selected, Is.Not.TypeOf<TaskAsyncActionDescriptor>(), "Wrong verb cannot select the async command.");
                            Assert.That(selected.IsDefined(typeof(AcceptVerbsAttribute), true), Is.True);
                            Assert.That(selected.IsDefined(typeof(HttpPostAttribute), true), Is.False);
                            Assert.That(selected.IsDefined(typeof(CustomAuthAttribute), true), Is.True,
                                "Wrong verb keeps route role checks and cannot invoke the POST service.");
                        }
                        else
                        {
                            Assert.That(selected, Is.TypeOf<TaskAsyncActionDescriptor>());
                            var csrf = FilterProviders.Providers.GetFilters(context, selected)
                                .Select(filter => filter.Instance).OfType<ValidateAntiForgeryTokenAttribute>().Single();
                            Assert.Throws<HttpAntiForgeryException>(() => csrf.OnAuthorization(new AuthorizationContext(context, selected)),
                                entry.Item2 + " must reject missing cookie/form token");
                        }
                    }
                }
                finally { HttpContext.Current = previous; }
            }
            var readExam = typeof(ExamController).GetMethod(nameof(ExamController.TakeExam));
            Assert.That(readExam.IsDefined(typeof(HttpGetAttribute), true), Is.True);
            Assert.That(readExam.GetParameters().Select(parameter => parameter.Name), Is.EqualTo(new[] { "id" }));
            Assert.That(typeof(PracticeController).GetMethod(nameof(PracticeController.Workspace))
                .IsDefined(typeof(HttpGetAttribute), true), Is.True);
            Assert.That(typeof(ExamController).GetMethod(nameof(ExamController.StartExam)).GetParameters()
                .Any(parameter => string.Equals(parameter.Name, "accessCode", StringComparison.OrdinalIgnoreCase)), Is.False);
            Assert.That(typeof(LessonController).GetMethod(nameof(LessonController.Study))
                .IsDefined(typeof(HttpGetAttribute), true), Is.True);
            Assert.That(typeof(TeacherExamController).GetMethod(nameof(TeacherExamController.FilterExams)).GetParameters(), Is.Empty,
                "Teacher code search must not bind query parameters.");
            var filterForm = new System.Collections.Specialized.NameValueCollection
                { { "Grade", "6" }, { "IsPublished", "true" }, { "Keyword", "qa fixture" } };
            Assert.That(TeacherExamController.TryReadExamFilterForm(filterForm, out var parsedFilter), Is.True);
            Assert.That(parsedFilter.Grade, Is.EqualTo(GradeLevel.Grade6));
            Assert.That(parsedFilter.IsPublished, Is.True);
            Assert.That(parsedFilter.Keyword, Is.EqualTo("qa fixture"));
            filterForm.Add("Keyword", "other");
            Assert.That(TeacherExamController.TryReadExamFilterForm(filterForm, out _), Is.False);

            var route = new RouteData();
            route.Values["controller"] = "Exam";
            route.Values["action"] = "StartExam";
            Assert.That(ExpiredFormFilter.SensitiveRecoveryController(route), Is.EqualTo("Exam"));
            route.Values["controller"] = "TeacherExam";
            route.Values["action"] = "FilterExams";
            Assert.That(ExpiredFormFilter.SensitiveRecoveryController(route), Is.EqualTo("TeacherExam"));
            route.Values["action"] = "PreviewExam";
            Assert.That(ExpiredFormFilter.SensitiveRecoveryController(route), Is.Null);
            Assert.That(ExpiredFormFilter.HasSensitiveRoomQuery("/Exam/TakeExam/1?ACCESSCODE=qa"), Is.True);
            Assert.That(ExpiredFormFilter.HasSensitiveRoomQuery("/TeacherExam/FilterExams?Keyword=qa"), Is.True);
            Assert.That(ExpiredFormFilter.HasSensitiveRoomQuery("/Exam/TakeExam/1?resumeOnly=true"), Is.False);
        }

        private sealed class RouteFixtureController : Controller { }
        private sealed class RouteWorkerRequest : SimpleWorkerRequest
        {
            private readonly string _verb;
            internal RouteWorkerRequest(string verb) : base("/", AppDomain.CurrentDomain.BaseDirectory, "route-fixture", "", new StringWriter()) { _verb = verb; }
            public override string GetHttpVerbName() => _verb;
        }

        [Test]
        public async Task RoomCodeFailuresAreScopedToStudentAndExamAndExpire()
        {
            string connectionString = RouteSqlFixture();
            int student = 100000000 + Math.Abs(Guid.NewGuid().GetHashCode() % 10000000);
            int exam = 200000000 + Math.Abs(Guid.NewGuid().GetHashCode() % 10000000);
            Func<int, int, string, Task<RoomCodeAttemptLimiter.Decision>> check = async (studentId, examId, value) =>
            {
                using (var db = OpenContext(connectionString))
                    return await RoomCodeAttemptLimiter.CheckAsync(db, studentId, examId, "Room", value);
            };

            // Separate EF contexts and SQL connections represent different IIS requests/workers.
            var decisions = await Task.WhenAll(Enumerable.Range(0, RoomCodeAttemptLimiter.MaxFailures + 4)
                .Select(_ => Task.Run(() => check(student, exam, "wrong"))));
            Assert.That(decisions.Count(d => d == RoomCodeAttemptLimiter.Decision.Incorrect),
                Is.EqualTo(RoomCodeAttemptLimiter.MaxFailures));
            Assert.That(decisions.Count(d => d == RoomCodeAttemptLimiter.Decision.Throttled), Is.EqualTo(4));
            Assert.That(await check(student, exam, "Room"), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Throttled));
            Assert.That(await check(student + 1, exam, " room "), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Allowed));
            Assert.That(await check(student, exam + 1, "ROOM"), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Allowed));
            using (var db = OpenContext(connectionString))
            {
                var key = RoomCodeAttemptLimiter.BucketKey(student, exam);
                Assert.That(db.Database.SqlQuery<int>("SELECT AttemptCount FROM dbo.LocalLoginThrottleBuckets WHERE BucketKey=@p0", key).Single(),
                    Is.EqualTo(RoomCodeAttemptLimiter.MaxFailures));
                db.Database.ExecuteSqlCommand("UPDATE dbo.LocalLoginThrottleBuckets SET ExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE BucketKey=@p0", key);
            }
            Assert.That(await check(student, exam, "Room"), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Allowed));
            Assert.That(await check(student, exam, new string('x', 4096)), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Incorrect));
            Assert.That(await check(student, exam, "Room"), Is.EqualTo(RoomCodeAttemptLimiter.Decision.Allowed));
        }

        private static string RouteSqlFixture()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for a private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient") }).Update();
            return sql.ConnectionString;
        }

        [Test]
        public async Task LessonQuizMalformedAuthoringAndStudentSubmissionNeverMutateStoredQuizOrAttempts()
        {
            string cs = RouteSqlFixture();
            var teacher = new UserSessionModel { Role=UserRole.Teacher };
            var student = new UserSessionModel { Role=UserRole.Student, Grade=GradeLevel.Grade6 };
            const string valid = "[{\"Id\":\"q1\",\"QuestionType\":1,\"Content\":\"Tiếng Việt <code>😀\",\"Options\":[{\"Id\":\"A\",\"Text\":\"Một\"},{\"Id\":\"B\",\"Text\":\"Hai\"},{\"Id\":\"C\",\"Text\":\"\"}],\"CorrectOptionIds\":[\"B\"],\"Explanation\":\"Giải thích <literal>\"}]";
            const string legacy = "[{'id':'old','questionType':'SingleChoice','content':'Old literal','options':[{'id':'X','text':'x'},{'id':'Y','text':'y'}],'correctOptionIds':['Y'],'legacyLabel':'keep'}]";
            const string title = "Synthetic lesson quiz boundary";
            int lessonId, legacyId;
            using(var db=OpenContext(cs))
            {
                var t=db.Users.Single(u=>u.Username=="gv_tinhoc");
                var st=db.Users.Single(u=>u.Username=="hs_khoi6");
                teacher.UserId=t.Id; teacher.SchoolId=t.SchoolId;
                student.UserId=st.Id; student.SchoolId=st.SchoolId; student.ClassId=st.ClassId;
                var service=new LessonService(db,new StudentAuth(teacher));
                var created=await service.SaveLessonByTeacherAsync(new itexam_v2.Models.Lessons.LessonUpsertViewModel
                {
                    Title=title, ContentHtml="<p>Original lesson</p>", Grade=GradeLevel.Grade6,
                    ContentType=LessonContentType.RichText, SubjectId=1, IsPublished=true,
                    QuizQuestionsJson=valid
                });
                Assert.That(created.IsSuccess, Is.True, created.Message);
                lessonId=created.Data;
                var historical=new Lesson
                {
                    Title="Synthetic old quiz", ContentHtml="<p>Old lesson</p>", Grade=GradeLevel.Grade6,
                    ContentType=LessonContentType.RichText, SchoolId=teacher.SchoolId, SubjectId=1,
                    CreatedByUserId=teacher.UserId, IsPublished=true, QuizQuestionsJson=legacy
                };
                db.Lessons.Add(historical); await db.SaveChangesAsync(); legacyId=historical.Id;
            }

            string original, legacyToken;
            int passedId, unansweredId, legacyPassedId;
            using(var db=OpenContext(cs))
            {
                original=db.Lessons.AsNoTracking().Single(l=>l.Id==lessonId).QuizQuestionsJson;
                var service=new LessonService(db,new StudentAuth(student));
                var token=(await service.GetLessonDetailAsync(lessonId,student)).Data.QuizVersionToken;
                legacyToken=(await service.GetLessonDetailAsync(legacyId,student)).Data.QuizVersionToken;
                var passed=await service.SubmitLessonQuizAsync(new LessonQuizSubmitRequest
                {
                    LessonId=lessonId, QuizVersionToken=token, Answers=new System.Collections.Generic.List<LessonQuizAnswerInput>
                    {new LessonQuizAnswerInput {QuestionId="q1",SelectedOptionIds=new System.Collections.Generic.List<string>{"B"}}}
                });
                Assert.That(passed.IsSuccess, Is.True, passed.Message); Assert.That(passed.Data.Score,Is.EqualTo(10m)); passedId=passed.Data.AttemptId;
                var unanswered=await service.SubmitLessonQuizAsync(new LessonQuizSubmitRequest
                {
                    LessonId=lessonId, QuizVersionToken=token, Answers=new System.Collections.Generic.List<LessonQuizAnswerInput>
                    {new LessonQuizAnswerInput {QuestionId="q1",SelectedOptionIds=null}}
                });
                Assert.That(unanswered.IsSuccess,Is.True,unanswered.Message); Assert.That(unanswered.Data.Score,Is.Zero);
                unansweredId=unanswered.Data.AttemptId;
                var prior=await service.SubmitLessonQuizAsync(new LessonQuizSubmitRequest
                {
                    LessonId=legacyId, QuizVersionToken=legacyToken, Answers=new System.Collections.Generic.List<LessonQuizAnswerInput>
                    {new LessonQuizAnswerInput {QuestionId="old",SelectedOptionIds=new System.Collections.Generic.List<string>{"Y"}}}
                });
                Assert.That(prior.IsSuccess,Is.True,prior.Message); Assert.That(prior.Data.Score,Is.EqualTo(10m)); legacyPassedId=prior.Data.AttemptId;
                Assert.That(db.Lessons.AsNoTracking().Single(l=>l.Id==legacyId).QuizQuestionsJson,Is.EqualTo(legacy));
            }

            using(var db=OpenContext(cs))
            {
                var service=new LessonService(db,new StudentAuth(teacher));
                foreach(var invalid in new[] { "null", valid.Replace("\"QuestionType\":1","\"QuestionType\":1,\"questiontype\":2"),
                    valid.Replace("\"QuestionType\":1","\"QuestionType\":\"1\""), valid.Replace("\"CorrectOptionIds\":[\"B\"]","\"CorrectOptionIds\":[\"UNKNOWN\"]"),
                    valid+new string(' ',LessonLearningPath.MaxQuizJsonLength) })
                {
                    var result=await service.SaveLessonByTeacherAsync(new itexam_v2.Models.Lessons.LessonUpsertViewModel
                    {Id=lessonId, Title="Should not replace title",ContentHtml="<p>Should not replace body</p>",Grade=GradeLevel.Grade6,
                        ContentType=LessonContentType.RichText, SubjectId=1, QuizQuestionsJson=invalid});
                    Assert.That(result.IsSuccess,Is.False);
                }
                var unchanged=db.Lessons.AsNoTracking().Single(l=>l.Id==lessonId);
                Assert.That(unchanged.Title,Is.EqualTo(title)); Assert.That(unchanged.ContentHtml,Is.EqualTo("<p>Original lesson</p>"));
                Assert.That(unchanged.QuizQuestionsJson,Is.EqualTo(original));
                Assert.That(db.StudentLessonQuizAttempts.Count(a=>a.LessonId==lessonId),Is.EqualTo(2));
            }

            using(var db=OpenContext(cs))
            {
                var service=new LessonService(db,new StudentAuth(student));
                var token=(await service.GetLessonDetailAsync(lessonId,student)).Data.QuizVersionToken;
                Func<string,string[],LessonQuizAnswerInput> ans=(id,options)=>new LessonQuizAnswerInput
                {QuestionId=id,SelectedOptionIds=options.ToList()};
                foreach(var bad in new[]
                {
                    new[]{ans("unknown",new[]{"A"})},
                    new[]{ans("q1",new[]{"unknown"})},
                    new[]{ans("q1",new[]{"A","B"})},
                    new[]{ans("q1",new[]{"B","b"})},
                    new[]{ans("q1",new[]{"A"}),ans("Q1",new[]{"B"})},
                    new[]{ans(new string('q',129),new[]{"A"})},
                    Enumerable.Range(1,51).Select(i=>ans("q"+i,new[]{"A"})).ToArray()
                })
                {
                    var denied=await service.SubmitLessonQuizAsync(new LessonQuizSubmitRequest {LessonId=lessonId,QuizVersionToken=token,Answers=bad.ToList()});
                    Assert.That(denied.IsSuccess,Is.False);
                }
                Assert.That(db.StudentLessonQuizAttempts.Count(a=>a.LessonId==lessonId),Is.EqualTo(2));
                Assert.That(db.StudentLessonQuizAttempts.Single(a=>a.Id==passedId).Score,Is.EqualTo(10m));
                Assert.That(db.StudentLessonQuizAttempts.Single(a=>a.Id==unansweredId).Score,Is.Zero);

                // Deliberately seed ambiguous historic data in private SQL only. Old grade history
                // must survive failed read/grade/teacher edit rather than being silently reset.
                var historic=db.Lessons.Single(l=>l.Id==legacyId);
                historic.QuizQuestionsJson=legacy.Replace("['Y']","[]"); await db.SaveChangesAsync();
            }
            using(var db=OpenContext(cs))
            {
                string badHistory=legacy.Replace("['Y']","[]");
                var studentService=new LessonService(db,new StudentAuth(student));
                var detail=await studentService.GetLessonDetailAsync(legacyId,student);
                Assert.That(detail.IsSuccess,Is.True,detail.Message);
                Assert.That(detail.Data.QuizUnavailable,Is.True);
                Assert.That(detail.Data.QuizQuestions,Is.Empty);
                Assert.That(detail.Data.BestQuizScore,Is.EqualTo(10m));
                Assert.That((await studentService.SubmitLessonQuizAsync(new LessonQuizSubmitRequest {LessonId=legacyId,QuizVersionToken=legacyToken})).IsSuccess,Is.False);
                var teacherService=new LessonService(db,new StudentAuth(teacher));
                foreach(var attemptedRepair in new[] { "", valid })
                {
                    var refused=await teacherService.SaveLessonByTeacherAsync(new itexam_v2.Models.Lessons.LessonUpsertViewModel
                    {Id=legacyId,Title="Must retain history",ContentHtml="<p>new</p>",Grade=GradeLevel.Grade6,
                        ContentType=LessonContentType.RichText, SubjectId=1, QuizQuestionsJson=attemptedRepair});
                    Assert.That(refused.IsSuccess,Is.False);
                }
                Assert.That(db.Lessons.AsNoTracking().Single(l=>l.Id==legacyId).QuizQuestionsJson,Is.EqualTo(badHistory));
                Assert.That(db.StudentLessonQuizAttempts.Count(a=>a.LessonId==legacyId),Is.EqualTo(1));
                Assert.That(db.StudentLessonQuizAttempts.Single(a=>a.Id==legacyPassedId).Score,Is.EqualTo(10m));
                TestContext.WriteLine("EXAM05 private lesson quiz strict authoring/student submissions no mutation, legacy literal play unchanged, malformed historical quiz hold preserves prior score/bytes.");
            }
        }

        [Test]
        public async Task LessonQuizVersionBindsExactRevisionAndConcurrentTeacherEditBeforeSqlGrade()
        {
            string cs=RouteSqlFixture();
            var teacher=new UserSessionModel {Role=UserRole.Teacher};
            var student=new UserSessionModel {Role=UserRole.Student,Grade=GradeLevel.Grade6};
            const string quiz="[{\"Id\":\"q1\",\"QuestionType\":1,\"Content\":\"Version A\",\"Options\":[{\"Id\":\"A\",\"Text\":\"a\"},{\"Id\":\"B\",\"Text\":\"b\"}],\"CorrectOptionIds\":[\"A\"]}]";
            const string title="Synthetic quiz revision";
            Func<int?,string,decimal,itexam_v2.Models.Lessons.LessonUpsertViewModel> model=(lessonKey,json,pass)=>new itexam_v2.Models.Lessons.LessonUpsertViewModel
            {Id=lessonKey,Title=title,ContentHtml="<p>Synthetic</p>",ContentType=LessonContentType.RichText,Grade=GradeLevel.Grade6,
                SubjectId=1,IsPublished=true,QuizQuestionsJson=json,QuizPassScore=pass};
            int id, secondId;
            using(var db=OpenContext(cs))
            {
                var t=db.Users.Single(x=>x.Username=="gv_tinhoc"); var st=db.Users.Single(x=>x.Username=="hs_khoi6");
                teacher.UserId=t.Id; teacher.SchoolId=t.SchoolId;
                student.UserId=st.Id; student.SchoolId=st.SchoolId; student.ClassId=st.ClassId;
                var svc=new LessonService(db,new StudentAuth(teacher));
                var a=await svc.SaveLessonByTeacherAsync(model(null,quiz,6.5m)); Assert.That(a.IsSuccess,Is.True,a.Message); id=a.Data;
                var b=await svc.SaveLessonByTeacherAsync(model(null,quiz,6.5m)); Assert.That(b.IsSuccess,Is.True,b.Message); secondId=b.Data;
            }
            Func<string,LessonQuizSubmitRequest> request=token=>new LessonQuizSubmitRequest
            {LessonId=id,QuizVersionToken=token,Answers=new System.Collections.Generic.List<LessonQuizAnswerInput>
                {new LessonQuizAnswerInput {QuestionId="q1",SelectedOptionIds=new System.Collections.Generic.List<string>{"A"}}}};
            string oldToken, oldBytes;
            int oldAttempt;
            using(var db=OpenContext(cs))
            {
                var svc=new LessonService(db,new StudentAuth(student));
                var view=await svc.GetLessonDetailAsync(id,student); Assert.That(view.IsSuccess,Is.True,view.Message);
                oldToken=view.Data.QuizVersionToken; Assert.That(oldToken,Is.Not.Null.And.Not.Empty);
                var other=(await svc.GetLessonDetailAsync(secondId,student)).Data.QuizVersionToken;
                var tampered=HttpServerUtility.UrlTokenDecode(oldToken); tampered[tampered.Length-1]^=1;
                foreach(var denied in new[]{null,"","not!valid","0",new string('A',257),other,HttpServerUtility.UrlTokenEncode(tampered)})
                    Assert.That((await svc.SubmitLessonQuizAsync(request(denied))).IsSuccess,Is.False);
                var raw=db.Lessons.AsNoTracking().Single(x=>x.Id==id).QuizQuestionsJson;
                Assert.That(LessonQuizVersion.Matches(oldToken,student.UserId+1,student.SchoolId.Value,id,raw,6.5m),Is.False);
                Assert.That(LessonQuizVersion.Matches(oldToken,student.UserId,student.SchoolId.Value+1,id,raw,6.5m),Is.False);
                Assert.That(LessonQuizVersion.Matches(oldToken,student.UserId,student.SchoolId.Value,id,raw+" ",6.5m),Is.False);
                Assert.That(LessonQuizVersion.Matches(oldToken,student.UserId,student.SchoolId.Value,id,raw,7m),Is.False);
                Assert.That(LessonQuizVersion.Issue(student.UserId,student.SchoolId.Value,id,raw,6.5m),Is.Not.EqualTo(oldToken),
                    "Protected token must not be a deterministic exposed hash of the hidden correct answer.");
                Assert.That((await new LessonService(db,new StudentAuth(teacher)).SubmitLessonQuizAsync(request(oldToken))).IsSuccess,Is.False);
                var foreign=new UserSessionModel {Role=UserRole.Student,UserId=student.UserId,SchoolId=student.SchoolId+1,Grade=GradeLevel.Grade6};
                Assert.That((await new LessonService(db,new StudentAuth(foreign)).SubmitLessonQuizAsync(request(oldToken))).IsSuccess,Is.False);
                Assert.That(db.StudentLessonQuizAttempts.Count(x=>x.LessonId==id),Is.Zero);
                var result=await svc.SubmitLessonQuizAsync(request(oldToken));
                Assert.That(result.IsSuccess,Is.True,result.Message); Assert.That(result.Data.Score,Is.EqualTo(10m)); oldAttempt=result.Data.AttemptId;
                oldBytes=db.StudentLessonQuizAttempts.AsNoTracking().Single(x=>x.Id==oldAttempt).AnswersJson;
            }

            // Teacher changes only pass threshold: existing recorded attempt and bytes retain their original semantics;
            // an already-open pupil form is rejected, even though displayed question IDs/options are unchanged.
            using(var db=OpenContext(cs))
            {
                var update=await new LessonService(db,new StudentAuth(teacher)).SaveLessonByTeacherAsync(model(id,quiz,7m));
                Assert.That(update.IsSuccess,Is.True,update.Message);
            }
            string passToken;
            using(var db=OpenContext(cs))
            {
                var svc=new LessonService(db,new StudentAuth(student));
                Assert.That((await svc.SubmitLessonQuizAsync(request(oldToken))).IsSuccess,Is.False);
                var prior=db.StudentLessonQuizAttempts.AsNoTracking().Single(x=>x.Id==oldAttempt);
                Assert.That(prior.AnswersJson,Is.EqualTo(oldBytes)); Assert.That(prior.Score,Is.EqualTo(10m)); Assert.That(prior.IsPassed,Is.True);
                Assert.That(db.StudentLessonQuizAttempts.Count(x=>x.LessonId==id),Is.EqualTo(1));
                passToken=(await svc.GetLessonDetailAsync(id,student)).Data.QuizVersionToken;
            }

            // Real teacher SaveLesson and pupil Submit race on separate private SQL connections.
            // The teacher holds the lesson row lock before reading/deleting old attempts.
            using(var editDb=OpenContext(cs))
            using(var submitDb=OpenContext(cs))
            using(var barrier=new QuizVersionEditBarrier(editDb))
            {
                DbInterception.Add(barrier);
                Task<model_Result<int>> edit=null;
                Task<model_Result<LessonQuizGradeResult>> submit=null;
                try
                {
                    var revision=quiz.Replace("Version A","Version B").Replace("[\"A\"]","[\"B\"]");
                    edit=Task.Run(()=>new LessonService(editDb,new StudentAuth(teacher)).SaveLessonByTeacherAsync(model(id,revision,7m)));
                    Assert.That(await Task.Run(()=>barrier.Locked.Wait(TimeSpan.FromSeconds(15))),Is.True,"Teacher must hold SQL row lock.");
                    submit=Task.Run(()=>new LessonService(submitDb,new StudentAuth(student)).SubmitLessonQuizAsync(request(passToken)));
                    await Task.Delay(400);
                    Assert.That(submit.IsCompleted,Is.False,"Pupil must wait for concurrent teacher version update.");
                }
                finally
                {
                    barrier.Resume.Set();
                    try
                    {
                        if(edit!=null) {var e=await edit; Assert.That(e.IsSuccess,Is.True,e.Message);}
                        if(submit!=null) {var r=await submit; Assert.That(r.IsSuccess,Is.False); Assert.That(r.Message,Does.Contain("tải lại"));}
                    }
                    finally {DbInterception.Remove(barrier);}
                }
            }
            using(var db=OpenContext(cs))
            {
                // Existing explicit valid teacher replacement deletes stale quiz attempts;
                // the stale pupil request did not add a new result for the changed content.
                Assert.That(db.StudentLessonQuizAttempts.Count(x=>x.LessonId==id),Is.Zero);
                var svc=new LessonService(db,new StudentAuth(student));
                var revised=(await svc.GetLessonDetailAsync(id,student)).Data;
                Assert.That(revised.QuizQuestions.Single().Content,Is.EqualTo("Version B"));
                Assert.That((await svc.SubmitLessonQuizAsync(request(passToken))).IsSuccess,Is.False);
                var current=await svc.SubmitLessonQuizAsync(request(revised.QuizVersionToken));
                Assert.That(current.IsSuccess,Is.True,current.Message); Assert.That(current.Data.Score,Is.Zero);
                Assert.That(db.StudentLessonQuizAttempts.Count(x=>x.LessonId==id),Is.EqualTo(1));
                var session=new LessonService(db,new StudentAuth(teacher));
                Assert.That((await session.SetLessonAvailabilityAsync(id,true,true)).IsSuccess,Is.True);
                Assert.That((await svc.SubmitLessonQuizAsync(request(revised.QuizVersionToken))).IsSuccess,Is.False);
                Assert.That(db.StudentLessonQuizAttempts.Count(x=>x.LessonId==id),Is.EqualTo(1));
                TestContext.WriteLine("EXAM05 private SQL opaque pupil/lesson/quiz/pass version binds UI, stale/invalid/cross-scope denies, concurrent teacher edit serialized, recorded history preserved on failed stale POST.");
            }
        }

        private sealed class QuizVersionEditBarrier : DbCommandInterceptor,IDisposable
        {
            private readonly ItExamDbContext _context;
            internal readonly ManualResetEventSlim Locked=new ManualResetEventSlim(false);
            internal readonly ManualResetEventSlim Resume=new ManualResetEventSlim(false);
            internal QuizVersionEditBarrier(ItExamDbContext context) {_context=context;}
            public override void ReaderExecuted(DbCommand command,DbCommandInterceptionContext<DbDataReader> context)
            {
                if (!context.DbContexts.Contains(_context) ||
                    command.CommandText.IndexOf("dbo.Lessons WITH (UPDLOCK, HOLDLOCK)",StringComparison.Ordinal)<0) return;
                Locked.Set();
                if(!Resume.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("Private quiz edit barrier timeout.");
            }
            public void Dispose() {Locked.Dispose();Resume.Dispose();}
        }

        [Test]
        public async Task LessonReadDoesNotRecordVisitButExplicitStudyDoes()
        {
            string connectionString = RouteSqlFixture();
            var student = new UserSessionModel { Role = UserRole.Student, Grade = GradeLevel.Grade6 };
            int lessonId;
            using (var db = OpenContext(connectionString))
            {
                var account = db.Users.Single(u => u.Username == "hs_khoi6");
                student.UserId = account.Id;
                student.SchoolId = account.SchoolId;
                student.ClassId = account.ClassId;
                var lesson = new Lesson
                {
                    Grade = GradeLevel.Grade6, SchoolId = account.SchoolId, CreatedByUserId = account.Id,
                    Title = "Synthetic read only " + Guid.NewGuid().ToString("N"), ContentHtml = "<p>fixture</p>",
                    ContentType = LessonContentType.RichText, IsPublished = true, IsLocked = false
                };
                db.Lessons.Add(lesson);
                await db.SaveChangesAsync();
                lessonId = lesson.Id;
            }

            using (var db = OpenContext(connectionString))
            {
                var service = new LessonService(db, new StudentAuth(student));
                var read = await service.GetLessonDetailAsync(lessonId, student);
                Assert.That(read.IsSuccess, Is.True, read.Message);
                Assert.That(read.Data.Status, Is.EqualTo(LearningStatus.NotStarted));
                Assert.That(db.StudentLessons.Count(p => p.LessonId == lessonId && p.StudentId == student.UserId), Is.Zero);
                var visit = await service.GetLessonDetailAndTrackAsync(lessonId, student);
                Assert.That(visit.IsSuccess, Is.True, visit.Message);
                Assert.That(visit.Data.Status, Is.EqualTo(LearningStatus.Learning));
                var stored = db.StudentLessons.Single(p => p.LessonId == lessonId && p.StudentId == student.UserId);
                stored.LastAccessedAt = new DateTime(2026, 1, 1, 8, 0, 0);
                await db.SaveChangesAsync();
            }
            using (var db = OpenContext(connectionString))
            {
                var service = new LessonService(db, new StudentAuth(student));
                var read = await service.GetLessonDetailAsync(lessonId, student);
                Assert.That(read.IsSuccess, Is.True);
                Assert.That(read.Data.Status, Is.EqualTo(LearningStatus.Learning));
                var afterRead = db.StudentLessons.AsNoTracking().Single(p => p.LessonId == lessonId && p.StudentId == student.UserId);
                Assert.That(afterRead.LastAccessedAt, Is.EqualTo(new DateTime(2026, 1, 1, 8, 0, 0)));
                var visit = await service.GetLessonDetailAndTrackAsync(lessonId, student);
                Assert.That(visit.IsSuccess, Is.True);
                Assert.That(db.StudentLessons.AsNoTracking().Single(p => p.LessonId == lessonId && p.StudentId == student.UserId).LastAccessedAt,
                    Is.GreaterThan(afterRead.LastAccessedAt));
            }
        }

        [TestCase(WorkspaceAppType.DrawIO)]
        [TestCase(WorkspaceAppType.GoogleDocs)]
        public async Task WorkspaceReadDoesNotCreateReopenOrChangeQueue(WorkspaceAppType app)
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_ATTEMPT_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_ATTEMPT_TEST_SQL for a fresh private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_AttemptRace_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(System.Web.Hosting.HostingEnvironment.IsHosted, Is.False, "Synthetic Drive jobs must never wake a hosted worker.");
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(sql.ConnectionString, "System.Data.SqlClient") }).Update();

            var student = new UserSessionModel { Role = UserRole.Student, Grade = GradeLevel.Grade6 };
            int topicId, practiceId;
            using (var db = OpenContext(sql.ConnectionString))
            {
                var account = db.Users.Single(u => u.Username == "hs_khoi6");
                student.UserId = account.Id;
                student.SchoolId = account.SchoolId;
                student.ClassId = account.ClassId;
                var topic = new PracticeTopic
                {
                    Title = "Synthetic route " + Guid.NewGuid().ToString("N"), AppType = app,
                    SchoolId = account.SchoolId, CreatedByUserId = account.Id, Grade = GradeLevel.Grade6, IsPublished = true
                };
                db.PracticeTopics.Add(topic);
                await db.SaveChangesAsync();
                topicId = topic.Id;
            }
            // Any accidental remote access fails before a Drive client can be created.
            var storage = new GoogleDriveStorageProvider(() => throw new InvalidOperationException("No remote Drive in this test."));
            using (var db = OpenContext(sql.ConnectionString))
            {
                var service = new PracticeWorkspaceService(db, storage);
                var before = await service.GetOpenedWorkspaceAsync(topicId, student);
                Assert.That(before.IsSuccess, Is.False);
                Assert.That(db.StudentPractices.Count(p => p.TopicId == topicId), Is.Zero);

                var opened = await service.StartOrResumePracticeAsync(topicId, student);
                Assert.That(opened.IsSuccess, Is.True, opened.Message);
                practiceId = opened.Data.Id;
            }
            using (var db = OpenContext(sql.ConnectionString))
            {
                var stored = db.StudentPractices.AsNoTracking().Single(p => p.Id == practiceId);
                var jobs = db.PracticeDriveJobs.AsNoTracking().Where(j => j.TargetId == practiceId &&
                    (j.Kind == PracticeDriveJobKind.CreatePracticeFile || j.Kind == PracticeDriveJobKind.ReopenPracticeFile)).ToList();
                var service = new PracticeWorkspaceService(db, storage);
                for (int i = 0; i < 3; i++)
                {
                    var read = await service.GetOpenedWorkspaceAsync(topicId, student);
                    Assert.That(read.IsSuccess, Is.True, read.Message);
                    Assert.That(read.Data.Id, Is.EqualTo(practiceId));
                    Assert.That(read.Data.WorkspaceOpenId, Is.EqualTo(stored.WorkspaceOpenId));
                    Assert.That(read.Data.EditExpiresAt, Is.EqualTo(stored.EditExpiresAt));
                }
                var after = db.StudentPractices.AsNoTracking().Single(p => p.Id == practiceId);
                Assert.That(after.WorkspaceOpenId, Is.EqualTo(stored.WorkspaceOpenId));
                Assert.That(after.EditExpiresAt, Is.EqualTo(stored.EditExpiresAt));
                Assert.That(after.AccessMode, Is.EqualTo(stored.AccessMode));
                Assert.That(db.StudentPractices.Count(p => p.TopicId == topicId), Is.EqualTo(1));
                var afterJobs = db.PracticeDriveJobs.AsNoTracking().Where(j => j.TargetId == practiceId &&
                    (j.Kind == PracticeDriveJobKind.CreatePracticeFile || j.Kind == PracticeDriveJobKind.ReopenPracticeFile)).ToList();
                Assert.That(afterJobs.Select(j => j.Id), Is.EquivalentTo(jobs.Select(j => j.Id)));
                foreach (var job in jobs)
                {
                    var unchanged = afterJobs.Single(j => j.Id == job.Id);
                    Assert.That(unchanged.AvailableAtUtc, Is.EqualTo(job.AvailableAtUtc));
                    Assert.That(unchanged.LeaseToken, Is.EqualTo(job.LeaseToken));
                    Assert.That(unchanged.Attempts, Is.EqualTo(job.Attempts));
                }
            }
            using (var db = OpenContext(sql.ConnectionString))
            {
                var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                practice.Status = PracticeStatus.Submitted;
                practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                await db.SaveChangesAsync();
                var service = new PracticeWorkspaceService(db, storage);
                Assert.That((await service.GetOpenedWorkspaceAsync(topicId, student)).IsSuccess, Is.False);
                var unchanged = db.StudentPractices.AsNoTracking().Single(p => p.Id == practiceId);
                Assert.That(unchanged.Status, Is.EqualTo(PracticeStatus.Submitted));
                Assert.That(unchanged.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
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
