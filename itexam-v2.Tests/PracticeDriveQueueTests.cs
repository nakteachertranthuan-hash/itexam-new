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
using itexam_v2.Data;
using itexam_v2.Migrations;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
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
        public void PreparingViewShowsTheRequestedTextAndKeepsUtf8Bom()
        {
            string path = Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "Views", "Practice", "WorkspacePreparing.cshtml");
            byte[] bytes = File.ReadAllBytes(path);
            Assert.That(bytes.Take(3), Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
            Assert.That(Encoding.UTF8.GetString(bytes), Does.Contain("Đang chuẩn bị tệp…"));
            Assert.That(PracticeDriveQueue.PreparingMessage, Is.EqualTo("Đang chuẩn bị tệp…"));
        }

        [Test]
        public async Task QueueCreatesOneFileAcrossRetriesAndLocksExpiredPracticesOutsideTransactions()
        {
            var configured = Environment.GetEnvironmentVariable("ITEXAM_DRIVE_QUEUE_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured))
                Assert.Ignore("Set ITEXAM_DRIVE_QUEUE_TEST_SQL for a fresh local SQL Server database.");

            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Does.StartWith("127.0.0.1,"));
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_DriveQueue_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            string connectionString = sql.ConnectionString;
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(connectionString, "System.Data.SqlClient") }).Update();

            var previousOpen = PracticeDriveQueue.OpenDb;
            PracticeDriveQueue.OpenDb = () => OpenContext(connectionString);
            try
            {
                int practiceId;
                using (var db = OpenContext(connectionString))
                {
                    var student = db.Users.Single(u => u.Username == "hs_khoi6");
                    var topic = db.PracticeTopics.First(t => t.AppType != WorkspaceAppType.DrawIO);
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
                    Assert.That(job.ReservedFileId, Is.EqualTo("reserved-1"));
                    Assert.That(job.LeaseToken, Is.Null);
                    Assert.That(job.LastError, Does.Contain(DriveBusyException.UserMessage));
                    Assert.That(db.StudentPractices.Single(p => p.Id == practiceId).IsPreparingFile, Is.True);
                    Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.False, "Retry waits for its backoff.");
                    job.AvailableAtUtc = DateTime.UtcNow.AddSeconds(-1);
                    await db.SaveChangesAsync();
                }

                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.ReserveCalls, Is.EqualTo(1));
                Assert.That(drive.Files, Is.EquivalentTo(new[] { "reserved-1" }), "The retry reuses the reserved Drive id.");
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(practice.CloudFileId, Is.EqualTo("reserved-1"));
                    Assert.That(practice.PermissionId, Is.EqualTo("u:link:perm-reserved-1"));
                    Assert.That(practice.FileUrl, Is.EqualTo("https://docs.google.com/edit/reserved-1"));
                    Assert.That(db.PracticeDriveJobs.Any(j => j.TargetId == practiceId), Is.False);
                    practice.EditExpiresAt = DateTime.Now.AddMinutes(-1);
                    await db.SaveChangesAsync();
                }

                Assert.That(await PracticeDriveQueue.ExpirePracticeAsync(practiceId), Is.True);
                Assert.That(drive.Locks, Is.Empty, "Expiry only enqueues the Drive lock.");
                Assert.That(await PracticeDriveQueue.ProcessNextAsync(drive, null, stopping), Is.True);
                Assert.That(drive.Locks, Is.EquivalentTo(new[] { "reserved-1" }));
                using (var db = OpenContext(connectionString))
                {
                    var practice = db.StudentPractices.Single(p => p.Id == practiceId);
                    Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
                    Assert.That(practice.Status, Is.EqualTo(PracticeStatus.Submitted));
                    Assert.That(db.PracticeDriveJobs.Any(), Is.False);
                }
            }
            finally
            {
                PracticeDriveQueue.OpenDb = previousOpen;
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
            public int ReserveCalls { get; private set; }
            public int CreateCalls { get; private set; }
            public readonly HashSet<string> Files = new HashSet<string>();
            public readonly List<string> Locks = new List<string>();

            public async Task<string> ReservePracticeFileIdAsync()
            {
                await Task.Delay(200);
                return "reserved-" + ++ReserveCalls;
            }

            public Task<(CloudFileMetadata File, string PermissionId)> CreateReservedPracticeFileAsync(string fileId, string templateFileId,
                string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null)
            {
                CreateCalls++;
                Files.Add(fileId);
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
                return Task.FromResult((file, "u:link:perm-" + fileId));
            }

            public Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable, string studentEmail = null)
            {
                Assert.That(editable, Is.False);
                Locks.Add(cloudFileId);
                return Task.CompletedTask;
            }

            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
                CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new AssertionException("Legacy create must not be used.");
            public Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail) => throw new NotSupportedException();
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
