using System;
using System.Collections.Generic;
using System.Data.Entity;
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
            }
            finally
            {
                PracticeDriveQueue.OpenDb = previousOpen;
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

        private sealed class QueueDrive : IPracticeFileStorage
        {
            public bool FailAfterCreate { get; set; }
            public int CreateCalls { get; private set; }
            public readonly Dictionary<string, string> Files = new Dictionary<string, string>();
            public readonly List<string> Templates = new List<string>();
            public readonly List<string> Locks = new List<string>();
            public readonly List<string> Published = new List<string>();
            public Func<Task> OnLock { get; set; }
            public Func<Task> OnOpen { get; set; }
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
                return OnLock?.Invoke() ?? Task.CompletedTask;
            }

            public Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType, bool allowPrivateDrawing = false)
            {
                Published.Add(fileId);
                return Task.CompletedTask;
            }

            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
                CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new AssertionException("Legacy create must not be used.");
            public async Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail)
            {
                OpenCalls++;
                if (OnOpen != null)
                    await OnOpen();
                return permissionId;
            }
            public Task<string> CreatePracticeFolderAsync(string parentFolderId, string name) => throw new NotSupportedException();
            public Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content) => throw new NotSupportedException();
            public Task<byte[]> DownloadPrivateImageAsync(string fileId) => throw new NotSupportedException();
            public Task DeletePrivateItemAsync(string fileId) => throw new NotSupportedException();
            public Task<string> GetPrivateItemParentAsync(string fileId) => throw new NotSupportedException();
            public Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId, string teacherEmail,
                DateTime? cutoffLocal = null, DateTime? expiresAtUtc = null) => throw new NotSupportedException();
            public Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId) => throw new NotSupportedException();
            public Task<Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage) => throw new NotSupportedException();
            public Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, DateTime cutoffLocal) => throw new NotSupportedException();
        }
    }
}
