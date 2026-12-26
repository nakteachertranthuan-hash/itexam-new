using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Data.Entity;
using System.Data.Entity.Infrastructure.Interception;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.Entity.Migrations.Infrastructure;
using System.Data.SqlClient;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class PracticeDriveQueueTests
    {
        private static readonly DateTime Now = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

        [Test]
        public void MigrationSnapshotAddsTheDriveQueueTable()
        {
            var latest = (IMigrationMetadata)new AddPracticeDriveQueue();
            var previous = (IMigrationMetadata)new EnforceUniqueActiveExamAttempt();
            Assert.That(Decompress(latest.Target), Does.Contain("PracticeDriveJobs"));
            Assert.That(Decompress(previous.Target), Does.Not.Contain("PracticeDriveJobs"));
        }

        [Test]
        public void NonDrawingPracticeWithoutFileIsPreparing()
        {
            Assert.That(new StudentPractice { AppType = WorkspaceAppType.GoogleDocs, CloudFileId = string.Empty }.IsPreparingFile, Is.True);
            Assert.That(new StudentPractice { AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "file-1" }.IsPreparingFile, Is.False);
            Assert.That(new StudentPractice { AppType = WorkspaceAppType.GoogleDocs, PermissionId = "u:legacy" }.IsPreparingFile, Is.False);
            Assert.That(new StudentPractice { AppType = WorkspaceAppType.DrawIO, CloudFileId = string.Empty }.IsPreparingFile, Is.False);
        }

        [Test]
        public void CreateJobsBackOffThenStopForTheStudentToRetry()
        {
            var job = new PracticeDriveJob { Kind = PracticeDriveJobKind.CreatePracticeFile };
            Assert.That(PracticeDriveQueue.ScheduleFailure(job, 1, Now, "busy", permanent: false), Is.False);
            Assert.That(job.AvailableAtUtc, Is.EqualTo(Now.AddSeconds(5)));
            PracticeDriveQueue.ScheduleFailure(job, 3, Now, "busy", permanent: false);
            Assert.That(job.AvailableAtUtc, Is.EqualTo(Now.AddSeconds(20)));
            Assert.That(job.FailedAtUtc, Is.Null);

            Assert.That(PracticeDriveQueue.ScheduleFailure(job, PracticeDriveQueue.MaxAttempts, Now, new string('x', 900), false), Is.True);
            Assert.That(job.FailedAtUtc, Is.EqualTo(Now));
            Assert.That(job.AvailableAtUtc, Is.Null);
            Assert.That(job.LastError.Length, Is.LessThanOrEqualTo(500));

            var invalidTemplate = new PracticeDriveJob { Kind = PracticeDriveJobKind.CreateExamFile };
            PracticeDriveQueue.ScheduleFailure(invalidTemplate, 1, Now, "bad template", permanent: true);
            Assert.That(invalidTemplate.FailedAtUtc, Is.EqualTo(Now));
        }

        [Test]
        public void LockJobsNeverGiveUpBecauseTheFileIsStillEditable()
        {
            var job = new PracticeDriveJob { Kind = PracticeDriveJobKind.LockPracticeFile };
            PracticeDriveQueue.ScheduleFailure(job, PracticeDriveQueue.MaxAttempts + 3, Now, "busy", permanent: true);
            Assert.That(job.FailedAtUtc, Is.EqualTo(Now));
            Assert.That(job.AvailableAtUtc, Is.EqualTo(Now.Add(PracticeDriveQueue.LockRetryDelay)));
        }

        [Test]
        public void RearmResetsFailedJobsButNotOneAWorkerHolds()
        {
            var failed = new PracticeDriveJob { Attempts = 6, FailedAtUtc = Now, LastError = "x" };
            PracticeDriveQueue.Rearm(failed, Now);
            Assert.That(failed.Attempts, Is.Zero);
            Assert.That(failed.FailedAtUtc, Is.Null);
            Assert.That(failed.AvailableAtUtc, Is.EqualTo(Now));

            var leased = new PracticeDriveJob { Attempts = 2, LeaseToken = Guid.NewGuid(), LeaseUntilUtc = Now.AddMinutes(1) };
            PracticeDriveQueue.Rearm(leased, Now);
            Assert.That(leased.Attempts, Is.EqualTo(2));
        }

        [Test]
        public void ReadyFileStartsTheWorkTimerOrAsksForALockWhenThePracticeClosedMeanwhile()
        {
            var file = new CloudFileMetadata { CloudFileId = "f1", EmbedEditUrl = "edit", EmbedPreviewUrl = "preview" };
            var local = new DateTime(2026, 12, 9, 15, 0, 0);
            var open = new StudentPractice { AccessMode = WorkspaceAccessMode.AnyoneCanEdit, Status = PracticeStatus.InProgress };
            Assert.That(PracticeDriveQueue.StorePracticeFile(open, file, "u:link:p1", 30, local), Is.False);
            Assert.That(open.FileUrl, Is.EqualTo("edit"));
            Assert.That(open.EmbedUrl, Is.EqualTo("preview"));
            Assert.That(open.EditExpiresAt, Is.EqualTo(local.AddMinutes(30)));
            Assert.That(open.IsPreparingFile, Is.False);

            var closed = new StudentPractice { AccessMode = WorkspaceAccessMode.AnyoneViewOnly, Status = PracticeStatus.Submitted, EditExpiresAt = local };
            Assert.That(PracticeDriveQueue.StorePracticeFile(closed, file, "u:link:p1", 30, local), Is.True);
            Assert.That(closed.EditExpiresAt, Is.EqualTo(local));
        }

        [Test]
        public async Task ExamFileForAnOpenAttemptGetsAnEditLink()
        {
            var artifact = new ExamPracticeArtifact
            {
                Attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = DateTime.Now.AddMinutes(20) }
            };
            bool wake = await PracticeDriveQueue.StoreExamFileAsync(null, artifact,
                new CloudFileMetadata { CloudFileId = "f1", EmbedEditUrl = "edit" }, "u:p1", DateTime.Now);
            Assert.That(wake, Is.False);
            Assert.That(artifact.CloudFileId, Is.EqualTo("f1"));
            Assert.That(artifact.EditUrl, Is.EqualTo("edit"));
        }

        [Test]
        public void GoogleWriterWindowIsStrictWhileAnswerTransportGraceIsUnchanged()
        {
            var cutoff = new DateTime(2026, 12, 26, 8, 0, 0);
            var attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = cutoff };
            Assert.That(PracticeDriveQueue.CanIssueExamWriter(attempt, cutoff.AddTicks(-1)), Is.True);
            Assert.That(PracticeDriveQueue.CanIssueExamWriter(attempt, cutoff), Is.False);
            Assert.That(PracticeDriveQueue.CanIssueExamWriter(attempt, cutoff.AddSeconds(1)), Is.False);
            Assert.That(ExamWorkflowService.AcceptsAnswers(attempt, cutoff), Is.True);
            Assert.That(ExamWorkflowService.AcceptsAnswers(attempt, cutoff.AddSeconds(30)), Is.True);
            attempt.VoidedAtUtc = DateTime.UtcNow;
            Assert.That(PracticeDriveQueue.CanIssueExamWriter(attempt, cutoff.AddTicks(-1)), Is.False);
        }

        [Test]
        public async Task WriterWindowSamplesClockAfterDelayedScopeQuery()
        {
            var cutoff = new DateTime(2026, 12, 26, 8, 0, 0);
            DateTime legacyNow = cutoff.AddMilliseconds(-1);
            var delayed = new TaskCompletionSource<DateTime?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var check = PracticeWriterIntentJournal.AfterScopedExpiryQueryAsync(_ => delayed.Task, () => legacyNow, CancellationToken.None);
            Assert.That(check.IsCompleted, Is.False);
            legacyNow = cutoff; // DB query returns only after strict deadline
            delayed.SetResult(cutoff);
            Assert.That(await check, Is.False);
            legacyNow = cutoff.AddTicks(-1);
            Assert.That(await PracticeWriterIntentJournal.AfterScopedExpiryQueryAsync(_ => Task.FromResult<DateTime?>(cutoff),
                () => legacyNow, CancellationToken.None), Is.True);
        }

        [Test]
        public void ReopenJobCompletionIsDistinctFromPendingOrFailure()
        {
            var job = new PracticeDriveJob { Kind = PracticeDriveJobKind.ReopenPracticeFile, AvailableAtUtc = Now };
            Assert.That(PracticeDriveQueue.IsReopenPending(job), Is.True);
            Assert.That(PracticeDriveQueue.IsReopenCompleted(job), Is.False);
            job.AvailableAtUtc = null;
            job.FailedAtUtc = Now;
            Assert.That(PracticeDriveQueue.IsReopenCompleted(job), Is.False);
            job.FailedAtUtc = null;
            Assert.That(PracticeDriveQueue.IsReopenCompleted(job), Is.True);
            Assert.That(PracticeDriveQueue.IsReopenPending(job), Is.False);
        }

        [Test]
        public void ReopenRequiresAnOpenAttemptOrAnUnsubmittedUnexpiredPractice()
        {
            var local = DateTime.Now;
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "f", EditUrl = "edit",
                Attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = local.AddMinutes(5) }
            };
            Assert.That(PracticeDriveQueue.CanReopenExam(artifact, local), Is.True);
            Assert.That(PracticeDriveQueue.CanReopenExam(artifact, artifact.Attempt.ExpiresAt), Is.False);
            artifact.Attempt.Status = ExamAttemptStatus.Submitted;
            Assert.That(PracticeDriveQueue.CanReopenExam(artifact, local), Is.False);

            var practice = new StudentPractice { AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "f",
                PermissionId = "u:link:p", Status = PracticeStatus.InProgress, AccessMode = WorkspaceAccessMode.AnyoneViewOnly };
            Assert.That(PracticeDriveQueue.CanResumePractice(practice, local), Is.True);
            practice.EditExpiresAt = local;
            Assert.That(PracticeDriveQueue.CanResumePractice(practice, local), Is.False);
            practice.EditExpiresAt = null;
            practice.Status = PracticeStatus.Graded;
            Assert.That(PracticeDriveQueue.CanResumePractice(practice, local), Is.False);
        }

        [Test]
        public void PreparingViewShowsTheRequestedTextAndKeepsUtf8Bom()
        {
            string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "Views", "Practice", "WorkspacePreparing.cshtml");
            byte[] bytes = File.ReadAllBytes(path);
            Assert.That(bytes.Take(3), Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain("Đang chuẩn bị tệp…"));
            Assert.That(PracticeDriveQueue.PreparingMessage, Is.EqualTo("Đang chuẩn bị tệp…"));
        }

        [Test]
        public void ExpiryLockRepublishesAConcurrentBrowserSubmissionButNotAPausedDraft()
        {
            var expiredAt = DateTime.Now.AddMinutes(-1);
            var closedAt = expiredAt.AddSeconds(1);
            var practice = new StudentPractice { EditExpiresAt = expiredAt };
            PracticeWorkspaceService.MarkPracticeClosed(practice, closedAt, submitted: true);

            Assert.That(PracticeDriveQueue.FinalizeExpiryLock(practice, DateTime.Now), Is.True);
            Assert.That(practice.ClosedOrSubmittedAt, Is.EqualTo(closedAt));

            var draft = new StudentPractice { EditExpiresAt = expiredAt };
            PracticeWorkspaceService.MarkPracticeClosed(draft, closedAt, submitted: false);
            Assert.That(PracticeDriveQueue.FinalizeExpiryLock(draft, DateTime.Now), Is.False);
            Assert.That(draft.Status, Is.EqualTo(PracticeStatus.InProgress));
        }

        [Test]
        public async Task QueueCreatesOneFileAcrossRetriesAndLocksExpiredPracticesOutsideTransactions()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_DRIVE_QUEUE_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_DRIVE_QUEUE_TEST_SQL for a fresh local SQL Server database.");

            var sql = new SqlConnectionStringBuilder(configured);
            // Allow only an explicit private LocalDB instance or a numeric loopback TCP port.
            bool isPrivateLocalDb = string.Equals(sql.DataSource, @"(localdb)\ITExam_CI", StringComparison.OrdinalIgnoreCase)
                && sql.IntegratedSecurity;
            bool isLoopback = sql.DataSource.StartsWith("127.0.0.1,", StringComparison.Ordinal)
                && int.TryParse(sql.DataSource.Substring("127.0.0.1,".Length), out int port)
                && port > 0 && port <= 65535;
            Assert.That(isPrivateLocalDb || isLoopback, Is.True, "SQL test database must be local.");
            Assert.That(sql.FailoverPartner, Is.Empty);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_DriveQueue_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            string connectionString = sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(connectionString, "System.Data.SqlClient") }).Update();

            var previousOpen = PracticeDriveQueue.OpenDb;
            PracticeDriveQueue.OpenDb = () => OpenContext(connectionString);
            try
            {
                await AssertConcurrentStudentTopicStartsAsync(connectionString);
                await AssertDurableDrawingUploadsAsync(connectionString);
                await AssertCaptureScopeHoldsAsync(connectionString);
                await AssertGoogleWriterCutoffAsync(connectionString);
                await AssertDurablePracticeClosuresAsync(connectionString);
                await AssertPracticeClosureFaultsAsync(connectionString);
                if (Environment.GetEnvironmentVariable("ITEXAM_CHARACTERIZE_LEGACY_GRADE_BULK") == "1")
                    await CharacterizeLegacyGradeBulkTransactionsAsync(connectionString);

                // A QA-like expired practice with a stored Drive reference and no queued work:
                // the isolated sweep must not create a job, access Drive, or alter the row.
                int isolatedPracticeId;
                using (var db = OpenContext(connectionString))
                {
                    var student = db.Users.Single(u => u.Username == "hs_khoi6");
                    var existing = new StudentPractice
                    {
                        StudentId = student.Id,
                        PracticeTitle = "qa-isolation-existing",
                        AppType = WorkspaceAppType.GoogleDocs,
                        CloudFileId = "isolated-fake-existing-id",
                        FileUrl = "https://example.invalid/qa",
                        EmbedUrl = "https://example.invalid/embed",
                        PermissionId = "fake-existing-permission",
                        AccessMode = WorkspaceAccessMode.AnyoneCanEdit,
                        StorageVersion = PracticeStorageVersions.V1,
                        EditExpiresAt = DateTime.Now.AddMinutes(-1),
                        Status = PracticeStatus.InProgress
                    };
                    db.StudentPractices.Add(existing);
                    await db.SaveChangesAsync();
                    isolatedPracticeId = existing.Id;
                    Assert.That(db.PracticeDriveJobs.Any(), Is.False);
                }
                var previousMode = QaIsolation.ReadSetting;
                try
                {
                    QaIsolation.ReadSetting = () => "true";
                    var isolatedDrive = new QueueDrive();
                    await PracticeDriveQueue.SweepExpiredPracticesAsync(CancellationToken.None);
                    Assert.That(await PracticeDriveQueue.ProcessNextAsync(isolatedDrive, null, CancellationToken.None), Is.False);
                    Assert.That(isolatedDrive.CreateCalls, Is.Zero);
                    using (var db = OpenContext(connectionString))
                    {
                        var existing = db.StudentPractices.Single(p => p.Id == isolatedPracticeId);
                        Assert.That(db.PracticeDriveJobs.Any(), Is.False);
                        Assert.That(existing.CloudFileId, Is.EqualTo("isolated-fake-existing-id"));
                        Assert.That(existing.PermissionId, Is.EqualTo("fake-existing-permission"));
                        Assert.That(existing.Status, Is.EqualTo(PracticeStatus.InProgress));
                        Assert.That(existing.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit));
                        // Disposable test fixture only; remove the synthetic row after validating preservation.
                        db.StudentPractices.Remove(existing);
                        await db.SaveChangesAsync();
                    }
                }
                finally { QaIsolation.ReadSetting = previousMode; }

                int practiceId;
                using (var db = OpenContext(connectionString))
                {
                    var student = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                    var grade = student.SchoolClass.Grade;
                    var topic = new PracticeTopic
                    {
                        Title = "queue-reopen-test", Grade = grade, SchoolId = student.SchoolId,
                        AppType = WorkspaceAppType.GoogleDocs, IsPublished = true, CreatedByUserId = student.Id
                    };
                    db.PracticeTopics.Add(topic);
                    await db.SaveChangesAsync();
                    var practice = new StudentPractice
                    {
                        TopicId = topic.Id,
                        StudentId = student.Id,
                        PracticeTitle = "queue-test",
                        AppType = topic.AppType,
                        CloudFileId = string.Empty,
                        FileUrl = string.Empty,
                        EmbedUrl = string.Empty,
                        AccessMode = WorkspaceAccessMode.AnyoneCanEdit,
                        StorageVersion = PracticeStorageVersions.V1,
                        EditExpiresAt = DateTime.Now.AddMinutes(1),
                        Status = PracticeStatus.InProgress
                    };
                    db.StudentPractices.Add(practice);
                    await db.SaveChangesAsync();
                    practiceId = practice.Id;
                    using (var transaction = db.Database.BeginTransaction())
                    {
                        await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.CreatePracticeFile, practiceId, null, "queue-test", null);
                        await db.SaveChangesAsync();
                        transaction.Commit();
                    }
                }

                var drive = new QueueDrive { FailAfterCreate = true };
                var stopping = CancellationToken.None;
                var claims = await Task.WhenAll(
                    PracticeDriveQueue.ProcessNextAsync(drive, null, stopping),
                    PracticeDriveQueue.ProcessNextAsync(drive, null, stopping));
                Assert.That(claims.Count(c => c), Is.EqualTo(1), "Only one worker may lease the job.");
                Assert.That(drive.CreateCalls, Is.EqualTo(1));

                using (var db = OpenContext(connectionString))
                {
                    var job = db.PracticeDriveJobs.Single(j => j.TargetId == practiceId);
                    Assert.That(job.DriveRequestKey, Is.Not.Null.And.Length.EqualTo(32));
                    // Lost writer response must leave a durable pre-effect generation, even
                    // when the queue job is re-armed or later deleted.
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE JobId=@p0 AND RequestKey=@p1 AND ObservedAtUtc IS NULL AND CompletedAtUtc IS NULL", job.Id, job.DriveRequestKey)
                        .SingleAsync(), Is.EqualTo(1));
                    var rollback46 = new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(connectionString, "System.Data.SqlClient") });
                    var held = Assert.Catch<Exception>(() => rollback46.Update("202612261525000_AddPracticeDrawingUploadOutbox"));
                    Assert.That(held.ToString(), Does.Contain("Reconcile unresolved writer intents"));
                    rollback46.Update();
                    Assert.That(job.LeaseToken, Is.Null);
                    Assert.That(job.LastError, Does.Contain(DriveBusyException.UserMessage));
                    Assert.That(db.StudentPractices.Single(p => p.Id == practiceId).IsPreparingFile, Is.True);
                    Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.False, "Retry waits for its backoff.");
                    job.FailedAtUtc = DateTime.UtcNow;
                    job.AvailableAtUtc = null;
                    await db.SaveChangesAsync();
                }

                using (var db = OpenContext(connectionString))
                using (var transaction = db.Database.BeginTransaction())
                {
                    await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.CreatePracticeFile, practiceId, "new-template", "queue-test", null);
                    await db.SaveChangesAsync();
                    transaction.Commit();
                }

                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.CreateCalls, Is.EqualTo(2));
                Assert.That(drive.Files.Count, Is.EqualTo(1), "The retry finds the file tagged with the same request key.");
                Assert.That(drive.Templates.Last(), Is.EqualTo("new-template"), "A re-armed job uses the current template.");
                string fileId = drive.Files.Values.Single();
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(practice.CloudFileId, Is.EqualTo(fileId));
                    Assert.That(practice.PermissionId, Is.EqualTo("u:link:perm-" + fileId));
                    Assert.That(practice.FileUrl, Is.EqualTo("https://docs.google.com/edit/" + fileId));
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId), Is.False);
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND ObservedAtUtc IS NOT NULL AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NULL", practiceId)
                        .SingleAsync(), Is.EqualTo(1), "Known acknowledged retry remains journaled until verified closure, separately from original uncertainty.");
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND ObservedAtUtc IS NULL AND CompletedAtUtc IS NULL", practiceId)
                        .SingleAsync(), Is.EqualTo(1), "Successful later retry may not erase the original lost effect.");
                    practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                    practice.EditExpiresAt = null;
                    await db.SaveChangesAsync();
                    using (var transaction = db.Database.BeginTransaction())
                    {
                        await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.ReopenPracticeFile, practiceId);
                        await db.SaveChangesAsync();
                        transaction.Commit();
                    }
                }

                drive.OnOpen = async () =>
                {
                    using (var db = OpenContext(connectionString))
                    using (var tx = db.Database.BeginTransaction())
                    {
                        db.Database.CommandTimeout = 5;
                        await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practiceId);
                        tx.Commit();
                    }
                };
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit));
                    Assert.That(practice.EditExpiresAt, Is.GreaterThan(DateTime.Now));
                    var done = db.PracticeDriveJobs.Single(j => j.TargetId == practiceId);
                    Assert.That(PracticeDriveQueue.IsReopenCompleted(done), Is.True);
                    db.PracticeDriveJobs.Remove(done); // UI consumes the completion acknowledgment.
                    practice.EditExpiresAt = DateTime.Now.AddMinutes(-1);
                    await db.SaveChangesAsync();
                }
                Assert.That(drive.OpenCalls, Is.EqualTo(1));
                drive.OnOpen = null;

                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(practiceId), Is.True);
                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(practiceId), Is.False, "A queued lock is not re-armed by the sweep.");
                await PracticeDriveQueue.SweepExpiredPracticesAsync(stopping);
                Assert.That(drive.Locks, Is.Empty, "Expiry only enqueues the Drive lock.");
                using (var db = OpenContext(connectionString))
                {
                    Assert.That(db.StudentPractices.Single(p => p.Id == practiceId).Status, Is.EqualTo(PracticeStatus.InProgress),
                        "The practice is recorded as submitted only after Drive is locked.");
                }
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.Locks, Is.EquivalentTo(new[] { fileId }));
                Assert.That(drive.Published, Is.Empty, "No link is published before the submission commits.");
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                    Assert.That(practice.Status, Is.EqualTo(PracticeStatus.Submitted));
                    Assert.That(db.PracticeDriveJobs.Single().Kind, Is.EqualTo(PracticeDriveJobKind.ShareSubmittedPracticeFile));
                }
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.Published, Is.EqualTo(new[] { fileId }));
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    practice.Status = PracticeStatus.InProgress;
                    practice.AccessMode = WorkspaceAccessMode.AnyoneCanEdit;
                    practice.EditExpiresAt = DateTime.Now.AddMinutes(-1);
                    await db.SaveChangesAsync();
                }

                drive.OnLock = async () =>
                {
                    using (var db = OpenContext(connectionString))
                    {
                        var practice = await db.StudentPractices.SingleAsync(p => p.Id == practiceId);
                        PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: false);
                        await db.SaveChangesAsync();
                    }
                };
                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(practiceId), Is.True);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.Published, Is.EqualTo(new[] { fileId }), "Pausing during the expired lock must not publish.");
                using (var db = OpenContext(connectionString))
                {
                    Assert.That(db.StudentPractices.Single(p => p.Id == practiceId).Status, Is.EqualTo(PracticeStatus.InProgress));
                    Assert.That(db.PracticeDriveJobs.Any(), Is.False);
                }

                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    practice.AccessMode = WorkspaceAccessMode.AnyoneCanEdit;
                    practice.EditExpiresAt = DateTime.Now.AddMinutes(-1);
                    await db.SaveChangesAsync();
                }
                drive.OnLock = async () =>
                {
                    using (var db = OpenContext(connectionString))
                    {
                        var practice = await db.StudentPractices.SingleAsync(p => p.Id == practiceId);
                        await drive.SetSubmittedPracticeViewerAsync(fileId, practice.PermissionId, practice.AppType);
                        PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: true);
                        await db.SaveChangesAsync();
                    }
                    drive.Published.Remove(fileId);
                };
                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(practiceId), Is.True);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True, "The stale lock must queue a new viewer grant.");
                Assert.That(drive.Published, Is.EqualTo(new[] { fileId, fileId }));

                // Force a stale reopen after the fake remote grant returns. The old owner may not
                // mark the closed practice editable; compensation schedules a fresh close/readback.
                using (var db = OpenContext(connectionString))
                {
                    var practice = await db.StudentPractices.SingleAsync(p => p.Id == practiceId);
                    practice.Status = PracticeStatus.InProgress;
                    practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                    practice.EditExpiresAt = null;
                    practice.ClosedOrSubmittedAt = null;
                    await db.SaveChangesAsync();
                    using (var tx = db.Database.BeginTransaction())
                    {
                        await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.ReopenPracticeFile, practiceId);
                        await db.SaveChangesAsync();
                        tx.Commit();
                    }
                }
                int beforeStaleOpen = drive.OpenCalls;
                drive.OnLock = null;
                drive.OnOpen = async () =>
                {
                    using (var db = OpenContext(connectionString))
                    {
                        var job = await db.PracticeDriveJobs.SingleAsync(j =>
                            j.Kind == PracticeDriveJobKind.ReopenPracticeFile && j.TargetId == practiceId);
                        job.LeaseToken = Guid.NewGuid();
                        job.LeaseUntilUtc = DateTime.UtcNow.AddSeconds(-1);
                        job.AvailableAtUtc = DateTime.UtcNow.AddSeconds(-1);
                        var practice = await db.StudentPractices.SingleAsync(p => p.Id == practiceId);
                        PracticeWorkspaceService.MarkPracticeClosed(practice, DateTime.Now, submitted: true);
                        await db.SaveChangesAsync();
                    }
                };
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                using (var db = OpenContext(connectionString))
                {
                    var closed = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(closed.Status, Is.EqualTo(PracticeStatus.Submitted));
                    Assert.That(closed.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId && j.Kind == PracticeDriveJobKind.LockPracticeFile), Is.True);
                }
                drive.OnOpen = null;
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True, "Successor consumes the stale reopening job.");
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True, "Fresh closing job republishes verified reader.");
                Assert.That(drive.OpenCalls, Is.EqualTo(beforeStaleOpen + 1));
                using (var db = OpenContext(connectionString))
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId), Is.False);

                // A fresh process has no in-memory old callback and no original queue job.
                // Only the journal persists the unknown remote effect.
                Guid dirty, knownApplied;
                using (var db = OpenContext(connectionString))
                {
                    knownApplied = await db.Database.SqlQuery<Guid>(@"SELECT TOP(1) GenerationId FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND AppliedAtUtc IS NOT NULL AND CompletedAtUtc IS NULL ORDER BY CreatedAtUtc", practiceId).SingleAsync();
                    // Verify closure of a known applied writer before retiring it; other due
                    // generations retain their own records.
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET AvailableAtUtc=DATEADD(minute,30,SYSUTCDATETIME()) WHERE GenerationId<>@p0 AND CompletedAtUtc IS NULL", knownApplied);
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME()
WHERE GenerationId=@p0", knownApplied);
                }
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                using (var db = OpenContext(connectionString))
                {
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE GenerationId=@p0 AND AppliedAtUtc IS NOT NULL AND VerifiedAtUtc IS NOT NULL AND CompletedAtUtc IS NOT NULL", knownApplied)
                        .SingleAsync(), Is.EqualTo(1), "Observed ACK alone cannot retire an active writer; verified closure can.");
                    dirty = await db.Database.SqlQuery<Guid>(@"SELECT GenerationId FROM dbo.PracticeWriterIntents
WHERE TargetKind=1 AND TargetId=@p0 AND ObservedAtUtc IS NULL AND CompletedAtUtc IS NULL", practiceId).SingleAsync();
                    // Select the exact synthetic generation for this late-effect scenario;
                    // preserve all other evidence and its future recovery.
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET AvailableAtUtc=DATEADD(minute,30,SYSUTCDATETIME()) WHERE GenerationId<>@p0 AND CompletedAtUtc IS NULL", dirty);
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET AvailableAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0", dirty);
                }
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                using (var db = OpenContext(connectionString))
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE GenerationId=@p0 AND VerifiedAtUtc IS NOT NULL AND CompletedAtUtc IS NULL", dirty).SingleAsync(), Is.EqualTo(1),
                        "A clean readback today is not proof an indeterminate old writer cannot arrive later.");

                // Model server-side late writer effect after successor closure/readback already
                // completed. No stale process callback or original job is available.
                drive.WriterFiles.Add(fileId);
                using (var db = OpenContext(connectionString))
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET AvailableAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0", dirty);
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                Assert.That(drive.WriterFiles.Contains(fileId), Is.False, "Independent repeated recovery contains late writer.");
                using (var db = OpenContext(connectionString))
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId && j.Kind == PracticeDriveJobKind.LockPracticeFile), Is.True);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);

                // A second SQL target referencing the file is not proof we own its current
                // grant. Do not mutate the ambiguous object; leave durable scope HOLD.
                drive.WriterFiles.Add(fileId);
                int conflictingPractice;
                using (var db = OpenContext(connectionString))
                {
                    var original = db.StudentPractices.Find(practiceId);
                    var duplicate = new StudentPractice { StudentId = original.StudentId, TopicId = original.TopicId,
                        PracticeTitle = "synthetic conflicting pointer", AppType = original.AppType, CloudFileId = fileId,
                        FileUrl = "https://example.invalid/conflict", EmbedUrl = "https://example.invalid/conflict-preview",
                        PermissionId = original.PermissionId, Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneViewOnly };
                    db.StudentPractices.Add(duplicate);
                    await db.SaveChangesAsync();
                    conflictingPractice = duplicate.Id;
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME()
WHERE GenerationId=@p0", dirty);
                }
                int recoveryCallsBefore = drive.RecoveryCalls.Count;
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                Assert.That(drive.RecoveryCalls.Count, Is.EqualTo(recoveryCallsBefore));
                Assert.That(drive.WriterFiles.Contains(fileId), Is.True, "Ambiguous cross-target reference must not be altered.");
                using (var db = OpenContext(connectionString))
                {
                    Assert.That(await db.Database.SqlQuery<string>("SELECT ErrorCode FROM dbo.PracticeWriterIntents WHERE GenerationId=@p0", dirty)
                        .SingleAsync(), Is.EqualTo("scope-hold"));
                    // Remove only the synthetic conflicting fixture reference. Then model the
                    // original target being replaced; old exact journal marker is an orphan.
                    db.StudentPractices.Remove(db.StudentPractices.Find(conflictingPractice));
                    var original = db.StudentPractices.Find(practiceId);
                    original.CloudFileId = "synthetic-new-bound-file";
                    await db.SaveChangesAsync();
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME()
WHERE GenerationId=@p0", dirty);
                }
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                Assert.That(drive.WriterFiles.Contains(fileId), Is.False);
                Assert.That(drive.RecoveryCalls.Last().File, Is.EqualTo(fileId));
                Assert.That(drive.RecoveryCalls.Last().PreserveReader, Is.False, "Orphan never becomes public reader.");
                using (var db = OpenContext(connectionString))
                {
                    var original = db.StudentPractices.Find(practiceId);
                    Assert.That(original.CloudFileId, Is.EqualTo("synthetic-new-bound-file"));
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId), Is.False);
                    original.CloudFileId = fileId; // restore only this synthetic fixture for recycle test
                    await db.SaveChangesAsync();
                }
                // Synthetic recovery-recycle: previous claimant vanished with a live remote
                // operation. Reclaiming preserves sticky indeterminacy; no TTL deletion.
                using (var db = OpenContext(connectionString))
                    await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents
