using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Requests;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeStorageV2Tests
    {
        [TestCase(null, 1)]
        [TestCase("", 1)]
        [TestCase("1", 1)]
        [TestCase("3", 1)]
        [TestCase("v2", 1)]
        [TestCase("2", 2)]
        [TestCase(" 2 ", 2)]
        public void StorageVersion_DefaultsToV1UnlessExactlyTwo(string raw, int expected)
        {
            Assert.That(PracticeStorageSettings.Parse(raw), Is.EqualTo(expected));
        }

        [Test]
        public void NewRecords_DefaultToV1()
        {
            Assert.That(new StudentPractice().StorageVersion, Is.EqualTo(PracticeStorageVersions.V1));
            Assert.That(new ExamPracticeArtifact().StorageVersion, Is.EqualTo(PracticeStorageVersions.V1));
        }

        [Test]
        public void NewDrawingPractice_PinsRequestedVersion()
        {
            var topic = new PracticeTopic { Id = 5, Title = "Sơ đồ", Grade = GradeLevel.Grade10, AppType = WorkspaceAppType.DrawIO };
            var student = new UserSessionModel { UserId = 9, ClassId = 3 };

            Assert.That(PracticeWorkspaceService.NewDrawingPractice(topic, student, "t", 45).StorageVersion, Is.EqualTo(1));
            var v2 = PracticeWorkspaceService.NewDrawingPractice(topic, student, "t", 45, PracticeStorageVersions.V2);
            Assert.That(v2.StorageVersion, Is.EqualTo(2));
            Assert.That(v2.DrawingFileId, Is.Null);
            Assert.That(v2.CloudFileId, Is.Empty);
        }

        [Test]
        public void PracticePath_IsSchoolCodeThenTitleThenClass_KeyedByIds()
        {
            var path = PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Vẽ sơ đồ tư duy", 15, "10A1", GradeLevel.Grade10);

            Assert.That(path.Select(p => p.Name), Is.EqualTo(new[] { "THPT-A", "2026-2027", "Vẽ sơ đồ tư duy", "10A1" }));
            Assert.That(path.Select(p => p.Key), Is.EqualTo(new[] { "s7", "s7/y2026-2027", "s7/y2026-2027/p42", "s7/y2026-2027/p42/c15" }));
        }

        [Test]
        public void ExamPath_UsesExamKeySeparateFromPracticeKey()
        {
            var exam = PracticeFolderPaths.ForExam(7, "THPT-A", "2026-2027", 42, "Kiểm tra giữa kỳ", 15, "10A1", GradeLevel.Grade10);
            var practice = PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Kiểm tra giữa kỳ", 15, "10A1", GradeLevel.Grade10);

            Assert.That(exam.Select(p => p.Key), Is.EqualTo(new[] { "s7", "s7/y2026-2027", "s7/y2026-2027/e42", "s7/y2026-2027/e42/c15" }));
            Assert.That(exam[2].Key, Is.Not.EqualTo(practice[2].Key));
        }

        [Test]
        public void FolderKeys_IgnoreNames_SoRenamesAndDuplicateTitlesDoNotMix()
        {
            var before = PracticeFolderPaths.ForPractice(7, "OLD", "2026-2027", 42, "Bài cũ", 15, "10A1", GradeLevel.Grade10);
            var renamed = PracticeFolderPaths.ForPractice(7, "NEW", "2026-2027", 42, "Bài mới", 15, "10A2", GradeLevel.Grade10);
            var sameTitleOtherTopic = PracticeFolderPaths.ForPractice(7, "OLD", "2026-2027", 43, "Bài cũ", 15, "10A1", GradeLevel.Grade10);
            var otherSchool = PracticeFolderPaths.ForPractice(8, "OLD", "2026-2027", 42, "Bài cũ", 15, "10A1", GradeLevel.Grade10);

            Assert.That(renamed.Select(p => p.Key), Is.EqualTo(before.Select(p => p.Key)));
            Assert.That(sameTitleOtherTopic[2].Key, Is.Not.EqualTo(before[2].Key));
            Assert.That(otherSchool[0].Key, Is.Not.EqualTo(before[0].Key));
            Assert.That(otherSchool[3].Key, Is.Not.EqualTo(before[3].Key));
        }

        [Test]
        public void FolderPath_FallsBackWhenNamesAreMissing()
        {
            var path = PracticeFolderPaths.ForPractice(7, "  ", "2026-2027", 42, null, null, "", GradeLevel.Grade11);

            Assert.That(path.Select(p => p.Name), Is.EqualTo(new[] { "Truong-7", "2026-2027", "p42", "K11" }));
            Assert.That(path[3].Key, Is.EqualTo("s7/y2026-2027/p42/g11"));
            Assert.That(PracticeFolderPaths.Clean(new string('a', 300), "x").Length, Is.EqualTo(120));
            Assert.That(PracticeFolderPaths.Clean(" Lớp\t10A1\n ", "x"), Is.EqualTo("Lớp 10A1"));
        }

        [Test]
        public async Task Resolver_CreatesMissingLevelsUnderTheirParents()
        {
            var storage = new FakeDrive();
            var store = new FakeFolderStore();
            var resolver = new PracticeFolderResolver(store, storage);

            string leaf = await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10));

            Assert.That(storage.Folders.Select(f => f.Parent + ">" + f.Name),
                Is.EqualTo(new[] { "(root)>THPT-A", "folder-1>2026-2027", "folder-2>Bài 1", "folder-3>10A1" }));
            Assert.That(leaf, Is.EqualTo("folder-4"));
            Assert.That(store.Rows["s7/y2026-2027/p42/c15"], Is.EqualTo("folder-4"));
        }

        [Test]
        public async Task Resolver_ReusesExistingFolders_AndOnlyCreatesTheNewClass()
        {
            var storage = new FakeDrive();
            var store = new FakeFolderStore();
            var resolver = new PracticeFolderResolver(store, storage);
            await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10));

            string again = await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1 (đổi tên)", 15, "10A1", GradeLevel.Grade10));
            string otherClass = await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 16, "10A2", GradeLevel.Grade10));

            Assert.That(again, Is.EqualTo("folder-4"));
            Assert.That(storage.Folders.Count, Is.EqualTo(5));
            Assert.That(storage.Folders.Last().Parent, Is.EqualTo("folder-3"));
            Assert.That(otherClass, Is.EqualTo("folder-5"));
        }

        [Test]
        public async Task Resolver_LosingAConcurrentInsert_DeletesItsFolderAndUsesTheWinner()
        {
            var storage = new FakeDrive();
            var store = new FakeFolderStore();
            store.OnTryAdd = key =>
            {
                if (key == "s7") store.Rows["s7"] = "winner-school";
            };
            var resolver = new PracticeFolderResolver(store, storage);

            await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10));

            Assert.That(storage.Deleted, Is.EqualTo(new[] { "folder-1" }));
            Assert.That(store.Rows["s7"], Is.EqualTo("winner-school"));
            Assert.That(storage.Folders[1].Parent, Is.EqualTo("winner-school"));
        }

        [Test]
        public void Resolver_DriveFailure_RecordsNoFolder()
        {
            var storage = new FakeDrive { FailFolders = true };
            var store = new FakeFolderStore();
            var resolver = new PracticeFolderResolver(store, storage);

            Assert.ThrowsAsync<GoogleApiException>(() =>
                resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "A", "2026-2027", 42, "B", 15, "C", GradeLevel.Grade10)));
            Assert.That(store.Rows, Is.Empty);
        }

        [Test]
        public async Task Drawing_EverySaveWritesANewFileInTheFolder_LeavingTheAcceptedOneUntouched()
        {
            var storage = new FakeDrive();
            Func<Task<string>> folder = () => Task.FromResult("class-folder");

            string first = await PracticeDrawingFiles.SaveRevisionAsync(storage, null, folder, "bai.png", new byte[] { 1 });
            string second = await PracticeDrawingFiles.SaveRevisionAsync(storage, first, folder, "bai.png", new byte[] { 2 });

            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(storage.Images[first].Content, Is.EqualTo(new byte[] { 1 }));
            Assert.That(storage.Images[second].Parent, Is.EqualTo("class-folder"));
            Assert.That(storage.Images[second].Content, Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public void Drawing_FailedWrite_PropagatesSoNoSuccessIsReported()
        {
            var storage = new FakeDrive { FailImages = true };

            Assert.ThrowsAsync<GoogleApiException>(() =>
                PracticeDrawingFiles.SaveRevisionAsync(storage, null, () => Task.FromResult("f"), "bai.png", new byte[] { 1 }));
        }

        [Test]
        public async Task Drawing_DeleteQuietly_IgnoresMissingIdsAndDriveErrors()
        {
            var storage = new FakeDrive { FailDeletes = true };

            await PracticeDrawingFiles.DeleteQuietlyAsync(storage, null);
            await PracticeDrawingFiles.DeleteQuietlyAsync(storage, "png-1");

            Assert.That(storage.Deleted, Is.Empty);
        }

        [Test]
        public void Retry_ClassifiesQuotaAndServerErrorsAsTransient()
        {
            Assert.That(DriveRetry.IsTransient(Api((HttpStatusCode)429)), Is.True);
            Assert.That(DriveRetry.IsTransient(Api(HttpStatusCode.ServiceUnavailable)), Is.True);
            Assert.That(DriveRetry.IsTransient(Api(HttpStatusCode.Forbidden, "userRateLimitExceeded")), Is.True);
            Assert.That(DriveRetry.IsTransient(Api(HttpStatusCode.Forbidden, "rateLimitExceeded")), Is.True);
            Assert.That(DriveRetry.IsTransient(Api(HttpStatusCode.Forbidden, "insufficientFilePermissions")), Is.False);
            Assert.That(DriveRetry.IsTransient(Api(HttpStatusCode.NotFound)), Is.False);
            Assert.That(DriveRetry.IsTransient(new InvalidOperationException()), Is.False);
        }

        [Test]
        public async Task Retry_RetriesQuotaErrorsThenSucceeds()
        {
            var delays = new List<TimeSpan>();
            var original = DriveRetry.Delay;
            DriveRetry.Delay = d => { delays.Add(d); return Task.CompletedTask; };
            try
            {
                int calls = 0;
                string result = await DriveRetry.RunAsync(() =>
                {
                    calls++;
                    if (calls < 3) throw Api(HttpStatusCode.Forbidden, "userRateLimitExceeded");
                    return Task.FromResult("ok");
                });

                Assert.That(result, Is.EqualTo("ok"));
                Assert.That(calls, Is.EqualTo(3));
                Assert.That(delays.Count, Is.EqualTo(2));
                Assert.That(delays[1], Is.GreaterThan(delays[0]));
            }
            finally
            {
                DriveRetry.Delay = original;
            }
        }

        [Test]
        public void Retry_RespectsAttemptAndWaitBudgets_AndNeverRetriesPermanentErrors()
        {
            var original = DriveRetry.Delay;
            var waits = new List<TimeSpan>();
            DriveRetry.Delay = d => { waits.Add(d); return Task.CompletedTask; };
            try
            {
                int quotaCalls = 0;
                Assert.ThrowsAsync<GoogleApiException>(() => DriveRetry.RunAsync<string>(() =>
                {
                    quotaCalls++;
                    throw Api((HttpStatusCode)429);
                }));
                // Backoff jitter may exhaust the four-second wait budget before attempt four.
                Assert.That(quotaCalls, Is.InRange(3, DriveRetry.MaxAttempts));
                Assert.That(waits.Count, Is.EqualTo(quotaCalls - 1));
                Assert.That(waits.Sum(d => d.TotalMilliseconds), Is.LessThanOrEqualTo(4000));
                if (quotaCalls < DriveRetry.MaxAttempts)
                    Assert.That(waits.Sum(d => d.TotalMilliseconds), Is.GreaterThan(1750),
                        "Early exhaustion must be explainable by the next backoff plus jitter."); 
                waits.Clear();

                int deniedCalls = 0;
                Assert.ThrowsAsync<GoogleApiException>(() => DriveRetry.RunAsync<string>(() =>
                {
                    deniedCalls++;
                    throw Api(HttpStatusCode.Forbidden, "insufficientFilePermissions");
                }));
                Assert.That(deniedCalls, Is.EqualTo(1));
                Assert.That(waits, Is.Empty);
            }
            finally
            {
                DriveRetry.Delay = original;
            }
        }

        [Test]
        public void ExamSummary_V2DrawingOnDrive_CountsAsSubmittedWithoutSqlBytes()
        {
            var summarize = ExamWorkflowService.ArtifactSummary.Compile();
            var v2 = summarize(new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.DrawIO,
                StorageVersion = PracticeStorageVersions.V2,
                DrawingFileId = "drive-png",
                CapturedAt = DateTime.Now
            });
            var v1 = summarize(new ExamPracticeArtifact { AppType = WorkspaceAppType.DrawIO, Content = new byte[] { 1 } });
            var empty = summarize(new ExamPracticeArtifact { AppType = WorkspaceAppType.DrawIO });

            Assert.That(v2.HasContent && v2.IsVerifiedOnTime, Is.True);
            Assert.That(v1.HasContent && v1.IsVerifiedOnTime, Is.True);
            Assert.That(empty.HasContent, Is.False);
        }

        private static GoogleApiException Api(HttpStatusCode status, string reason = null)
        {
            return new GoogleApiException("drive", "synthetic")
            {
                HttpStatusCode = status,
                Error = reason == null ? null : new RequestError { Errors = new List<SingleError> { new SingleError { Reason = reason } } }
            };
        }

        [Test]
        public void SchoolYear_ComesFromTheClass_ElseFromTheRecordDate_NotToday()
        {
            Assert.That(PracticeFolderPaths.SchoolYearOf(" 2025-2026 ", new DateTime(2026, 9, 1)), Is.EqualTo("2025-2026"));
            Assert.That(PracticeFolderPaths.SchoolYearOf(null, new DateTime(2026, 7, 31)), Is.EqualTo("2025-2026"));
            Assert.That(PracticeFolderPaths.SchoolYearOf("", new DateTime(2026, 8, 1)), Is.EqualTo("2026-2027"));
        }

        [Test]
        public void SchoolYear_SeparatesFolders_BelowTheSchool()
        {
            var older = PracticeFolderPaths.ForPractice(7, "THPT-A", "2025-2026", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);
            var newer = PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);
            var noYear = PracticeFolderPaths.ForPractice(7, "THPT-A", " ", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);

            Assert.That(newer[0].Key, Is.EqualTo(older[0].Key));
            Assert.That(newer.Skip(1).Select(p => p.Key), Has.None.AnyOf(older.Skip(1).Select(p => p.Key).ToArray()));
            Assert.That(noYear[1].Name, Is.EqualTo("Chua-ro-nam-hoc"));
        }

        [Test]
        public async Task Resolver_PracticeAndExam_ShareSchoolAndYear_AndANewYearGetsItsOwnFolder()
        {
            var storage = new FakeDrive();
            var store = new FakeFolderStore();
            var resolver = new PracticeFolderResolver(store, storage);

            await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10));
            await resolver.ResolveAsync(PracticeFolderPaths.ForExam(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10));
            await resolver.ResolveAsync(PracticeFolderPaths.ForPractice(7, "THPT-A", "2027-2028", 42, "Bài 1", 30, "11A1", GradeLevel.Grade11));

            Assert.That(storage.Folders.Select(f => f.Parent + ">" + f.Name), Is.EqualTo(new[]
            {
                "(root)>THPT-A", "folder-1>2026-2027", "folder-2>Bài 1", "folder-3>10A1",
                "folder-2>Bài 1", "folder-5>10A1",
                "folder-1>2027-2028", "folder-7>Bài 1", "folder-8>11A1"
            }));
        }

        [Test]
        public async Task Drawing_ReplacementSave_StaysInTheAcceptedDrawingsFolder()
        {
            var storage = new FakeDrive();
            storage.Images["png-old"] = ("folder-before-year-level", new byte[] { 1 });
            bool resolved = false;

            string next = await PracticeDrawingFiles.SaveRevisionAsync(storage, "png-old",
                () => { resolved = true; return Task.FromResult("folder-new-year"); }, "bai.png", new byte[] { 2 });

            Assert.That(resolved, Is.False);
            Assert.That(storage.Images[next].Parent, Is.EqualTo("folder-before-year-level"));
        }

        [Test]
        public async Task Drawing_ReplacementOfADeletedDrawing_FallsBackToTheResolvedFolder()
        {
            var storage = new FakeDrive();

            string next = await PracticeDrawingFiles.SaveRevisionAsync(storage, "png-deleted-on-drive",
                () => Task.FromResult("folder-new-year"), "bai.png", new byte[] { 2 });

            Assert.That(storage.Images[next].Parent, Is.EqualTo("folder-new-year"));
        }

        [Test]
        public void SchoolYear_EquivalentSpellingsShareOneFolder()
        {
            var dash = PracticeFolderPaths.ForPractice(7, "THPT-A", "2026-2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);
            var slash = PracticeFolderPaths.ForPractice(7, "THPT-A", "2026/2027", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);
            var spaced = PracticeFolderPaths.ForPractice(7, "THPT-A", " 2026 - 2027 ", 42, "Bài 1", 15, "10A1", GradeLevel.Grade10);

            Assert.That(slash.Select(p => p.Key), Is.EqualTo(dash.Select(p => p.Key)));
            Assert.That(spaced.Select(p => p.Key), Is.EqualTo(dash.Select(p => p.Key)));
            Assert.That(slash[1].Name, Is.EqualTo("2026-2027"));
        }

        [Test]
        public async Task Drawing_FirstSave_UsesTheResolvedFolder()
        {
            var storage = new FakeDrive();

            string first = await PracticeDrawingFiles.SaveRevisionAsync(storage, null,
                () => Task.FromResult("folder-new-year"), "bai.png", new byte[] { 1 });

            Assert.That(storage.Images[first].Parent, Is.EqualTo("folder-new-year"));
        }

        [Test]
        public async Task ExamSubmission_DowngradesEveryDriveArtifactToReadOnly()
        {
            var storage = new FakeDrive();
            var artifacts = new[]
            {
                new ExamPracticeArtifact { CloudFileId = "doc", PermissionId = "doc-student" },
                new ExamPracticeArtifact { CloudFileId = "slide", PermissionId = "slide-student" }
            };

            await ExamPracticeService.LockDriveArtifactsAsync(storage, artifacts);

            Assert.That(storage.EditabilityChanges, Is.EqualTo(new[]
            {
                ("doc", "doc-student", false), ("slide", "slide-student", false)
            }));
        }

        [Test]
        public async Task Outbox_EarlyLockAndCaptureKeepTheOriginalDeadlineAndRejectLateEdit()
        {
            var deadline = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Local);
            var drive = new FakeDrive { ModifiedUtc = deadline.AddSeconds(2).ToUniversalTime() };
            var artifact = new ExamPracticeArtifact
            {
                AttemptId = 0, AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc",
                PermissionId = StudentPractice.PrivatePermissionPrefix + "student", EditUrl = "editable"
            };
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, false, false, CancellationToken.None), Is.Null);
            Assert.That(artifact.DriveLockedAt, Is.Not.Null);
            Assert.That(artifact.EditUrl, Is.Null);
            Assert.That(drive.VerificationCalls, Is.Zero);
            Assert.That(drive.SubmittedViewerCalls, Is.Zero);

            artifact.DriveVerificationCutoff = ExamPracticeCaptureOutbox.Cutoff(deadline.AddSeconds(5), deadline);
            string error = await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None);
            Assert.That(error, Is.Not.Null);
            Assert.That(artifact.DriveVerifiedAtUtc, Is.Null);
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).BlocksGrading, Is.True);
            Assert.That(drive.EditabilityChanges.Count, Is.EqualTo(1));
            Assert.That(drive.SubmittedViewerCalls, Is.Zero);

            drive.ModifiedUtc = deadline.AddSeconds(-1).ToUniversalTime();
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None), Is.Null);
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).HasVerifiedOriginal, Is.True);
            Assert.That(drive.EditabilityChanges.Count, Is.EqualTo(1));
            Assert.That(drive.SubmittedViewerCalls, Is.EqualTo(1));
            Assert.That(ExamPracticeCaptureOutbox.Cutoff(deadline.AddMinutes(-5), deadline), Is.EqualTo(deadline.AddMinutes(-5)));
        }

        [Test]
        public async Task Outbox_PublicationFailureRetainsCaptureAndRetriesWithIndependentBudget()
        {
            var cutoff = DateTime.Now;
            var drive = new FakeDrive { ModifiedUtc = cutoff.AddSeconds(-1).ToUniversalTime(), PublicationUnavailable = true };
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc", PermissionId = "u:student", EditUrl = "editable",
                DriveVerificationCutoff = cutoff
            };
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None), Is.Null);
            var captured = artifact.CapturedAt;
            var verified = artifact.DriveVerifiedAtUtc;
            var revision = artifact.DriveVerifiedRevisionId;
            Assert.That(verified, Is.Not.Null);
            Assert.That(artifact.CaptureError, Is.Null);
            Assert.That(artifact.SubmittedViewerError, Is.Not.Null);
            Assert.That(artifact.SubmittedViewerVerifiedAtUtc, Is.Null);
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).OriginalViewUrl, Is.Null);
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).BlocksGrading, Is.False);

            var job = new ExamPracticeCaptureJob { Attempts = 4 };
            var now = DateTime.UtcNow;
            for (int i = 1; i <= ExamPracticeCaptureWorker.MaxAttempts; i++)
            {
                Assert.That(ExamPracticeCaptureWorker.SchedulePublicationFailure(job, now), Is.EqualTo(i == ExamPracticeCaptureWorker.MaxAttempts));
                Assert.That(job.PublicationAttempts, Is.EqualTo(i));
                Assert.That(job.Attempts, Is.Zero);
                Assert.That(job.PublicationOnly, Is.True);
            }
            Assert.That(job.AvailableAtUtc, Is.Null);
            Assert.That(job.FailedAtUtc, Is.EqualTo(now));
            drive.PublicationUnavailable = false;
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None,
                publicationOnly: true), Is.Null);
            Assert.That(drive.VerificationCalls, Is.EqualTo(2), "Publication retry rechecks the same stored version without replacing capture evidence.");
            Assert.That(artifact.CapturedAt, Is.EqualTo(captured));
            Assert.That(artifact.DriveVerifiedAtUtc, Is.EqualTo(verified));
            Assert.That(artifact.DriveVerifiedRevisionId, Is.EqualTo(revision));
            Assert.That(artifact.SubmittedViewerVerifiedAtUtc, Is.Not.Null);
            Assert.That(artifact.SubmittedViewerError, Is.Null);
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).OriginalViewUrl, Does.Contain("/doc/view"));
        }

        [Test]
        public async Task Outbox_PublicationRetryNeverPublishesChangedVerifiedRevision()
        {
            var cutoff = DateTime.Now;
            var drive = new FakeDrive { ModifiedUtc = cutoff.AddSeconds(-2).ToUniversalTime(), PublicationUnavailable = true };
            var artifact = new ExamPracticeArtifact { AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc",
                PermissionId = "u:student", DriveVerificationCutoff = cutoff };
            await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None);
            var verified = artifact.DriveVerifiedAtUtc;
            var modified = artifact.DriveVerifiedModifiedUtc;
            drive.PublicationUnavailable = false;
            drive.ModifiedUtc = cutoff.AddSeconds(-1).ToUniversalTime(); // on time, but a different version
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false,
                CancellationToken.None, publicationOnly: true), Is.Null);
            Assert.That(drive.SubmittedViewerCalls, Is.EqualTo(1), "Do not publish a changed version.");
            Assert.That(artifact.SubmittedViewerVerifiedAtUtc, Is.Null);
            Assert.That(artifact.SubmittedViewerError, Is.Not.Null);
            Assert.That(artifact.DriveVerifiedAtUtc, Is.EqualTo(verified));
            Assert.That(artifact.DriveVerifiedModifiedUtc, Is.EqualTo(modified));
            Assert.That(artifact.CaptureError, Is.Null);
        }

        [Test]
        public void Outbox_DoesNotClaimLockedWhenDriveFailsAndRetryBackoffIsBounded()
        {
            var drive = new FakeDrive();
            drive.MissingFiles.Add("missing-doc");
            var artifact = new ExamPracticeArtifact { CloudFileId = "missing-doc", PermissionId = "student", EditUrl = "editable" };
            Assert.ThrowsAsync<GoogleApiException>(async () =>
                await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, false, false, CancellationToken.None));
            Assert.That(artifact.DriveLockedAt, Is.Null);
            Assert.That(artifact.EditUrl, Is.EqualTo("editable"));
            Assert.That(drive.VerificationCalls, Is.Zero);
            Assert.That(Enumerable.Range(1, ExamPracticeCaptureWorker.MaxAttempts - 1)
                .Select(attempt => ExamPracticeCaptureWorker.RetryDelay(attempt).TotalSeconds), Is.EqualTo(new[] { 5, 10, 20, 40 }));
        }

        [Test]
        public void Outbox_ExhaustedFailuresKeepUnconfirmedLocksDueButStopVerifiedLockCaptureRetries()
        {
            var failedAt = DateTime.UtcNow;
            var artifact = new ExamPracticeArtifact { AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc", EditUrl = "editable" };
            var job = new ExamPracticeCaptureJob();
            int limit = ExamPracticeCaptureWorker.MaxAttempts;

            Assert.That(ExamPracticeCaptureWorker.ScheduleFailure(job, artifact, limit, failedAt, "lock failed"), Is.True);
            Assert.That(job.FailedAtUtc, Is.EqualTo(failedAt));
            Assert.That(job.AvailableAtUtc, Is.EqualTo(failedAt.AddMinutes(5)));
            Assert.That(artifact.CaptureError, Is.EqualTo("lock failed"));
            Assert.That(artifact.EditUrl, Is.EqualTo("editable"));
            Assert.That(ExamWorkflowService.ArtifactSummary.Compile()(artifact).BlocksGrading, Is.True);

            Assert.That(ExamPracticeCaptureWorker.ScheduleFailure(job, artifact, limit + 1, failedAt.AddMinutes(5), "lock failed"), Is.False);
            Assert.That(job.FailedAtUtc, Is.EqualTo(failedAt));
            Assert.That(job.AvailableAtUtc, Is.EqualTo(failedAt.AddMinutes(10)));

            artifact.DriveLockedAt = DateTime.Now;
            var captureJob = new ExamPracticeCaptureJob();
            Assert.That(ExamPracticeCaptureWorker.ScheduleFailure(captureJob, artifact, limit, failedAt, "verification failed"), Is.True);
            Assert.That(artifact.CaptureError, Is.EqualTo("verification failed"));
            Assert.That(captureJob.AvailableAtUtc, Is.Null);
        }

        [Test]
        public async Task Outbox_LegacyRecheckRetainsOriginalVerificationGrace()
        {
            var submitted = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Local);
            var expires = submitted.AddMinutes(5);
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc",
                PermissionId = StudentPractice.PrivatePermissionPrefix + "student",
                DriveLockedAt = submitted.AddSeconds(2)
            };
            var drive = new FakeDrive { ModifiedUtc = submitted.AddSeconds(20).ToUniversalTime() };
            Assert.That(ExamPracticeCaptureOutbox.CaptureCutoff(artifact, submitted, expires, false), Is.EqualTo(submitted));
            artifact.DriveVerificationCutoff = ExamPracticeCaptureOutbox.CaptureCutoff(artifact, submitted, expires, true);
            Assert.That(artifact.DriveVerificationCutoff, Is.EqualTo(submitted.AddSeconds(32)));
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None), Is.Null);

            artifact.DriveVerificationCutoff = submitted;
            Assert.That(ExamPracticeCaptureOutbox.CaptureCutoff(artifact, submitted, expires, true), Is.EqualTo(submitted));
            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, false, CancellationToken.None), Is.Not.Null);
        }

        [Test]
        public async Task Outbox_RecheckKeepsHistoricalPdfAndCaptureTime()
        {
            var original = new byte[] { 1, 2, 3 };
            var captureTime = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Local);
            var drive = new FakeDrive { ModifiedUtc = captureTime.AddSeconds(-1).ToUniversalTime() };
            var artifact = new ExamPracticeArtifact
            {
                CloudFileId = "doc", DriveLockedAt = captureTime, DriveVerificationCutoff = captureTime,
                CapturedAt = captureTime, Content = original, ContentType = "application/pdf"
            };

            Assert.That(await ExamPracticeCaptureWorker.ProcessDriveAsync(drive, artifact, true, true, CancellationToken.None), Is.Null);
            Assert.That(drive.VerificationCalls, Is.EqualTo(1));
            Assert.That(drive.PdfExportCalls, Is.Zero);
            Assert.That(artifact.Content, Is.EqualTo(original));
            Assert.That(artifact.ContentType, Is.EqualTo("application/pdf"));
            Assert.That(artifact.CapturedAt, Is.EqualTo(captureTime));
        }

        [Test]
        public async Task ExamSubmission_ContinuesLockingOtherFilesWhenOneIsMissing()
        {
            var storage = new FakeDrive();
            storage.MissingFiles.Add("missing-doc");
            var artifacts = new[]
            {
                new ExamPracticeArtifact { CloudFileId = "doc", PermissionId = "doc-student" },
                new ExamPracticeArtifact { CloudFileId = "missing-doc", PermissionId = "missing-student" },
                new ExamPracticeArtifact { CloudFileId = "slide", PermissionId = "slide-student" }
            };

            await ExamPracticeService.LockDriveArtifactsAsync(storage, artifacts);

            Assert.That(storage.EditabilityChanges, Is.EqualTo(new[]
            {
                ("doc", "doc-student", false), ("missing-doc", "missing-student", false), ("slide", "slide-student", false)
            }));
        }

        [Test]
        public async Task ExamCapture_RetriesLockAndRecordsAFailureIfTheFileIsStillMissing()
        {
            var storage = new FakeDrive();
            storage.MissingFiles.Add("missing-doc");
            var artifact = new ExamPracticeArtifact { CloudFileId = "missing-doc", PermissionId = "missing-student" };

            await ExamPracticeService.LockDriveArtifactsAsync(storage, new[] { artifact });
            await ExamPracticeService.CaptureArtifactAsync(storage, artifact, DateTime.Now, DateTime.Now.AddMinutes(10));

            Assert.That(storage.EditabilityChanges.Count, Is.EqualTo(2));
            Assert.That(artifact.CapturedAt, Is.Null);
            Assert.That(artifact.CaptureError, Is.Not.Null.And.Not.Empty);
        }

        [TestCase(2, true)]
        [TestCase(31, false)]
        public async Task ExamCapture_UsesTheFirstSuccessfulLockAndAllowsOnlyTheBuffer(int secondsAfterSubmit, bool verified)
        {
            var submittedAt = DateTime.Now.AddSeconds(-1);
            var storage = new FakeDrive();
            var artifact = new ExamPracticeArtifact { CloudFileId = "doc", PermissionId = "doc-student" };
            storage.MissingFiles.Add(artifact.CloudFileId);
            await ExamPracticeService.LockDriveArtifactsAsync(storage, new[] { artifact });

            storage.MissingFiles.Remove(artifact.CloudFileId);
            await ExamPracticeService.LockDriveArtifactsAsync(storage, new[] { artifact });
            var lockedAt = artifact.DriveLockedAt;
            storage.ModifiedUtc = (verified ? submittedAt.AddSeconds(secondsAfterSubmit)
                : lockedAt.Value.AddSeconds(secondsAfterSubmit)).ToUniversalTime();
            await ExamPracticeService.CaptureArtifactAsync(storage, artifact, submittedAt, submittedAt.AddMinutes(10));

            Assert.That(storage.EditabilityChanges.Count, Is.EqualTo(2));
            Assert.That(artifact.CapturedAt, Is.Not.Null);
            Assert.That(artifact.DriveLockedAt, Is.EqualTo(lockedAt).And.Not.Null);
            if (verified)
                Assert.That(artifact.CaptureError, Is.Null);
            else
                Assert.That(artifact.CaptureError, Does.Contain("sau giờ nộp"));
        }

        [TestCase(false, 2, true)]
        [TestCase(true, 31, true)]
        [TestCase(false, 31, false)]
        [TestCase(true, 34, false)]
        public async Task ExamRecheck_ClearsLegacyGradingBlockOnlyWithinTheFixedCutoff(bool hasCapture, int seconds, bool verified)
        {
            var submittedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Local);
            var storage = new FakeDrive { ModifiedUtc = submittedAt.AddSeconds(seconds).ToUniversalTime() };
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc", PermissionId = StudentPractice.PrivatePermissionPrefix + "student",
                CaptureError = "Tệp bị sửa sau giờ nộp.", CapturedAt = hasCapture ? submittedAt.AddSeconds(3) : (DateTime?)null
            };
            var summarize = ExamWorkflowService.ArtifactSummary.Compile();
            Assert.That(summarize(artifact).BlocksGrading, Is.True);

            for (int retry = 0; retry < 2; retry++)
            {
                Assert.That(await ExamPracticeService.RecheckDriveArtifactAsync(storage, artifact,
                    submittedAt, submittedAt.AddMinutes(10)), Is.EqualTo(verified));
                Assert.That(summarize(artifact).BlocksGrading, Is.EqualTo(!verified));
                Assert.That(artifact.DriveVerificationCutoff, Is.EqualTo(submittedAt.AddSeconds(hasCapture ? 33 : 30)));
            }
        }

        [Test]
        public async Task ExamRecheck_PreservesArchivedPdfAndCaptureTime()
        {
            var submittedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Local);
            var capturedAt = submittedAt.AddSeconds(3);
            var pdf = new byte[] { 37, 80, 68, 70 };
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc",
                PermissionId = StudentPractice.PrivatePermissionPrefix + "student",
                CapturedAt = capturedAt, Content = pdf, ContentType = "application/pdf"
            };
            var storage = new FakeDrive { ModifiedUtc = submittedAt.AddSeconds(2).ToUniversalTime() };

            Assert.That(await ExamPracticeService.RecheckDriveArtifactAsync(storage, artifact, submittedAt, submittedAt.AddMinutes(10)), Is.True);
            Assert.That(artifact.DriveVerifiedAtUtc, Is.Not.Null);
            Assert.That(artifact.CapturedAt, Is.EqualTo(capturedAt));
            Assert.That(artifact.Content, Is.EqualTo(pdf));
            Assert.That(artifact.ContentType, Is.EqualTo("application/pdf"));
        }

        [Test]
        public async Task ExamRecheck_ThenResultAndGradeUseStoredVerificationEvenIfDriveChanges()
        {
            var submittedAt = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Local);
            DateTime modifiedUtc = submittedAt.AddSeconds(2).ToUniversalTime();
            var storage = new FakeDrive { ModifiedUtc = modifiedUtc };
            var artifact = new ExamPracticeArtifact
            {
                AppType = WorkspaceAppType.GoogleDocs, CloudFileId = "doc",
                PermissionId = StudentPractice.PrivatePermissionPrefix + "student", CaptureError = "Bài chưa được xác minh."
            };
            var answer = new ExamAttemptAnswer { RequiresManualGrading = true, MaxScoreAtStart = 3m };
            var attempt = new ExamAttempt { Answers = new List<ExamAttemptAnswer> { answer } };
            var grade = new PracticeGradeInputModel { Score = 2.5m, TeacherFeedback = "Đã chấm bài." };
            Assert.That(await ExamPracticeService.RecheckDriveArtifactAsync(storage, artifact, submittedAt, submittedAt.AddMinutes(10)), Is.True);
            Assert.That(artifact.DriveVerifiedAtUtc, Is.Not.Null);
            Assert.That(artifact.DriveVerifiedModifiedUtc, Is.EqualTo(modifiedUtc));
            Assert.That(artifact.DriveVerifiedRevisionId, Is.EqualTo("rev"));

            storage.ModifiedUtc = submittedAt.AddMinutes(17).ToUniversalTime();
            var summary = ExamWorkflowService.ArtifactSummary.Compile()(artifact);
            Assert.That(summary.HasVerifiedOriginal, Is.True);
            Assert.That(summary.BlocksGrading, Is.False);
            Assert.That(ExamWorkflowService.TryApplyPracticeGrade(attempt, answer, summary, grade, 17, DateTime.Now), Is.Null);
            Assert.That(attempt.TotalScore, Is.EqualTo(2.5m));
            Assert.That(answer.TeacherFeedback, Is.EqualTo(grade.TeacherFeedback));
            Assert.That(storage.VerificationCalls, Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExamResult_DoesNotUseAnUnverifiedOriginalOrHistoricalPdfForGrading(bool hasOriginal)
        {
            var artifact = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleDocs, HasDriveFile = hasOriginal, HasPrivateDriveFile = hasOriginal,
                CloudFileId = hasOriginal ? "doc" : null, HasContent = true, ContentType = "application/pdf",
                CapturedAt = DateTime.Now
            };
            Assert.That(artifact.HasPdfSnapshot, Is.True);
            Assert.That(artifact.HasArchivedPdfPreview, Is.True);
            Assert.That(artifact.HasVerifiedOriginal, Is.False);
            Assert.That(artifact.OriginalViewUrl, Is.Null);
            Assert.That(artifact.IsVerifiedOnTime, Is.False);
            Assert.That(artifact.BlocksGrading, Is.True);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(
                new ExamAttemptAnswer { RequiresManualGrading = true, MaxScoreAtStart = 3m }, artifact, 2m),
                Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
        }

        [TestCase(false, "application/pdf", null)]
        [TestCase(true, "application/pdf", "Không thu được bài làm.")]
        [TestCase(true, "image/png", null)]
        public void ExamResult_HidesUnavailablePdfPreviews(bool captured, string contentType, string error)
        {
            var artifact = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleDocs, HasContent = true, ContentType = contentType,
                CapturedAt = captured ? DateTime.Now : (DateTime?)null, CaptureError = error
            };
            Assert.That(artifact.HasArchivedPdfPreview, Is.False);
        }

        private sealed class FakeFolderStore : IPracticeFolderStore
        {
            public readonly Dictionary<string, string> Rows = new Dictionary<string, string>();
            public Action<string> OnTryAdd { get; set; }

            public Task<string> FindAsync(string key)
            {
                Rows.TryGetValue(key, out string id);
                return Task.FromResult(id);
            }

            public Task<bool> TryAddAsync(string key, string folderId)
            {
                OnTryAdd?.Invoke(key);
                if (Rows.ContainsKey(key)) return Task.FromResult(false);
                Rows[key] = folderId;
                return Task.FromResult(true);
            }
        }

        private sealed class FakeDrive : IPracticeFileStorage
        {
            public readonly List<(string Parent, string Name)> Folders = new List<(string, string)>();
            public readonly Dictionary<string, (string Parent, byte[] Content)> Images = new Dictionary<string, (string, byte[])>();
            public readonly List<string> Deleted = new List<string>();
            public readonly List<(string FileId, string PermissionId, bool Editable)> EditabilityChanges =
                new List<(string, string, bool)>();
            public bool FailFolders { get; set; }
            public bool FailImages { get; set; }
            public bool FailDeletes { get; set; }
            public readonly HashSet<string> MissingFiles = new HashSet<string>();
            public DateTime? ModifiedUtc { get; set; }
            public int VerificationCalls { get; private set; }
            public int PdfExportCalls { get; private set; }

            public Task<string> CreatePracticeFolderAsync(string parentFolderId, string name)
            {
                if (FailFolders) throw Api(HttpStatusCode.InternalServerError);
                Folders.Add((parentFolderId ?? "(root)", name));
                return Task.FromResult("folder-" + Folders.Count);
            }

            public Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content)
            {
                if (FailImages) throw Api(HttpStatusCode.Forbidden, "userRateLimitExceeded");
                if (existingFileId != null)
                {
                    Images[existingFileId] = (Images[existingFileId].Parent, content);
                    return Task.FromResult(existingFileId);
                }
                string id = "png-" + (Images.Count + 1);
                Images[id] = (parentFolderId, content);
                return Task.FromResult(id);
            }

            public Task<byte[]> DownloadPrivateImageAsync(string fileId) => Task.FromResult(Images[fileId].Content);

            public Task<string> GetPrivateItemParentAsync(string fileId)
            {
                if (!Images.TryGetValue(fileId, out var image)) throw Api(HttpStatusCode.NotFound);
                return Task.FromResult(image.Parent);
            }

            public Task DeletePrivateItemAsync(string fileId)
            {
                if (FailDeletes) throw Api(HttpStatusCode.InternalServerError);
                Deleted.Add(fileId);
                return Task.CompletedTask;
            }

            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
                CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new NotSupportedException();
            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceAsync(string requestKey, string templateFileId,
                string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new NotSupportedException();
            public Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail)
                => throw new NotSupportedException();
            public Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable, string studentEmail = null)
            {
                EditabilityChanges.Add((cloudFileId, permissionId, editable));
                if (MissingFiles.Contains(cloudFileId)) throw Api(HttpStatusCode.NotFound);
                return Task.CompletedTask;
            }
            public int SubmittedViewerCalls { get; private set; }
            public bool PublicationUnavailable { get; set; }

            public Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType, bool allowPrivateDrawing = false)
            {
                SubmittedViewerCalls++;
                if (PublicationUnavailable) throw Api(HttpStatusCode.Forbidden);
                return Task.CompletedTask;
            }
            public Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId, string teacherEmail, DateTime? cutoffLocal = null, DateTime? expiresAtUtc = null)
                => throw new NotSupportedException();
            public Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId)
                => throw new NotSupportedException();
            public Task<System.IO.Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage)
            {
                PdfExportCalls++;
                throw new NotSupportedException();
            }
            public Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, DateTime cutoffLocal)
            {
                VerificationCalls++;
                if (MissingFiles.Contains(cloudFileId)) throw Api(HttpStatusCode.NotFound);
                return Task.FromResult(new PracticeFileVerification
                {
                    Error = ExamPracticeRules.LateEditError(ModifiedUtc, cutoffLocal), ModifiedUtc = ModifiedUtc, RevisionId = "rev"
                });
            }
        }
    }
}