SET RecoveryLeaseToken=@p1,RecoveryLeaseUntilUtc=DATEADD(second,-1,SYSUTCDATETIME()),
 AvailableAtUtc=SYSUTCDATETIME(),CreatedAtUtc=DATEADD(day,-8,SYSUTCDATETIME()) WHERE GenerationId=@p0", dirty, Guid.NewGuid());
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, stopping), Is.True);
                await PracticeWriterIntentJournal.CollectAsync(stopping);
                using (var db = OpenContext(connectionString))
                {
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE GenerationId=@p0 AND RecoveryUncertain=1 AND CompletedAtUtc IS NULL", dirty).SingleAsync(), Is.EqualTo(1));
                    var practice = db.StudentPractices.Find(practiceId);
                    practice.Status = PracticeStatus.InProgress;
                    practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                    practice.EditExpiresAt = null;
                    await db.SaveChangesAsync();
                    using (var tx = db.Database.BeginTransaction())
                    {
                        await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.ReopenPracticeFile, practiceId);
                        await db.SaveChangesAsync();
                        tx.Commit();
                    }
                }
                int beforeBlocked = drive.OpenCalls;
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.OpenCalls, Is.EqualTo(beforeBlocked), "A new writer cannot race an indeterminate recovery generation.");
            }
            finally
            {
                PracticeDriveQueue.OpenDb = previousOpen;
            }
        }

        private static async Task AssertCaptureScopeHoldsAsync(string cs)
        {
            // Called only after the private LocalDB/loopback test catalog guard. Synthetic
            // school-less and mismatched artifact records model pre-upgrade queued capture.
            int schoollessId, wrongStudentId, wrongSchoolId, sweepId, secondStudentId, secondSchoolId,
                knownExamId, unknownExamId, scopeQuestionId;
            var evidence = new byte[] { 10, 20, 30 };
            using (var db = OpenContext(cs))
            {
                Assert.That(db.ExamPracticeCaptureJobs.Any(), Is.False, "Isolated queue fixture.");
                var student = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                int schoolId = student.SchoolId.Value;
                // The disposable migration seed contains only one student. Create distinct
                // synthetic ownership identities rather than weakening mismatch coverage.
                var suffix = Guid.NewGuid().ToString("N");
                var anotherStudent = new AppUser { Username = "qa_writer_scope_" + suffix,
                    FullName = "QA synthetic second student", Email = "qa-" + suffix + "@example.invalid",
                    Role = UserRole.Student, SchoolId = schoolId, ClassId = student.ClassId, IsActive = true };
                var anotherSchool = new School { SchoolCode = "QA" + suffix.Substring(0, 10), SchoolName = "QA synthetic other school" };
                db.Users.Add(anotherStudent);
                db.Schools.Add(anotherSchool);
                await db.SaveChangesAsync();
                secondStudentId = anotherStudent.Id;
                secondSchoolId = anotherSchool.Id;
                var question = new Question { Grade = student.SchoolClass.Grade, SchoolId = schoolId, CreatedByUserId = student.Id,
                    QuestionType = QuestionType.CloudPractice, ContentHtml = "<p>Scope fixture</p>",
                    OptionsJson = "{\"appType\":1}", AnswerKeyJson = "{\"rubric\":\"QA\"}" };
                db.Questions.Add(question);
                var knownExam = new Exam { Title = "QA scope known", Grade = student.SchoolClass.Grade, SchoolId = schoolId,
                    CreatedByUserId = student.Id, IsPublished = true, MaxAttempts = 1 };
                var unknownExam = new Exam { Title = "QA scope unresolved", Grade = student.SchoolClass.Grade, SchoolId = null,
                    CreatedByUserId = student.Id, IsPublished = true, MaxAttempts = 1 };
                db.Exams.Add(knownExam);
                db.Exams.Add(unknownExam);
                await db.SaveChangesAsync();
                knownExamId = knownExam.Id;
                unknownExamId = unknownExam.Id;
                scopeQuestionId = question.Id;
                async Task<int> AddArtifactAsync(Exam exam, int artifactStudent, int artifactSchool, string file, bool queued)
                {
                    var attempt = new ExamAttempt { ExamId = exam.Id, StudentId = student.Id, ClassId = student.ClassId,
                        Status = ExamAttemptStatus.Submitted, ExpiresAt = DateTime.Now.AddMinutes(-1),
                        SubmitTime = DateTime.Now.AddMinutes(-2) };
                    db.ExamAttempts.Add(attempt);
                    await db.SaveChangesAsync();
                    var artifact = new ExamPracticeArtifact { AttemptId = attempt.Id, QuestionId = question.Id,
                        SchoolId = artifactSchool, StudentId = artifactStudent, AppType = WorkspaceAppType.GoogleDocs,
                        CloudFileId = file, PermissionId = "u:link:", EditUrl = "https://example.invalid/known-file",
                        CapturedAt = DateTime.Now.AddMinutes(-3), DriveVerifiedAtUtc = DateTime.UtcNow.AddMinutes(-3),
                        DriveVerifiedRevisionId = "existing-synthetic-revision", Content = evidence, ContentType = "application/pdf",
                        DriveVerificationCutoff = attempt.ExpiresAt };
                    db.ExamPracticeArtifacts.Add(artifact);
                    await db.SaveChangesAsync();
                    if (queued)
                    {
                        db.ExamPracticeCaptureJobs.Add(new ExamPracticeCaptureJob { ArtifactId = artifact.Id,
                            CaptureRequested = true, AvailableAtUtc = DateTime.UtcNow });
                        await db.SaveChangesAsync();
                    }
                    return artifact.Id;
                }
                schoollessId = await AddArtifactAsync(unknownExam, student.Id, schoolId, "scope-known-schoolless", true);
                wrongStudentId = await AddArtifactAsync(knownExam, anotherStudent.Id, schoolId, "scope-wrong-student", true);
                wrongSchoolId = await AddArtifactAsync(knownExam, student.Id, secondSchoolId, "scope-wrong-school", true);
                sweepId = await AddArtifactAsync(unknownExam, student.Id, schoolId, "scope-sweep-known", false);
            }
            var previousOpen = ExamPracticeCaptureWorker.OpenDb;
            ExamPracticeCaptureWorker.OpenDb = () => OpenContext(cs);
            try
            {
                var drive = new QueueDrive();
                await ExamPracticeCaptureOutbox.SweepAsync(CancellationToken.None);
                using (var db = OpenContext(cs))
                {
                    var job = db.ExamPracticeCaptureJobs.Find(sweepId);
                    Assert.That(job, Is.Not.Null);
                    Assert.That(job.CaptureRequested, Is.False, "Unresolved school still queues known native containment, never publication.");
                }
                for (int i = 0; i < 4; i++)
                    Assert.That(await ExamPracticeCaptureWorker.ProcessNextAsync(drive, CancellationToken.None), Is.True);
                Assert.That(drive.Locks, Is.EquivalentTo(new[] { "scope-known-schoolless", "scope-sweep-known" }));
                Assert.That(drive.Published, Is.Empty, "No public reader granted for unresolved or mismatched scope.");
                using (var db = OpenContext(cs))
                {
                    foreach (int id in new[] { schoollessId, wrongStudentId, wrongSchoolId, sweepId })
                    {
                        var artifact = db.ExamPracticeArtifacts.Find(id);
                        Assert.That(artifact.SubmittedViewerError, Is.EqualTo(ExamPracticeCaptureWorker.ScopeHoldMessage));
                        Assert.That(artifact.Content, Is.EqualTo(evidence), "Existing evidence must not be lost on scope HOLD.");
                        Assert.That(artifact.DriveVerifiedRevisionId, Is.EqualTo("existing-synthetic-revision"));
                        Assert.That(artifact.DriveVerifiedAtUtc, Is.Not.Null);
                        Assert.That(artifact.CapturedAt, Is.Not.Null);
                        Assert.That(artifact.DriveLockedAt.HasValue, Is.EqualTo(id == schoollessId || id == sweepId));
                    }
                    // Dispose only this synthetic fixture's exact keys after evidence assertions.
                    var ids = new[] { schoollessId, wrongStudentId, wrongSchoolId, sweepId };
                    var attemptIds = db.ExamPracticeArtifacts.Where(a => ids.Contains(a.Id)).Select(a => a.AttemptId).ToList();
                    db.ExamPracticeCaptureJobs.RemoveRange(db.ExamPracticeCaptureJobs.Where(j => ids.Contains(j.ArtifactId)));
                    db.ExamPracticeArtifacts.RemoveRange(db.ExamPracticeArtifacts.Where(a => ids.Contains(a.Id)));
                    await db.SaveChangesAsync();
                    db.ExamAttempts.RemoveRange(db.ExamAttempts.Where(a => attemptIds.Contains(a.Id)));
                    await db.SaveChangesAsync();
                    db.Exams.Remove(db.Exams.Find(knownExamId));
                    db.Exams.Remove(db.Exams.Find(unknownExamId));
                    db.Questions.Remove(db.Questions.Find(scopeQuestionId));
                    await db.SaveChangesAsync();
                    db.Users.Remove(db.Users.Find(secondStudentId));
                    db.Schools.Remove(db.Schools.Find(secondSchoolId));
                    await db.SaveChangesAsync();
                }
            }
            finally { ExamPracticeCaptureWorker.OpenDb = previousOpen; }
        }

        private static async Task AssertGoogleWriterCutoffAsync(string cs)
        {
            // This fixture runs only inside the guarded disposable SQL catalog. Fake Drive
            // delays/loses a writer response while an independent SQL update crosses cutoff.
            var drive = new QueueDrive();
            var seeded = new List<(int Artifact, int Attempt, int Exam, int Question)>();
            async Task<(int Artifact, int Attempt, int Exam, int Question)> SeedAsync(string tag, bool expired)
            {
                using (var db = OpenContext(cs))
                {
                    var student = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                    var exam = new Exam { Title = tag, SchoolId = student.SchoolId, Grade = student.SchoolClass.Grade,
                        CreatedByUserId = student.Id, IsPublished = true, MaxAttempts = 1 };
                    var question = new Question { Grade = student.SchoolClass.Grade, SchoolId = student.SchoolId,
                        CreatedByUserId = student.Id, QuestionType = QuestionType.CloudPractice, ContentHtml = "<p>QA cutoff</p>",
                        OptionsJson = "{\"appType\":1}", AnswerKeyJson = "{\"rubric\":\"QA\"}" };
                    db.Exams.Add(exam);
                    db.Questions.Add(question);
                    await db.SaveChangesAsync();
                    var attempt = new ExamAttempt { ExamId = exam.Id, StudentId = student.Id, ClassId = student.ClassId,
                        Status = ExamAttemptStatus.Doing, ExpiresAt = expired ? DateTime.Now.AddSeconds(-1) : DateTime.Now.AddMinutes(2) };
                    db.ExamAttempts.Add(attempt);
                    await db.SaveChangesAsync();
                    var artifact = new ExamPracticeArtifact { AttemptId = attempt.Id, QuestionId = question.Id,
                        SchoolId = student.SchoolId.Value, StudentId = student.Id, AppType = WorkspaceAppType.GoogleDocs,
                        StorageVersion = PracticeStorageVersions.V1 };
                    db.ExamPracticeArtifacts.Add(artifact);
                    await db.SaveChangesAsync();
                    using (var tx = db.Database.BeginTransaction())
                    {
                        await PracticeDriveQueue.EnqueueAsync(db, PracticeDriveJobKind.CreateExamFile, artifact.Id, fileName: tag);
                        await db.SaveChangesAsync();
                        tx.Commit();
                    }
                    var item = (artifact.Id, attempt.Id, exam.Id, question.Id);
                    seeded.Add(item);
                    return item;
                }
            }
            async Task ExpireAsync(int attemptId)
            {
                using (var db = OpenContext(cs))
                {
                    var attempt = db.ExamAttempts.Find(attemptId);
                    attempt.ExpiresAt = DateTime.Now.AddSeconds(-1);
                    await db.SaveChangesAsync();
                }
            }
            var previousCaptureOpen = ExamPracticeCaptureWorker.OpenDb;
            ExamPracticeCaptureWorker.OpenDb = () => OpenContext(cs);
            try
            {
                var alreadyExpired = await SeedAsync("QA Google writer already expired inside answer grace", true);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, CancellationToken.None), Is.True);
                Assert.That(drive.CreateCalls, Is.Zero, "Queued writer cannot start after the actual cutoff.");
                using (var db = OpenContext(cs))
                {
                    Assert.That(db.ExamPracticeArtifacts.Find(alreadyExpired.Artifact).CloudFileId, Is.Null);
                    Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE TargetKind=2 AND TargetId=@p0",
                        alreadyExpired.Artifact).SingleAsync(), Is.Zero);
                }

                var lateReply = await SeedAsync("QA Google writer returns late", false);
                drive.OnCreate = () => ExpireAsync(lateReply.Attempt);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, CancellationToken.None), Is.True);
                string lateFile;
                Guid observedGeneration;
                using (var db = OpenContext(cs))
                {
                    var artifact = db.ExamPracticeArtifacts.Find(lateReply.Artifact);
                    lateFile = artifact.CloudFileId;
                    Assert.That(lateFile, Is.Not.Null.And.Not.Empty, "Known same scoped owner file persists for closure.");
                    Assert.That(artifact.EditUrl, Is.Null, "Late reply inside answer grace must not expose Google editor.");
                    Assert.That(db.ExamPracticeCaptureJobs.Find(artifact.Id).CaptureRequested, Is.False,
                        "Doing but past cutoff: durable lock-only, not fabricated capture.");
                    observedGeneration = await db.Database.SqlQuery<Guid>(@"SELECT GenerationId FROM dbo.PracticeWriterIntents
WHERE TargetKind=2 AND TargetId=@p0 AND ObservedAtUtc IS NOT NULL AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL",
                        lateReply.Artifact).SingleAsync();
                }
                Assert.That(await ExamPracticeCaptureWorker.ProcessNextAsync(drive, CancellationToken.None), Is.True);
                Assert.That(drive.WriterFiles.Contains(lateFile), Is.False);
                Assert.That(drive.Published, Is.Empty);
                using (var db = OpenContext(cs))
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0",
                        observedGeneration);
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, CancellationToken.None), Is.True);

                // Remote grant itself returns in time, but the final SQL ACK is delayed
                // until after cutoff. The stale SQL parameter alone must not preserve EditUrl.
                var delayedAck = await SeedAsync("QA Google writer ACK crosses cutoff", false);
                DateTime ackCutoff = DateTime.MinValue;
                drive.OnCreate = async () =>
                {
                    using (var db = OpenContext(cs))
                    {
                        var attempt = db.ExamAttempts.Find(delayedAck.Attempt);
                        attempt.ExpiresAt = DateTime.UtcNow.ToLocalTime().AddSeconds(5);
                        await db.SaveChangesAsync();
                        // Read the actual legacy SQL datetime precision for the interceptor.
                        ackCutoff = await db.Database.SqlQuery<DateTime>("SELECT ExpiresAt FROM dbo.ExamAttempts WHERE Id=@p0",
                            delayedAck.Attempt).SingleAsync();
                    }
                };
                var delayed = new DelayWriterAckAcrossCutoff(() => ackCutoff);
                DbInterception.Add(delayed);
                try { Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, CancellationToken.None), Is.True); }
                finally { DbInterception.Remove(delayed); }
                Assert.That(delayed.ObservedBeforeCutoff, Is.True, "Exercise a real stale SQL ACK parameter sampled before cutoff.");
                Guid delayedGeneration;
                using (var db = OpenContext(cs))
                {
                    var artifact = db.ExamPracticeArtifacts.Find(delayedAck.Artifact);
                    Assert.That(artifact.CloudFileId, Is.Not.Null.And.Not.Empty);
                    Assert.That(artifact.EditUrl, Is.Null, "Fresh final fence must revoke the uncommitted editor ACK.");
                    Assert.That(db.ExamPracticeCaptureJobs.Find(artifact.Id).CaptureRequested, Is.False);
                    delayedGeneration = await db.Database.SqlQuery<Guid>(@"SELECT GenerationId FROM dbo.PracticeWriterIntents
WHERE TargetKind=2 AND TargetId=@p0 AND ObservedAtUtc IS NOT NULL AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL",
                        delayedAck.Artifact).SingleAsync();
                }
                Assert.That(await ExamPracticeCaptureWorker.ProcessNextAsync(drive, CancellationToken.None), Is.True);
                using (var db = OpenContext(cs))
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0", delayedGeneration);
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, CancellationToken.None), Is.True);

                var lostReply = await SeedAsync("QA Google writer lost at cutoff", false);
                drive.FailAfterCreate = true;
                drive.OnCreate = () => ExpireAsync(lostReply.Attempt);
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, CancellationToken.None), Is.True);
                Guid dirty;
                string unknownFile;
                using (var db = OpenContext(cs))
                {
                    var job = db.PracticeDriveJobs.Single(j => j.Kind == PracticeDriveJobKind.CreateExamFile && j.TargetId == lostReply.Artifact);
                    unknownFile = drive.Files[job.DriveRequestKey];
                    dirty = await db.Database.SqlQuery<Guid>(@"SELECT GenerationId FROM dbo.PracticeWriterIntents
WHERE TargetKind=2 AND TargetId=@p0 AND ObservedAtUtc IS NULL AND AppliedAtUtc IS NULL AND CompletedAtUtc IS NULL", lostReply.Artifact).SingleAsync();
                    job.AvailableAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync();
                }
                int calls = drive.CreateCalls;
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, CancellationToken.None), Is.True);
                Assert.That(drive.CreateCalls, Is.EqualTo(calls), "Lost reply retry cannot grant writer after actual cutoff.");
                using (var db = OpenContext(cs))
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0", dirty);
                Assert.That(await PracticeWriterIntentJournal.ProcessRecoveryAsync(drive, CancellationToken.None), Is.True);
                Assert.That(drive.WriterFiles.Contains(unknownFile), Is.False);
                Assert.That(drive.RecoveryCalls.Last().PreserveReader, Is.False, "Unbound exact marker is orphan containment, never publication.");
                using (var db = OpenContext(cs))
                {
                    Assert.That(await db.Database.SqlQuery<int>(@"SELECT COUNT(*) FROM dbo.PracticeWriterIntents
WHERE GenerationId=@p0 AND ObservedAtUtc IS NULL AND VerifiedAtUtc IS NOT NULL AND CompletedAtUtc IS NULL", dirty).SingleAsync(), Is.EqualTo(1));
                    // Keep indeterminate journal evidence; only defer this synthetic orphan so
                    // later standalone journal scenarios select their exact target.
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeWriterIntents SET AvailableAtUtc=DATEADD(minute,30,SYSUTCDATETIME()) WHERE GenerationId=@p0", dirty);
                    var artifactIds = seeded.Select(x => x.Artifact).ToList();
                    var attemptIds = seeded.Select(x => x.Attempt).ToList();
                    var examIds = seeded.Select(x => x.Exam).ToList();
                    var questionIds = seeded.Select(x => x.Question).ToList();
                    db.ExamPracticeCaptureJobs.RemoveRange(db.ExamPracticeCaptureJobs.Where(j => artifactIds.Contains(j.ArtifactId)));
                    db.ExamPracticeArtifacts.RemoveRange(db.ExamPracticeArtifacts.Where(a => artifactIds.Contains(a.Id)));
                    await db.SaveChangesAsync();
                    db.ExamAttempts.RemoveRange(db.ExamAttempts.Where(a => attemptIds.Contains(a.Id)));
                    await db.SaveChangesAsync();
                    db.Exams.RemoveRange(db.Exams.Where(e => examIds.Contains(e.Id)));
                    db.Questions.RemoveRange(db.Questions.Where(q => questionIds.Contains(q.Id)));
                    await db.SaveChangesAsync();
                }
            }
            finally { ExamPracticeCaptureWorker.OpenDb = previousCaptureOpen; }
        }

        private sealed class DelayWriterAckAcrossCutoff : DbCommandInterceptor
        {
            private readonly Func<DateTime> cutoff;
            internal bool ObservedBeforeCutoff { get; private set; }
            internal DelayWriterAckAcrossCutoff(Func<DateTime> cutoff) { this.cutoff = cutoff; }

            public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> interceptionContext)
            {
                if (ObservedBeforeCutoff || command.Transaction == null ||
                    !command.CommandText.Contains("UPDATE j SET AppliedAtUtc=SYSUTCDATETIME()")) return;
                DateTime deadline = cutoff();
                if (deadline == DateTime.MinValue) return;
                DateTime sampled = (DateTime)command.Parameters["@localNow"].Value;
                ObservedBeforeCutoff = sampled < deadline;
                TimeSpan wait = deadline - DateTime.UtcNow.ToLocalTime() + TimeSpan.FromMilliseconds(120);
                if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            }
        }

        private static async Task AssertConcurrentStudentTopicStartsAsync(string cs)
        {
            int topicId, studentId;
            UserSessionModel studentSession;
            using (var db = OpenContext(cs))
            {
                var student = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                studentId = student.Id;
                studentSession = new UserSessionModel { UserId = student.Id, Role = UserRole.Student,
                    SchoolId = student.SchoolId, ClassId = student.ClassId, Grade = student.SchoolClass.Grade, FullName = "QA fixture" };
                var topic = new PracticeTopic { Title = "G2-start-lock-fixture", Grade = student.SchoolClass.Grade,
                    SchoolId = student.SchoolId, AppType = WorkspaceAppType.GoogleDocs, IsPublished = true, CreatedByUserId = student.Id };
                db.PracticeTopics.Add(topic);
                await db.SaveChangesAsync();
                topicId = topic.Id;
            }

            string resource = "ITExam.Practice.StudentTopic." + studentId + "." + topicId;
            using (var first = OpenContext(cs))
            using (var second = OpenContext(cs))
            using (var firstTx = first.Database.BeginTransaction())
            using (var secondTx = second.Database.BeginTransaction())
            {
                Assert.That(await PracticeWorkspaceService.AcquireStudentTopicLockAsync(first, studentId, topicId), Is.True);
                Assert.That(await second.Database.SqlQuery<int>("SELECT APPLOCK_TEST('public',@p0,'Exclusive','Transaction')", resource).SingleAsync(), Is.Zero);
                firstTx.Rollback();
                Assert.That(await PracticeWorkspaceService.AcquireStudentTopicLockAsync(second, studentId, topicId), Is.True);
                secondTx.Commit();
            }

            var fake = new QueueDrive();
            foreach (int concurrency in new[] { 2, 10, 30 })
            {
                var calls = Enumerable.Range(0, concurrency).Select(async _ =>
                {
                    using (var db = OpenContext(cs))
                        return await new PracticeWorkspaceService(db, fake, storageVersion: () => PracticeStorageVersions.V1)
                            .StartOrResumePracticeAsync(topicId, studentSession);
                });
                var results = await Task.WhenAll(calls);
                Assert.That(results.All(r => r.IsSuccess), Is.True, "All concurrent clients resume the same practice.");
                Assert.That(results.Select(r => r.Data.Id).Distinct().Count(), Is.EqualTo(1));
            }
            using (var db = OpenContext(cs))
            {
                var rows = await db.StudentPractices.Where(p => p.StudentId == studentId && p.TopicId == topicId).ToListAsync();
                Assert.That(rows.Count, Is.EqualTo(1));
                int createdPracticeId = rows[0].Id;
                var job = await db.PracticeDriveJobs.SingleAsync(j => j.TargetId == createdPracticeId && j.Kind == PracticeDriveJobKind.CreatePracticeFile);
                Assert.That(fake.CreateCalls, Is.Zero);
                // Synthetic test cleanup only, not a business-data deduplication migration.
                db.PracticeDriveJobs.Remove(job);
                db.StudentPractices.Remove(rows[0]);
                db.PracticeTopics.Remove(await db.PracticeTopics.FindAsync(topicId));
                await db.SaveChangesAsync();
            }
        }

        private static async Task AssertDurablePracticeClosuresAsync(string cs)
        {
            UserSessionModel student;
            int id, topicId;
            Guid generation = Guid.NewGuid(), request = Guid.NewGuid();
            string file = "synthetic-close-" + generation.ToString("N");
            using (var db = OpenContext(cs))
            {
                var user = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                student = new UserSessionModel { UserId = user.Id, Role = UserRole.Student, SchoolId = user.SchoolId,
                    ClassId = user.ClassId, Grade = user.SchoolClass.Grade, FullName = "QA closure" };
                var topic = new PracticeTopic { Title = "QA closure intent", Grade = user.SchoolClass.Grade,
                    SchoolId = student.SchoolId, AppType = WorkspaceAppType.GoogleDocs, IsPublished = true, CreatedByUserId = user.Id };
                db.PracticeTopics.Add(topic); await db.SaveChangesAsync(); topicId = topic.Id;
                var practice = new StudentPractice { StudentId=user.Id, ClassId=user.ClassId, TopicId=topic.Id,
                    PracticeTitle="QA closure", AppType=WorkspaceAppType.GoogleDocs, CloudFileId=file,
                    PermissionId="u:link:synthetic", FileUrl="https://example.invalid/edit", EmbedUrl="https://example.invalid/embed",
                    AccessMode=WorkspaceAccessMode.AnyoneCanEdit, Status=PracticeStatus.InProgress, StorageVersion=PracticeStorageVersions.V2,
                    EditExpiresAt=DateTime.Now.AddMinutes(20), WorkspaceOpenId=generation, Score=3m, TeacherFeedback="prior synthetic feedback" };
                db.StudentPractices.Add(practice); await db.SaveChangesAsync(); id=practice.Id;
            }
            var drive = new QueueDrive();
            drive.WriterFiles.Add(file);
            drive.OnPublication = async () =>
            {
                // Simulated slow Drive. This independent real SQL write must complete before
                // remote return, while the durable closure fence denies editor disclosure.
                await Task.Delay(5000);
                using (var db=OpenContext(cs))
                {
                    db.Database.CommandTimeout=3;
                    Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PracticeTitle=PracticeTitle WHERE Id=@p0", id), Is.EqualTo(1));
                    Assert.That(await PracticeClosureIntent.HasActiveAsync(db,id), Is.True);
                    var pending=(await PracticeClosureIntent.PendingForStudentAsync(db,student)).Single(x=>x.PracticeId==id);
                    Assert.That(pending.RequestId,Is.EqualTo(request));
                    var staleScope=new UserSessionModel { UserId=student.UserId,Role=UserRole.Student,SchoolId=student.SchoolId,ClassId=student.ClassId+10000,Grade=student.Grade };
                    Assert.That((await PracticeClosureIntent.PendingForStudentAsync(db,staleScope)).Single(x=>x.PracticeId==id).RequestId,Is.Null);
                    Assert.That((await new PracticeWorkspaceService(db,drive).GetOpenedWorkspaceAsync(topicId,student)).IsSuccess, Is.False);
                    var current=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                    Assert.That(current.Status, Is.EqualTo(PracticeStatus.InProgress));
                    Assert.That(current.Score, Is.EqualTo(3m));
                }
                throw new IOException("synthetic lost closure reply");
            };
            using (var db=OpenContext(cs))
            {
                var pending=await new PracticeWorkspaceService(db,drive).CloseAndDowngradePracticeAsync(id,student,true,generation,request);
                Assert.That(pending.IsSuccess, Is.False);
                Assert.That(pending.Data, Is.True, "Durable pending is not a submit ACK.");
                var journal=await PracticeClosureIntent.ReadAsync(db,request);
                Assert.That(journal, Is.Not.Null);
                Assert.That(journal.Indeterminate, Is.True);
                Assert.That(journal.CompletedAtUtc, Is.Null);
                Assert.That(drive.Published.Count, Is.EqualTo(1));
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE RequestId=@p0",request);
            }
            drive.OnPublication=null;
            using (var db=OpenContext(cs))
            {
                var service=new PracticeWorkspaceService(db,drive);
                Assert.That((await service.CloseAndDowngradePracticeAsync(id,student,true,generation,request)).IsSuccess, Is.True);
                var receipt=await PracticeClosureIntent.ReadAsync(db,request);
                Assert.That(receipt.Indeterminate, Is.True, "Monotonic closure may apply but uncertainty remains durable.");
                Assert.That(receipt.AppliedAtUtc, Is.Not.Null);
                Assert.That(receipt.VerifiedAtUtc, Is.Not.Null);
                var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                Assert.That(row.Status, Is.EqualTo(PracticeStatus.Submitted));
                Assert.That(row.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                Assert.That(row.Score, Is.EqualTo(3m));
                Assert.That(row.TeacherFeedback, Is.EqualTo("prior synthetic feedback"));
                Assert.That((await service.CloseAndDowngradePracticeAsync(id,student,true,generation,request)).IsSuccess, Is.True);
                Assert.That(drive.Published.Count, Is.EqualTo(2), "Exact replay does not call Drive again.");
            }
            // Fresh context per replay: never mistake an earlier tracked snapshot for the current scope.
            async Task<bool> Replay()
            {
                using(var db=OpenContext(cs))
                    return (await new PracticeWorkspaceService(db,drive).CloseAndDowngradePracticeAsync(id,student,true,generation,request)).IsSuccess;
            }
            int oldSubject, otherSubject;
            using(var db=OpenContext(cs))
            {
                oldSubject=(await db.PracticeTopics.FindAsync(topicId)).SubjectId;
                var subject=new Subject { SubjectCode="qa-"+Guid.NewGuid().ToString("N").Substring(0,10), SubjectName="QA replay scope", IsActive=true };
                db.Subjects.Add(subject); await db.SaveChangesAsync(); otherSubject=subject.Id;
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",topicId,otherSubject);
            }
            Assert.That(await Replay(),Is.False,"Same nonce must not ACK changed subject scope.");
            using(var db=OpenContext(cs))
            {
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",topicId,oldSubject);
                db.Subjects.Remove(await db.Subjects.FindAsync(otherSubject)); await db.SaveChangesAsync();
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET AppType=@p1 WHERE Id=@p0",id,(int)WorkspaceAppType.GoogleSheets);
            }
            Assert.That(await Replay(),Is.False,"Same nonce must not ACK changed application.");
            using(var db=OpenContext(cs))
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET AppType=@p1,StorageVersion=@p2 WHERE Id=@p0",id,(int)WorkspaceAppType.GoogleDocs,PracticeStorageVersions.V1);
            Assert.That(await Replay(),Is.False,"Same nonce must not ACK changed storage version.");
            var laterGeneration=Guid.NewGuid();
            using(var db=OpenContext(cs))
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET StorageVersion=@p1,WorkspaceOpenId=@p2 WHERE Id=@p0",id,PracticeStorageVersions.V2,laterGeneration);
            Assert.That(await Replay(),Is.True,"Exact historical same-scope receipt remains idempotent.");
            Assert.That(drive.Published.Count,Is.EqualTo(2),"None of the replay probes invoke Drive.");
            using(var db=OpenContext(cs))
            {
                var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                Assert.That(row.WorkspaceOpenId,Is.EqualTo(laterGeneration));
                Assert.That(row.Status,Is.EqualTo(PracticeStatus.Submitted)); Assert.That(row.Score,Is.EqualTo(3m));
                Assert.That(row.TeacherFeedback,Is.EqualTo("prior synthetic feedback"));
                // Deliberate test-only disposal of exact synthetic intent/target.
                await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeClosureIntents WHERE RequestId=@p0 AND PracticeId=@p1",request,id);
                db.StudentPractices.Remove(await db.StudentPractices.FindAsync(id));
                db.PracticeTopics.Remove(await db.PracticeTopics.FindAsync(topicId));
                await db.SaveChangesAsync();
            }
            TestContext.WriteLine("Private SQL closure: slow fake Drive permits independent write, exact owner pending nonce, sticky lost reply, verified monotonic ACK, previous grade preserved, stale scope replay denied.");
        }

        private static async Task AssertPracticeClosureFaultsAsync(string cs)
        {
            foreach (string scenario in new[] { "pause-lost", "unknown-writer", "observed-writer", "quota", "forbidden", "stale-generation" })
            {
                UserSessionModel actor;
                int id, topicId;
                Guid open = Guid.NewGuid(), nonce = Guid.NewGuid(), writer = Guid.NewGuid();
                string file = "synthetic-closure-fault-" + open.ToString("N");
                bool submit = scenario != "pause-lost";
                using (var db=OpenContext(cs))
                {
                    var student = db.Users.Include(u=>u.SchoolClass).Single(u=>u.Username=="hs_khoi6");
                    actor = new UserSessionModel { UserId=student.Id, Role=UserRole.Student, SchoolId=student.SchoolId,
                        ClassId=student.ClassId, Grade=student.SchoolClass.Grade };
                    var topic = new PracticeTopic { Title="QA closure failure "+scenario, Grade=student.SchoolClass.Grade,
                        SchoolId=student.SchoolId, AppType=WorkspaceAppType.GoogleDocs, IsPublished=true, CreatedByUserId=student.Id };
                    db.PracticeTopics.Add(topic); await db.SaveChangesAsync(); topicId=topic.Id;
                    var row=new StudentPractice { StudentId=student.Id, TopicId=topicId, ClassId=student.ClassId,
                        PracticeTitle="QA synthetic closure failure", AppType=WorkspaceAppType.GoogleDocs,
                        CloudFileId=file, FileUrl="https://example.invalid/edit", EmbedUrl="https://example.invalid/embed",
                        PermissionId="u:link:synthetic", WorkspaceOpenId=open, StorageVersion=PracticeStorageVersions.V2,
                        Status=PracticeStatus.InProgress, AccessMode=WorkspaceAccessMode.AnyoneCanEdit, Score=4m,
                        TeacherFeedback="preserve prior", EditExpiresAt=DateTime.Now.AddMinutes(12) };
                    db.StudentPractices.Add(row); await db.SaveChangesAsync(); id=row.Id;
                    if (scenario=="unknown-writer" || scenario=="observed-writer")
                    {
                        await db.Database.ExecuteSqlCommandAsync(@"INSERT dbo.PracticeWriterIntents
(GenerationId,JobId,TargetKind,TargetId,StudentId,SchoolId,AppType,ExpectedFileId,ExpectedPermissionId,CreatedAtUtc)
VALUES(@p0,-1,1,@p1,@p2,@p3,@p4,@p5,N'u:link:synthetic',SYSUTCDATETIME())",
                            writer,id,actor.UserId,actor.SchoolId.Value,(int)WorkspaceAppType.GoogleDocs,file);
                        if (scenario=="observed-writer")
                            await db.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.PracticeWriterIntents SET ObservedFileId=@p1,
ObservedPermissionId=N'u:link:synthetic',ObservedAtUtc=SYSUTCDATETIME(),AppliedAtUtc=SYSUTCDATETIME() WHERE GenerationId=@p0",writer,file);
                    }
                }
                var drive=new QueueDrive();
                drive.WriterFiles.Add(file);
                if (scenario=="pause-lost") drive.OnContainment=()=>throw new IOException("synthetic lost pause response");
                if (scenario=="quota") drive.OnPublication=()=>throw new DriveBusyException(new GoogleApiException("drive","synthetic quota"){HttpStatusCode=(HttpStatusCode)429});
                if (scenario=="forbidden") drive.OnPublication=()=>throw new GoogleApiException("drive","synthetic forbidden"){HttpStatusCode=HttpStatusCode.Forbidden};
                if (scenario=="stale-generation") drive.OnPublication=async ()=>{
                    // Direct synthetic concurrent replacement bypasses the app fence to exercise final CAS.
                    using(var db=OpenContext(cs))
                        Assert.That(await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET WorkspaceOpenId=@p1 WHERE Id=@p0",id,Guid.NewGuid()),Is.EqualTo(1));
                };
                using(var db=OpenContext(cs))
                {
                    var result=await new PracticeWorkspaceService(db,drive).CloseAndDowngradePracticeAsync(id,actor,submit,open,nonce);
                    var receipt=await PracticeClosureIntent.ReadAsync(db,nonce);
                    Assert.That(receipt,Is.Not.Null,scenario);
                    Assert.That(result.IsSuccess,Is.EqualTo(scenario=="observed-writer"),scenario);
                    if (scenario=="observed-writer")
                    {
                        Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE GenerationId=@p0 AND CompletedAtUtc IS NOT NULL",writer).SingleAsync(),Is.EqualTo(1));
                    }
                    else
                    {
                        Assert.That(result.Data,Is.True,scenario);
                        Assert.That(receipt.CompletedAtUtc,Is.Null,scenario);
                        Assert.That(await PracticeClosureIntent.HasActiveAsync(db,id),Is.True);
                        var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==id);
                        Assert.That(row.Status,Is.EqualTo(PracticeStatus.InProgress));
                        Assert.That(row.Score,Is.EqualTo(4m));
                        Assert.That(row.TeacherFeedback,Is.EqualTo("preserve prior"));
                        if(scenario=="unknown-writer")
                        {
                            Assert.That(drive.Published,Is.Empty);
                            Assert.That(drive.RecoveryCalls.Count,Is.EqualTo(1));
                            Assert.That(receipt.State,Is.EqualTo((byte)PracticeClosureState.Hold));
                            Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeWriterIntents WHERE GenerationId=@p0 AND CompletedAtUtc IS NULL AND ObservedAtUtc IS NULL",writer).SingleAsync(),Is.EqualTo(1));
                        }
                        if(scenario=="stale-generation")
                            Assert.That(receipt.State,Is.EqualTo((byte)PracticeClosureState.Hold));
                        if(scenario=="pause-lost"||scenario=="quota"||scenario=="forbidden")
                        {
                            Assert.That(receipt.Indeterminate,Is.EqualTo(scenario=="pause-lost"));
                            await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeClosureIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE RequestId=@p0",nonce);
                        }
                    }
                }
                drive.OnPublication=null; drive.OnContainment=null;
                if(scenario=="pause-lost" || scenario=="quota"||scenario=="forbidden"||scenario=="unknown-writer")
                {
                    using(var db=OpenContext(cs))
                    {
                        var result=await new PracticeWorkspaceService(db,drive).CloseAndDowngradePracticeAsync(id,actor,submit,open,nonce);
                        bool success=scenario=="quota"||scenario=="forbidden";
                        Assert.That(result.IsSuccess,Is.EqualTo(success),scenario);
                        var receipt=await PracticeClosureIntent.ReadAsync(db,nonce);
                        Assert.That(receipt.State,Is.EqualTo((byte)(success?PracticeClosureState.Applied:PracticeClosureState.Hold)),scenario);
                        if(scenario=="pause-lost"||scenario=="unknown-writer")
                        {
                            int calls=drive.RecoveryCalls.Count;
                            Assert.That((await new PracticeWorkspaceService(db,drive).CloseAndDowngradePracticeAsync(id,actor,submit,open,nonce)).IsSuccess,Is.False);
                            Assert.That(drive.RecoveryCalls.Count,Is.EqualTo(calls),"Sticky ambiguous pause/unknown writer not blindly retried");
                            Assert.That((await new PracticeWorkspaceService(db,drive).GetOpenedWorkspaceAsync(topicId,actor)).IsSuccess,Is.False);
                        }
                    }
                }
                using(var db=OpenContext(cs))
                {
                    // Exact disposable synthetic-only cleanup; runtime never deletes unresolved intent.
                    await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeClosureIntents WHERE RequestId=@p0 AND PracticeId=@p1",nonce,id);
                    await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeWriterIntents WHERE GenerationId=@p0 AND TargetId=@p1",writer,id);
                    db.StudentPractices.Remove(await db.StudentPractices.FindAsync(id));
                    db.PracticeTopics.Remove(await db.PracticeTopics.FindAsync(topicId));
                    await db.SaveChangesAsync();
                }
                TestContext.WriteLine("Private SQL closure fault case PASS: "+scenario);
            }
        }

        // Insert into existing PracticeDriveQueueTests class. Diagnostic ONLY.
        // Call from the existing guarded private LocalDB composite fixture, after migration48,
        // behind opt-in ITEXAM_CHARACTERIZE_LEGACY_GRADE_BULK=1. Do not include in normal future
        // green regression when grade/bulk is fixed; replacement must assert writes SUCCEED.
        // Add using itexam_v2.Services.Dashboard;
        // All objects below are disposable synthetic fixture rows in the exact marked database.
        private static async Task CharacterizeLegacyGradeBulkTransactionsAsync(string cs)
        {
            string suffix=Guid.NewGuid().ToString("N").Substring(0,10);
            int schoolId, classId, teacherId, topicId, assignmentId, aId, bId, studentAId, studentBId, schoolAdminId, systemAdminId, subjectId;
            UserSessionModel teacher, schoolAdmin, systemAdmin;
            using(var db=OpenContext(cs))
            {
                schoolId=(await db.Schools.FirstAsync(s=>s.IsActive)).Id;
                subjectId=(await db.Subjects.FirstAsync(s=>s.IsActive)).Id;
                var cls=new SchoolClass { SchoolId=schoolId, ClassName="QA-"+suffix, Grade=GradeLevel.Grade6, SchoolYear="2026-2027", IsActive=true };
                db.Classes.Add(cls); await db.SaveChangesAsync(); classId=cls.Id;
                var t=new AppUser { Username="qa-g-"+suffix, Email="qa-g-"+suffix+"@example.invalid", FullName="QA teacher", Role=UserRole.Teacher, SchoolId=schoolId, SubjectId=subjectId, IsActive=true, SecurityStamp=Guid.NewGuid().ToString("N") };
                var a=new AppUser { Username="qa-a-"+suffix, Email="qa-a-"+suffix+"@example.invalid", FullName="QA student A", Role=UserRole.Student, SchoolId=schoolId, ClassId=classId, IsActive=true, SecurityStamp=Guid.NewGuid().ToString("N") };
                var b=new AppUser { Username="qa-b-"+suffix, Email="qa-b-"+suffix+"@example.invalid", FullName="QA student B", Role=UserRole.Student, SchoolId=schoolId, ClassId=classId, IsActive=true, SecurityStamp=Guid.NewGuid().ToString("N") };
                var sa=new AppUser { Username="qa-sa-"+suffix, Email="qa-sa-"+suffix+"@example.invalid", FullName="QA school admin", Role=UserRole.Admin, SchoolId=schoolId, IsActive=true, SecurityStamp=Guid.NewGuid().ToString("N") };
                var ga=new AppUser { Username="qa-ga-"+suffix, Email="qa-ga-"+suffix+"@example.invalid", FullName="QA system admin", Role=UserRole.Admin, SchoolId=null, IsActive=true, SecurityStamp=Guid.NewGuid().ToString("N") };
                db.Users.AddRange(new[]{t,a,b,sa,ga}); await db.SaveChangesAsync(); teacherId=t.Id; studentAId=a.Id; studentBId=b.Id; schoolAdminId=sa.Id; systemAdminId=ga.Id;
                var assign=new TeacherClassAssignment { TeacherId=teacherId, ClassId=classId, SubjectId=subjectId, SchoolYear=cls.SchoolYear, IsActive=true };
                db.TeacherClassAssignments.Add(assign); await db.SaveChangesAsync(); assignmentId=assign.Id;
                teacher=new UserSessionModel { UserId=teacherId,Role=UserRole.Teacher,SchoolId=schoolId,SubjectId=subjectId,FullName=t.FullName };
                // Effective source denies admins even if outer endpoint allows the Role enum.
                schoolAdmin=new UserSessionModel{UserId=schoolAdminId,Role=UserRole.Admin,SchoolId=schoolId};
                systemAdmin=new UserSessionModel{UserId=systemAdminId,Role=UserRole.Admin,SchoolId=null};
                var topic=new PracticeTopic { Title="QA grade/bulk lock characterization", SchoolId=schoolId, SubjectId=subjectId,
                    Grade=cls.Grade, AppType=WorkspaceAppType.GoogleDocs, IsPublished=true, CreatedByUserId=teacherId };
                db.PracticeTopics.Add(topic); await db.SaveChangesAsync(); topicId=topic.Id;
                StudentPractice Row(int student,string file) => new StudentPractice { TopicId=topicId, StudentId=student,ClassId=classId,
                    PracticeTitle="QA lock", AppType=WorkspaceAppType.GoogleDocs, CloudFileId=file, FileUrl="https://example.invalid/edit", EmbedUrl="https://example.invalid/embed", PermissionId="u:link:synthetic",
                    WorkspaceOpenId=Guid.NewGuid(),StorageVersion=PracticeStorageVersions.V2,AccessMode=WorkspaceAccessMode.AnyoneCanEdit,
                    Status=PracticeStatus.InProgress,EditExpiresAt=DateTime.Now.AddHours(12),Score=2m,TeacherFeedback="prior" };
                var pa=Row(studentAId,"synthetic-qa-a-"+suffix); var pb=Row(studentBId,"synthetic-qa-b-"+suffix);
                db.StudentPractices.AddRange(new[]{pa,pb}); await db.SaveChangesAsync(); aId=pa.Id; bId=pb.Id;
            }
            // Expect only SQL timeout -2 in the baseline (no real Drive). A different provider or
            // constraint failure does not count as proof of blocking.
            async Task ExpectBlocked(int id)
            {
                using(var independent=OpenContext(cs))
                {
                    independent.Database.CommandTimeout=1;
                    Exception failure=null;
                    try { await independent.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PracticeTitle=N'QA independent probe' WHERE Id=@p0",id); }
                    catch(Exception ex) { failure=ex; }
                    while(failure!=null && !(failure is SqlException)) failure=failure.InnerException;
                    Assert.That((failure as SqlException)?.Number,Is.EqualTo(-2),"Legacy row UPDLOCK spans fake Drive call; this assertion must be inverted after split.");
                }
            }
            try
            {
                var drive=new QueueDrive();
                drive.WriterFiles.Add("synthetic-qa-a-"+suffix); drive.WriterFiles.Add("synthetic-qa-b-"+suffix);
                foreach(var unauthorized in new[]{schoolAdmin,systemAdmin,
                    new UserSessionModel{UserId=teacherId,Role=UserRole.Teacher,SchoolId=schoolId+9000,SubjectId=subjectId}})
                {
                    using(var db=OpenContext(cs))
                    {
                        Assert.That((await new PracticeWorkspaceService(db,drive).GradePracticeAsync(aId,"8.25","new",unauthorized)).IsSuccess,Is.False);
                        Assert.That((await new DashboardService(db,new DrawingAuth(unauthorized),drive).LockOpenPracticesByClassAndTopicAsync(classId,topicId,unauthorized)).IsSuccess,Is.False);
                    }
                }
                using(var db=OpenContext(cs))
                {
                    var assignment=await db.TeacherClassAssignments.FindAsync(assignmentId); assignment.IsActive=false; await db.SaveChangesAsync();
                    Assert.That((await new PracticeWorkspaceService(db,drive).GradePracticeAsync(aId,"8.25","new",teacher)).IsSuccess,Is.False);
                    Assert.That((await new DashboardService(db,new DrawingAuth(teacher),drive).LockOpenPracticesByClassAndTopicAsync(classId,topicId,teacher)).IsSuccess,Is.False);
                    assignment.IsActive=true; await db.SaveChangesAsync();
                    Assert.That((await new DashboardService(db,new DrawingAuth(teacher),drive).LockOpenPracticesByClassAndTopicAsync(classId+9000,topicId,teacher)).IsSuccess,Is.False);
                }
                int alienSubject;
                using(var db=OpenContext(cs))
                {
                    var subject=new Subject { SubjectCode="qa-other-"+suffix,SubjectName="QA unassigned subject",IsActive=true };
                    db.Subjects.Add(subject);await db.SaveChangesAsync(); alienSubject=subject.Id;
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",topicId,alienSubject);
                }
                try
                {
                    using(var db=OpenContext(cs))
                    {
                        Assert.That((await new PracticeWorkspaceService(db,drive).GradePracticeAsync(aId,"8.25","new",teacher)).IsSuccess,Is.False);
                        Assert.That((await new DashboardService(db,new DrawingAuth(teacher),drive).LockOpenPracticesByClassAndTopicAsync(classId,topicId,teacher)).IsSuccess,Is.False);
                    }
                }
                finally
                {
                    using(var db=OpenContext(cs))
                    {
                        await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeTopics SET SubjectId=@p1 WHERE Id=@p0",topicId,subjectId);
                        db.Subjects.Remove(await db.Subjects.FindAsync(alienSubject));await db.SaveChangesAsync();
                    }
                }
                Assert.That(drive.Published,Is.Empty);
                drive.OnPublication=async()=>{await ExpectBlocked(aId); throw new IOException("synthetic lost grade closure response");};
                using(var db=OpenContext(cs))
                {
                    // Current GradePracticeAsync has no provider catch; rollback disposes the tx.
                    IOException lost=null;
                    try { await new PracticeWorkspaceService(db,drive).GradePracticeAsync(aId,"8.25","new grade",teacher); }
                    catch(IOException ex) { lost=ex; }
                    Assert.That(lost,Is.Not.Null,"Expected synthetic lost reply, not an unrelated failure.");
                }
                using(var db=OpenContext(cs))
                {
                    var row=await db.StudentPractices.AsNoTracking().SingleAsync(p=>p.Id==aId);
                    Assert.That(row.Status,Is.EqualTo(PracticeStatus.InProgress)); Assert.That(row.Score,Is.EqualTo(2m));
                    Assert.That(row.TeacherFeedback,Is.EqualTo("prior")); Assert.That(row.GradedAt,Is.Null);
                    Assert.That(drive.WriterFiles.Contains("synthetic-qa-a-"+suffix),Is.False,"Remote effect survived rollback");
                }
                // Bulk locks even a later row before the first remote begins. Lost response on
                // second means first applied/second retry despite both fake files actually locked.
                int call=0; int collectedId=Math.Min(aId,bId), retryId=Math.Max(aId,bId);
                drive.OnPublication=async()=>{
                    call++;
                    if(call==1){await ExpectBlocked(aId); await ExpectBlocked(bId);}
                    else throw new IOException("synthetic lost collection reply");
                };
                using(var db=OpenContext(cs))
                {
                    var result=await new DashboardService(db,new DrawingAuth(teacher),drive).LockOpenPracticesByClassAndTopicAsync(classId,topicId,teacher);
                    Assert.That(result.IsSuccess,Is.True,result.Message);
                    Assert.That(result.Data.CollectedCount,Is.EqualTo(1)); Assert.That(result.Data.NeedsRetryCount,Is.EqualTo(1));
                    Assert.That(result.Data.FailedPractices.Single().PracticeId,Is.EqualTo(retryId)); Assert.That(result.Data.FailedPractices.Single().SaveFailed,Is.False);
                }
                using(var db=OpenContext(cs))
                {
                    Assert.That((await db.StudentPractices.FindAsync(collectedId)).Status,Is.EqualTo(PracticeStatus.Submitted));
                    var b=await db.StudentPractices.FindAsync(retryId); Assert.That(b.Status,Is.EqualTo(PracticeStatus.InProgress)); Assert.That(b.Score,Is.EqualTo(2m));
                    Assert.That(drive.WriterFiles.Contains("synthetic-qa-b-"+suffix),Is.False);
                }
                drive.OnPublication=null;
                using(var db=OpenContext(cs))
                {
                    // Existing LockExpiredPracticesAsync is explicit lock-all despite its name.
                    Assert.That((await db.StudentPractices.FindAsync(retryId)).EditExpiresAt,Is.GreaterThan(DateTime.Now));
                    var result=await new DashboardService(db,new DrawingAuth(teacher),drive).LockExpiredPracticesAsync();
                    Assert.That(result.IsSuccess,Is.True,result.Message); Assert.That(result.Data,Is.EqualTo(1));
                }
                using(var db=OpenContext(cs))
                {
                    Assert.That((await db.StudentPractices.FindAsync(retryId)).Status,Is.EqualTo(PracticeStatus.Submitted));
                    drive.Published.Clear();
                    var applied=await new PracticeWorkspaceService(db,drive).GradePracticeAsync(collectedId,"8.255","  new grade  ",teacher);
                    Assert.That(applied.IsSuccess,Is.True,applied.Message);
                    var graded=await db.StudentPractices.FindAsync(collectedId);
                    Assert.That(graded.Status,Is.EqualTo(PracticeStatus.Graded)); Assert.That(graded.Score,Is.EqualTo(8.26m));
                    Assert.That(graded.TeacherFeedback,Is.EqualTo("new grade")); Assert.That(drive.Published,Is.Empty,"Already-closed SQL-only path");
                }
                TestContext.WriteLine("Legacy grade/bulk characterization: same/other row blocked during fake Drive, remote lost-reply survives SQL rollback, bulk partial, future-deadline lock-all and SQL-only closed grade.");
            }
            finally
            {
                // Delete only fixture-owned exact IDs, in dependency order. No real data or keys.
                using(var db=OpenContext(cs))
                {
                    foreach(var row in await db.StudentPractices.Where(p=>p.Id==aId||p.Id==bId).ToListAsync())db.StudentPractices.Remove(row);
                    await db.SaveChangesAsync();
                    db.PracticeTopics.Remove(await db.PracticeTopics.FindAsync(topicId));
                    db.TeacherClassAssignments.Remove(await db.TeacherClassAssignments.FindAsync(assignmentId));await db.SaveChangesAsync();
                    foreach(var row in await db.Users.Where(u=>u.Id==teacherId||u.Id==studentAId||u.Id==studentBId||u.Id==schoolAdminId||u.Id==systemAdminId).ToListAsync())db.Users.Remove(row);
                    await db.SaveChangesAsync();db.Classes.Remove(await db.Classes.FindAsync(classId));await db.SaveChangesAsync();
                }
            }
        }

        private static async Task AssertDurableDrawingUploadsAsync(string cs)
        {
            UserSessionModel student;
            int practiceId, attemptId, questionId;
            using (var db = OpenContext(cs))
            {
                var user = db.Users.Include(u => u.SchoolClass).Single(u => u.Username == "hs_khoi6");
                student = new UserSessionModel { UserId = user.Id, Role = UserRole.Student, SchoolId = user.SchoolId,
                    ClassId = user.ClassId, Grade = user.SchoolClass.Grade, FullName = "QA drawing" };
                var topic = new PracticeTopic { Title = "QA drawing outbox", Grade = user.SchoolClass.Grade,
                    SchoolId = user.SchoolId, AppType = WorkspaceAppType.DrawIO, IsPublished = true, CreatedByUserId = user.Id };
                db.PracticeTopics.Add(topic);
                await db.SaveChangesAsync();
                var practice = PracticeWorkspaceService.NewDrawingPractice(topic, student, "QA drawing", 15, PracticeStorageVersions.V2);
                practice.DrawingFileId = "old-practice";
                db.StudentPractices.Add(practice);
                var question = new Question { Grade = user.SchoolClass.Grade, SchoolId = user.SchoolId, CreatedByUserId = user.Id,
                    QuestionType = QuestionType.CloudPractice, ContentHtml = "<p>QA drawing</p>",
                    OptionsJson = "{\"appType\":4}", AnswerKeyJson = "{\"rubric\":\"QA\"}" };
                var exam = new Exam { Title = "QA drawing outbox", Grade = user.SchoolClass.Grade, SchoolId = user.SchoolId,
                    CreatedByUserId = user.Id, IsPublished = true, MaxAttempts = 1 };
                var eq = new ExamQuestion { Question = question, Score = 3m, OrderIndex = 1 };
                exam.ExamQuestions.Add(eq);
                db.Exams.Add(exam);
                await db.SaveChangesAsync();
                var attempt = new ExamAttempt { ExamId = exam.Id, StudentId = user.Id, ClassId = user.ClassId,
                    Status = ExamAttemptStatus.Doing, ExpiresAt = DateTime.Now.AddMinutes(10) };
                db.ExamAttempts.Add(attempt);
                await db.SaveChangesAsync();
                db.ExamAttemptAnswers.Add(ExamWorkflowService.NewPinnedAnswer(attempt.Id, eq, DateTime.Now));
                db.ExamPracticeArtifacts.Add(new ExamPracticeArtifact { AttemptId = attempt.Id, QuestionId = question.Id,
                    SchoolId = user.SchoolId.Value, StudentId = user.Id, AppType = WorkspaceAppType.DrawIO,
                    StorageVersion = PracticeStorageVersions.V2, DrawingFileId = "old-exam" });
                await db.SaveChangesAsync();
                practiceId = practice.Id; attemptId = attempt.Id; questionId = question.Id;
            }

            var drive = new QueueDrive { FailAfterDrawingStore = true };
            var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 9 };
            var request = Guid.NewGuid();
            Func<ItExamDbContext> open = () => OpenContext(cs);
            var folderStore = new DrawingFolderStore();
            var folders = new PracticeFolderResolver(folderStore, drive);
            drive.OnDrawingStore = async () =>
            {
                // If the old upload transaction still locks the practice, this independent write
                // cannot complete within the timeout. This is real SQL, with entirely fake Drive.
                await Task.Delay(5000);
                using (var db = OpenContext(cs))
                using (var tx = db.Database.BeginTransaction())
                {
                    db.Database.CommandTimeout = 3;
                    await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, practiceId);
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.StudentPractices SET PracticeTitle=PracticeTitle WHERE Id=@p0", practiceId);
                    tx.Commit();
                }
            };
            using (var db = OpenContext(cs))
            {
                var posted = await new PracticeWorkspaceService(db, drive, folderStore: folderStore).UploadDrawingAsync(practiceId, png, student, request);
                Assert.That(posted.IsSuccess, Is.False, "Lost Drive response cannot ACK before durable pointer commit.");
                TestContext.Progress.WriteLine("Drawing initial: " + await DrawingDiagnosticAsync(db, request) + " fakeCalls=" + drive.DrawingStoreCalls);
                if (drive.DrawingStoreCalls == 0)
                {
                    // Diagnostic only; use the exact same factory in the already guarded private
                    // LocalDB fixture. No new database destination or permission is introduced.
                    try
                    {
                        var fixtureFactory = PracticeDrawingUploadOutbox.OpenLike(db);
                        using (var claimDb = fixtureFactory())
                        {
                            var expected = new SqlConnectionStringBuilder(cs);
                            var actual = new SqlConnectionStringBuilder(claimDb.Database.Connection.ConnectionString);
                            Assert.That(actual.DataSource, Is.EqualTo(expected.DataSource).IgnoreCase);
                            Assert.That(actual.InitialCatalog, Is.EqualTo(expected.InitialCatalog));
                            Assert.That(await claimDb.Database.SqlQuery<string>("SELECT DB_NAME()").SingleAsync(), Is.EqualTo(expected.InitialCatalog));
                            Assert.That(await claimDb.Database.SqlQuery<int>(
                                "SELECT COUNT(*) FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0 AND TerminalState=0 AND AvailableAtUtc<=SYSUTCDATETIME() AND LeaseToken IS NULL",
                                request).SingleAsync(), Is.EqualTo(1));
                            TestContext.Progress.WriteLine("Drawing claim factory confirmed exact isolated DB and one due eligible intent.");
                        }
                        await PracticeDrawingUploadOutbox.ProcessNextAsync(fixtureFactory,
                            drive, drive, folders, request, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail("Direct claim failed: " + PracticeDrawingUploadOutbox.SafeFailureCategory("claim", ex));
                    }
                    Assert.Fail("The endpoint did not attempt the eligible claim.");
                }
                Assert.That(drive.DrawingStoreCalls, Is.EqualTo(1), "Synthetic remote effect should occur before the lost response.");
                Assert.That(drive.DrawingFiles.Count, Is.EqualTo(1), "The fake remote effect really committed.");
            }
            using (var db = OpenContext(cs))
            {
                Assert.That(db.StudentPractices.Single(p => p.Id == practiceId).DrawingFileId, Is.EqualTo("old-practice"));
                Assert.That(await db.Database.SqlQuery<long>(
                    "SELECT CONVERT(bigint,DATALENGTH(Payload)) FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", request).SingleAsync(),
                    Is.EqualTo(png.LongLength));
                var blocked = await new PracticeWorkspaceService(db, drive, folderStore: folderStore).UploadDrawingAsync(practiceId, png, student, Guid.NewGuid());
                Assert.That(blocked.IsSuccess, Is.False, "One active durable upload per student.");
                var rollback = new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient") });
                var rejectedRollback = Assert.Catch<Exception>(() => rollback.Update("202612261515000_AddSubmittedViewerVerification"));
                Assert.That(rejectedRollback.ToString(), Does.Contain("Drain drawing upload intents"), "No destructive rollback with pending bytes.");
                // EF may already have removed the independent, empty migration46 before
                // refusing migration45. Restore the full current schema for later queue tests.
                rollback.Update();
                Assert.That(await db.Database.SqlQuery<int>("SELECT CONVERT(int,DATALENGTH(Payload)) FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", request).SingleAsync(),
                    Is.EqualTo(png.Length));
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeDrawingUploadIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE RequestId=@p0", request);
                int attemptsBeforeCancel = await db.Database.SqlQuery<int>(
                    "SELECT Attempts FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", request).SingleAsync();
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    Assert.CatchAsync<OperationCanceledException>(async () =>
                        await PracticeDrawingUploadOutbox.ProcessNextAsync(open, drive, drive, folders, request, cancelled.Token));
                }
                Assert.That(await db.Database.SqlQuery<int>(
                    "SELECT Attempts FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", request).SingleAsync(),
                    Is.EqualTo(attemptsBeforeCancel), "Cancellation before claim must preserve pending payload/lease.");
            }
            // Force a SERIALIZABLE pooled session in the same strict local fixture. The original
            // inline claim hit SQL error 650 after enqueue; an explicit READ COMMITTED claim
            // transaction must be independent of caller/previous connection isolation.
            using (var seedSession = OpenContext(cs))
            {
                seedSession.Database.Connection.Open();
                await seedSession.Database.ExecuteSqlCommandAsync(TransactionalBehavior.DoNotEnsureTransaction,
                    "SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;");
            }
            using (var db = OpenContext(cs))
            {
                var applied = await new PracticeWorkspaceService(db, drive, folderStore: folderStore).UploadDrawingAsync(practiceId, png, student, request);
                TestContext.Progress.WriteLine("Drawing practice retry: " + await DrawingDiagnosticAsync(db, request) + " fakeCalls=" + drive.DrawingStoreCalls);
                Assert.That(applied.IsSuccess, Is.True, "Practice retry: " + applied.Message);
            }
            Assert.That(drive.DrawingFiles.Count, Is.EqualTo(1), "Retry must reuse the preallocated ID.");
            using (var db = OpenContext(cs))
            {
                var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                Assert.That(practice.DrawingFileId, Is.EqualTo(drive.DrawingFiles.Keys.Single()));
                Assert.That(await db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN Payload IS NULL AND TerminalState=1 THEN 1 ELSE 0 END FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0",
                    request).SingleAsync(), Is.EqualTo(1));
                var utcReceipt = await db.Database.SqlQuery<DateTime>(@"SELECT AppliedAtUtc FROM dbo.PracticeDrawingUploadIntents
WHERE RequestId=@p0", request).SingleAsync();
                Assert.That(DateTime.SpecifyKind(utcReceipt, DateTimeKind.Utc), Is.InRange(DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddSeconds(2)));
                int calls = drive.DrawingStoreCalls;
                Assert.That((await new PracticeWorkspaceService(db, drive, folderStore: folderStore).UploadDrawingAsync(practiceId, png, student, request)).IsSuccess, Is.True);
                Assert.That(drive.DrawingStoreCalls, Is.EqualTo(calls), "Duplicate HTTP retry reads durable ACK, no remote mutation.");
                Assert.That(await db.Database.SqlQuery<DateTime>("SELECT AppliedAtUtc FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0",
                    request).SingleAsync(), Is.EqualTo(utcReceipt), "Retry must not replace the original UTC ACK instant.");
            }
            await PracticeDrawingUploadOutbox.ProcessNextAsync(open, drive, drive, folders, request, CancellationToken.None);
            Assert.That(drive.DrawingDeleted, Is.Empty, "Legacy prior image lacks an exact scoped request marker; retain it.");
            string firstApplied = drive.DrawingFiles.Keys.Single();
            Guid replacementRequest = Guid.NewGuid();
            drive.OnDrawingStore = null;
            var replacementPng = png.Concat(new byte[] { 1 }).ToArray();
            using (var db = OpenContext(cs))
                Assert.That((await new PracticeWorkspaceService(db, drive, folderStore: folderStore)
                    .UploadDrawingAsync(practiceId, replacementPng, student, replacementRequest)).IsSuccess, Is.True);
            await PracticeDrawingUploadOutbox.ProcessNextAsync(open, drive, drive, folders, replacementRequest, CancellationToken.None);
            Assert.That(drive.DrawingDeleted, Is.EquivalentTo(new[] { firstApplied }),
                "Only prior exact scoped applied-stage marker may be cleaned.");
            Assert.That(drive.DrawingFiles.Count, Is.EqualTo(1));

            // Successful exam upload first: independent row lock during slow fake storage, exact SQL ACK.
            var acceptedExamRequest = Guid.NewGuid();
            drive.OnDrawingStore = async () =>
            {
                await Task.Delay(500);
                using (var db = OpenContext(cs))
                using (var tx = db.Database.BeginTransaction())
                {
                    db.Database.CommandTimeout = 3;
                    await ExamPracticeCaptureOutbox.LockAttemptAsync(db, attemptId, CancellationToken.None);
                    await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.ExamAttempts SET TotalScore=TotalScore WHERE Id=@p0", attemptId);
                    tx.Commit();
                }
            };
            using (var db = OpenContext(cs))
            {
                var service = new ExamPracticeService(db, new DrawingAuth(student), drive, folderStore: folderStore, storageVersion: () => PracticeStorageVersions.V2);
                var result = await service.UploadDrawingAsync(attemptId, questionId, png, acceptedExamRequest);
                TestContext.Progress.WriteLine("Drawing exam initial: " + await DrawingDiagnosticAsync(db, acceptedExamRequest) + " fakeCalls=" + drive.DrawingStoreCalls);
                Assert.That(result.IsSuccess, Is.True, "Exam initial: " + result.Message);
            }
            string acceptedStage;
            using (var db = OpenContext(cs))
            {
                var artifact = db.ExamPracticeArtifacts.Single(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                acceptedStage = artifact.DrawingFileId;
                Assert.That(acceptedStage, Is.Not.EqualTo("old-exam"));
                var acknowledgedAnswer = db.ExamAttemptAnswers.Single(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                Assert.That(acknowledgedAnswer.AnswerRevision, Is.EqualTo(1L));
                var utcReceipt = await db.Database.SqlQuery<DateTime>("SELECT AppliedAtUtc FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0",
                    acceptedExamRequest).SingleAsync();
                var legacyLocal = DateTime.SpecifyKind(utcReceipt, DateTimeKind.Utc).ToLocalTime();
                // Existing SQL datetime values round to ~3.33 ms. The unchanged legacy basis
                // must derive from the same sampled instant, never an independently sampled now.
                Assert.That(Math.Abs((artifact.CapturedAt.Value - legacyLocal).TotalMilliseconds), Is.LessThan(4));
                Assert.That(Math.Abs((artifact.UpdatedAt - legacyLocal).TotalMilliseconds), Is.LessThan(4));
                Assert.That(Math.Abs((acknowledgedAnswer.UpdatedAt - legacyLocal).TotalMilliseconds), Is.LessThan(4));
                var service = new ExamPracticeService(db, new DrawingAuth(student), drive, folderStore: folderStore, storageVersion: () => PracticeStorageVersions.V2);
                var replay = await service.UploadDrawingAsync(attemptId, questionId, png, acceptedExamRequest);
                Assert.That(replay.IsSuccess, Is.True);
                Assert.That(replay.Data.UploadedAt, Is.EqualTo(legacyLocal), "Legacy DTO derives from persisted UTC receipt.");
                Assert.That(await db.Database.SqlQuery<DateTime>("SELECT AppliedAtUtc FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0",
                    acceptedExamRequest).SingleAsync(), Is.EqualTo(utcReceipt));
            }
            await PracticeDrawingUploadOutbox.ProcessNextAsync(open, drive, drive, folders, acceptedExamRequest, CancellationToken.None);
            Assert.That(drive.DrawingDeleted, Does.Not.Contain("old-exam"), "Unverified legacy prior image is retained.");

            // Exam upload races submission/closure in another transaction while fake Drive is slow.
            // Reject the staged new bytes, and leave acknowledged old drawing and answer revision.
            var examRequest = Guid.NewGuid();
            drive.OnDrawingStore = async () =>
            {
                await Task.Delay(100);
                using (var db = OpenContext(cs))
                using (var tx = db.Database.BeginTransaction())
                {
                    db.Database.CommandTimeout = 3;
                    await ExamPracticeCaptureOutbox.LockAttemptAsync(db, attemptId, CancellationToken.None);
                    var attempt = await db.ExamAttempts.FindAsync(attemptId);
                    attempt.Status = ExamAttemptStatus.Submitted;
                    attempt.SubmitTime = DateTime.Now;
                    await db.SaveChangesAsync();
                    tx.Commit();
                }
            };
            using (var db = OpenContext(cs))
            {
                var service = new ExamPracticeService(db, new DrawingAuth(student), drive, folderStore: folderStore, storageVersion: () => PracticeStorageVersions.V2);
                var result = await service.UploadDrawingAsync(attemptId, questionId, png, examRequest);
                Assert.That(result.IsSuccess, Is.False);
            }
            string rejectedStage;
            using (var db = OpenContext(cs))
            {
                var artifact = db.ExamPracticeArtifacts.Single(a => a.AttemptId == attemptId && a.QuestionId == questionId);
                Assert.That(artifact.DrawingFileId, Is.EqualTo(acceptedStage));
                Assert.That(db.ExamAttemptAnswers.Single(a => a.AttemptId == attemptId && a.QuestionId == questionId).AnswerRevision, Is.EqualTo(1L));
                rejectedStage = await db.Database.SqlQuery<string>("SELECT StageFileId FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", examRequest).SingleAsync();
                Assert.That(await db.Database.SqlQuery<int>(
                    "SELECT CASE WHEN Payload IS NULL AND TerminalState=2 THEN 1 ELSE 0 END FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0",
                    examRequest).SingleAsync(), Is.EqualTo(1));
            }
            using (var db = OpenContext(cs))
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeDrawingUploadIntents SET AvailableAtUtc=SYSUTCDATETIME() WHERE RequestId=@p0", examRequest);
            await PracticeDrawingUploadOutbox.ProcessNextAsync(open, drive, drive, folders, examRequest, CancellationToken.None);
            Assert.That(drive.DrawingDeleted, Does.Contain(rejectedStage).And.Not.Contain(acceptedStage));
            // Synthetic fixture cleanup leaves other queue tests unaffected.
            using (var db = OpenContext(cs))
            {
                await db.Database.ExecuteSqlCommandAsync("UPDATE dbo.PracticeDrawingUploadIntents SET CompletedAtUtc=DATEADD(day,-8,SYSUTCDATETIME()) WHERE RequestId=@p0", request);
                await PracticeDrawingUploadOutbox.CollectExpiredMetadataAsync(open, CancellationToken.None);
                Assert.That(await db.Database.SqlQuery<int>("SELECT COUNT(*) FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", request).SingleAsync(), Is.Zero);
                await db.Database.ExecuteSqlCommandAsync("DELETE dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0 OR RequestId=@p1 OR RequestId=@p2",
                    acceptedExamRequest, examRequest, replacementRequest);
                var p = db.StudentPractices.Find(practiceId);
                db.StudentPractices.Remove(p);
                await db.SaveChangesAsync();
            }
        }

        private static Task<string> DrawingDiagnosticAsync(ItExamDbContext db, Guid id) =>
            db.Database.SqlQuery<string>(@"
SELECT 'state='+CONVERT(varchar(10),TerminalState)+
 ' attempts='+CONVERT(varchar(10),Attempts)+
 ' stage='+CASE WHEN StageFileId IS NULL THEN 'none' ELSE 'allocated' END+
 ' lease='+CASE WHEN LeaseToken IS NULL THEN 'none' ELSE 'claimed' END+
 ' due='+CASE WHEN AvailableAtUtc<=SYSUTCDATETIME() THEN 'yes' ELSE 'no' END+
 ' category='+COALESCE(ErrorCode,'none')
FROM dbo.PracticeDrawingUploadIntents WHERE RequestId=@p0", id).SingleAsync();

        private sealed class DrawingFolderStore : IPracticeFolderStore
        {
            public Task<string> FindAsync(string key) => Task.FromResult("folder");
            public Task<bool> TryAddAsync(string key, string folderId) => throw new AssertionException("Fixture folder already exists.");
        }

        private sealed class DrawingAuth : IAuthVerificationService
        {
            private readonly UserSessionModel _student;
            internal DrawingAuth(UserSessionModel student) { _student = student; }
            public Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = true, bool requireCompletedProfile = true) =>
                Task.FromResult(model_Result<UserSessionModel>.Success(_student));
        }

        private static ItExamDbContext OpenContext(string connectionString)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = connectionString;
            return db;
        }

        private static string Decompress(string target)
        {
            using (var input = new GZipStream(new MemoryStream(Convert.FromBase64String(target)), CompressionMode.Decompress))
            using (var reader = new StreamReader(input))
            {
                return reader.ReadToEnd();
            }
        }

        private sealed class QueueDrive : IPracticeFileStorage, IPracticeDrawingStagingStorage, IPracticeWriterRecoveryStorage
        {
            public bool FailAfterCreate { get; set; }
            public Func<Task> OnCreate { get; set; }
            public int CreateCalls { get; private set; }
            public readonly Dictionary<string, string> Files = new Dictionary<string, string>();
            public readonly List<string> Templates = new List<string>();
            public readonly List<string> Locks = new List<string>();
            public readonly List<string> Published = new List<string>();
            public readonly HashSet<string> WriterFiles = new HashSet<string>();
            public readonly List<(string File, bool PreserveReader)> RecoveryCalls = new List<(string,bool)>();
            public Task<string> ResolveWriterIntentFileAsync(string requestKey, string knownFileId, WorkspaceAppType appType, CancellationToken token)
            {
                if (requestKey != null)
                {
                    if (!Files.TryGetValue(requestKey, out var found)) return Task.FromResult<string>(null);
                    Assert.That(knownFileId == null || knownFileId == found, Is.True);
                    return Task.FromResult(found);
                }
                return Task.FromResult(knownFileId);
            }
            public Func<Task> OnContainment { get; set; }
            public async Task<bool> ContainWriterIntentAsync(string requestKey, string fileId, WorkspaceAppType appType,
                string permissionId, string studentEmailHash, bool preserveSubmittedReader, CancellationToken token)
            {
                RecoveryCalls.Add((fileId, preserveSubmittedReader));
                bool removed=WriterFiles.Remove(fileId);
                if(OnContainment!=null) await OnContainment();
                return removed;
            }
            public Func<Task> OnLock { get; set; }
            public Func<Task> OnOpen { get; set; }
            public Func<Task> OnDrawingStore { get; set; }
            public bool FailAfterDrawingStore { get; set; }
            public int DrawingStoreCalls { get; private set; }
            public readonly Dictionary<string, (Guid RequestId, string Hash)> DrawingFiles = new Dictionary<string, (Guid,string)>();
            public readonly List<string> DrawingDeleted = new List<string>();
            public Task<string> AllocateDrawingImageIdAsync(CancellationToken token) =>
                Task.FromResult("synthetic-" + Guid.NewGuid().ToString("N"));
            public Task<string> GetVerifiedDrawingParentAsync(string fileId, Guid requestId, string sha256, CancellationToken token)
            {
                Assert.That(DrawingFiles[fileId].RequestId, Is.EqualTo(requestId));
                Assert.That(DrawingFiles[fileId].Hash, Is.EqualTo(sha256));
                return Task.FromResult("folder");
            }
            public async Task StoreDrawingImageOnceAsync(string id, Guid request, string folder, string name, string hash,
                byte[] content, CancellationToken token)
            {
                DrawingStoreCalls++;
                if (OnDrawingStore != null) await OnDrawingStore();
                Assert.That(PracticeDrawingUploadOutbox.Digest(content), Is.EqualTo(hash));
                if (DrawingFiles.TryGetValue(id, out var old))
                {
                    Assert.That(old.RequestId, Is.EqualTo(request));
                    Assert.That(old.Hash, Is.EqualTo(hash));
                }
                else DrawingFiles.Add(id, (request, hash));
                if (FailAfterDrawingStore)
                {
                    FailAfterDrawingStore = false;
                    throw new IOException("synthetic lost upload reply");
                }
            }
            public Task DeleteStagedDrawingAsync(string id, Guid request, string hash, CancellationToken token)
            {
                Assert.That(DrawingFiles[id].RequestId, Is.EqualTo(request));
                Assert.That(DrawingFiles[id].Hash, Is.EqualTo(hash));
                DrawingFiles.Remove(id); DrawingDeleted.Add(id); return Task.CompletedTask;
            }
            public int OpenCalls { get; private set; }

            public async Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceAsync(string requestKey,
                string templateFileId, string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null)
            {
                await Task.Delay(200);
                CreateCalls++;
                Templates.Add(templateFileId);
                if (!Files.TryGetValue(requestKey, out string fileId))
                {
                    fileId = "file-" + (Files.Count + 1);
                    Files.Add(requestKey, fileId);
                }
                WriterFiles.Add(fileId);
                if (OnCreate != null) await OnCreate();
                if (FailAfterCreate)
                {
                    FailAfterCreate = false;
                    throw new DriveBusyException(new GoogleApiException("drive", "rate") { HttpStatusCode = (HttpStatusCode)429 });
                }
                var file = new CloudFileMetadata
                {
                    CloudFileId = fileId,
                    EmbedEditUrl = "https://docs.google.com/edit/" + fileId,
                    EmbedPreviewUrl = "https://docs.google.com/preview/" + fileId
                };
                return (file, "u:link:perm-" + fileId);
            }

            public Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable, string studentEmail = null)
            {
                Assert.That(editable, Is.False);
                Locks.Add(cloudFileId);
                WriterFiles.Remove(cloudFileId);
                return OnLock?.Invoke() ?? Task.CompletedTask;
            }

            public Func<Task> OnPublication { get; set; }
            public async Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType, bool allowPrivateDrawing = false)
            {
                Published.Add(fileId);
                WriterFiles.Remove(fileId);
                if (OnPublication != null) await OnPublication();
            }

            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
                CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new AssertionException("Legacy create must not be used.");
            public async Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail)
            {
                OpenCalls++;
                WriterFiles.Add(cloudFileId);
                if (OnOpen != null)
                    await OnOpen();
                return permissionId;
            }
            public Task<string> CreatePracticeFolderAsync(string parentFolderId, string name) => throw new NotSupportedException();
            public Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content) => throw new NotSupportedException();
            public Task<byte[]> DownloadPrivateImageAsync(string fileId) => throw new NotSupportedException();
            public Task DeletePrivateItemAsync(string fileId) { DrawingDeleted.Add(fileId); return Task.CompletedTask; }
            public Task<string> GetPrivateItemParentAsync(string fileId) => Task.FromResult("folder");
            public Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId, string teacherEmail,
                DateTime? cutoffLocal = null, DateTime? expiresAtUtc = null) => throw new NotSupportedException();
            public Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId) => throw new NotSupportedException();
            public Task<Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage) => throw new NotSupportedException();
            public Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, DateTime cutoffLocal) => throw new NotSupportedException();
        }
    }
}
