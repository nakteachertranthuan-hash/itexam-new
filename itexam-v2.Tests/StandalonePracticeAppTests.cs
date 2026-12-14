using System;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Cloud;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Practices;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class StandalonePracticeAppTests
    {
        [TestCase(PracticeStatus.InProgress, WorkspaceAccessMode.AnyoneCanEdit, "Open")]
        [TestCase(PracticeStatus.InProgress, WorkspaceAccessMode.AnyoneViewOnly, "Locked")]
        [TestCase(PracticeStatus.InProgress, WorkspaceAccessMode.RestrictedEmail, "Locked")]
        [TestCase(PracticeStatus.Submitted, WorkspaceAccessMode.AnyoneCanEdit, "Submitted")]
        [TestCase(PracticeStatus.Submitted, WorkspaceAccessMode.AnyoneViewOnly, "Submitted")]
        [TestCase(PracticeStatus.Reviewed, WorkspaceAccessMode.AnyoneViewOnly, "Reviewed")]
        [TestCase(PracticeStatus.Graded, WorkspaceAccessMode.AnyoneCanEdit, "Graded")]
        [TestCase(PracticeStatus.Graded, WorkspaceAccessMode.AnyoneViewOnly, "Graded")]
        public void DashboardDistinguishesPracticeStatusAndFileAccess(PracticeStatus status, WorkspaceAccessMode access, string expected)
        {
            Assert.That(DashboardService.PracticeRosterStatus(status, access), Is.EqualTo(expected));
        }

        private static readonly UserSessionModel Owner =
            new UserSessionModel { Role = UserRole.Student, UserId = 5, SchoolId = 1, ClassId = 10, Grade = GradeLevel.Grade6 };

        [TestCase(WorkspaceAppType.GoogleDocs, CloudNativeDocType.Document)]
        [TestCase(WorkspaceAppType.GoogleSheets, CloudNativeDocType.Spreadsheet)]
        [TestCase(WorkspaceAppType.GoogleSlides, CloudNativeDocType.Presentation)]
        public void GoogleAppsCreateTheirOwnDriveFileType(WorkspaceAppType app, CloudNativeDocType expected)
        {
            Assert.That(PracticeWorkspaceService.MapWorkspaceAppToDocType(app), Is.EqualTo(expected));
        }

        [Test]
        public void DrawIoNeverCreatesAGoogleFile()
        {
            Assert.Throws<InvalidOperationException>(() => PracticeWorkspaceService.MapWorkspaceAppToDocType(WorkspaceAppType.DrawIO));
        }

        [Test]
        public void AllFourAppsHaveDistinctLabels()
        {
            var apps = (WorkspaceAppType[])Enum.GetValues(typeof(WorkspaceAppType));
            Assert.That(apps.Length, Is.EqualTo(4));
            Assert.That(apps.Select(PracticeAppDisplay.Name).Distinct().Count(), Is.EqualTo(4));
            Assert.That(apps.Select(PracticeAppDisplay.BadgeClass).Distinct().Count(), Is.EqualTo(4));
            Assert.That(PracticeAppDisplay.Name(WorkspaceAppType.GoogleSlides), Is.EqualTo("Google Slides"));
            Assert.That(PracticeAppDisplay.Name(WorkspaceAppType.DrawIO), Is.EqualTo("draw.io"));
        }

        [Test]
        public void NewDrawingPracticeHasNoDriveFileOrGrant()
        {
            var topic = new PracticeTopic { Id = 3, Title = "Sơ đồ", Grade = GradeLevel.Grade6, AppType = WorkspaceAppType.DrawIO };
            var practice = PracticeWorkspaceService.NewDrawingPractice(topic, Owner, "[6A]_HS_Sơ đồ", 45);

            Assert.That(practice.AppType, Is.EqualTo(WorkspaceAppType.DrawIO));
            Assert.That(practice.CloudFileId, Is.Empty);
            Assert.That(practice.PermissionId, Is.Null);
            Assert.That(practice.UsesPrivateStorage, Is.False);
            Assert.That(practice.FileUrl, Is.EqualTo(ExamPracticeRules.DrawIoEmbedUrl));
            Assert.That(practice.StudentId, Is.EqualTo(Owner.UserId));
            Assert.That(practice.ClassId, Is.EqualTo(Owner.ClassId));
            Assert.That(practice.Status, Is.EqualTo(PracticeStatus.InProgress));
            Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneCanEdit));
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(practice, Owner), Is.Null);
        }

        [Test]
        public void DrawingUploadsAreDeniedOutsideTheOwnersOpenDrawing()
        {
            Func<StudentPractice> open = () => new StudentPractice
            {
                StudentId = Owner.UserId, ClassId = Owner.ClassId, AppType = WorkspaceAppType.DrawIO,
                Status = PracticeStatus.InProgress, AccessMode = WorkspaceAccessMode.AnyoneCanEdit
            };
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(open(), Owner), Is.Null);

            var otherStudent = new UserSessionModel { Role = UserRole.Student, UserId = 6, SchoolId = 1, ClassId = 10 };
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = Owner.UserId, SchoolId = 1 };
            var movedClass = new UserSessionModel { Role = UserRole.Student, UserId = Owner.UserId, SchoolId = 1, ClassId = 11 };
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(open(), otherStudent), Is.Not.Null);
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(open(), teacher), Is.Not.Null);
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(open(), movedClass), Is.Not.Null);
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(null, Owner), Is.Not.Null);

            var docs = open(); docs.AppType = WorkspaceAppType.GoogleDocs;
            var submitted = open(); submitted.Status = PracticeStatus.Submitted; submitted.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            var paused = open(); paused.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            var graded = open(); graded.Status = PracticeStatus.Graded;
            foreach (var practice in new[] { docs, submitted, paused, graded })
            {
                Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(practice, Owner), Is.Not.Null);
            }
        }

        [Test]
        public void ReopeningRespectsSubmissionLocksForEveryApp()
        {
            foreach (WorkspaceAppType app in Enum.GetValues(typeof(WorkspaceAppType)))
            {
                var inProgress = new StudentPractice { AppType = app, Status = PracticeStatus.InProgress, AccessMode = WorkspaceAccessMode.AnyoneViewOnly };
                var submittedOpen = new StudentPractice { AppType = app, Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneCanEdit };
                var submittedLocked = new StudentPractice { AppType = app, Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneViewOnly };
                var graded = new StudentPractice { AppType = app, Status = PracticeStatus.Graded };

                Assert.That(PracticeWorkspaceService.ReopenBlockReason(inProgress), Is.Null);
                Assert.That(PracticeWorkspaceService.ReopenBlockReason(submittedOpen), Is.Null);
                Assert.That(PracticeWorkspaceService.ReopenBlockReason(submittedLocked), Is.Not.Null);
                Assert.That(PracticeWorkspaceService.ReopenBlockReason(graded), Is.Not.Null);
            }
        }

        [Test]
        public void ADelayedCloseFromAnEarlierOpenNeverRelocksTheNextOpen()
        {
            var practice = new StudentPractice { AppType = WorkspaceAppType.DrawIO, StudentId = Owner.UserId };
            PracticeWorkspaceService.OpenDrawing(practice, 45);
            Guid? first = practice.WorkspaceOpenId;
            DateTime? firstExpiry = practice.EditExpiresAt;
            PracticeWorkspaceService.OpenDrawing(practice, 45);
            practice.EditExpiresAt = firstExpiry; // hai lần mở trong cùng một nhịp đồng hồ
            Guid? second = practice.WorkspaceOpenId;

            Assert.That(first, Is.Not.Null);
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, false, first), Is.EqualTo(DrawingCloseAction.Ignore));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, false, second), Is.EqualTo(DrawingCloseAction.Apply));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, false, null), Is.EqualTo(DrawingCloseAction.Apply));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, true, first), Is.EqualTo(DrawingCloseAction.Apply));

            var docs = new StudentPractice { AppType = WorkspaceAppType.GoogleDocs, WorkspaceOpenId = second };
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(docs, Owner, false, first), Is.EqualTo(DrawingCloseAction.Apply));
        }

        [Test]
        public void SubmittingAPausedDrawingFromAnotherTabIsRefusedNotSilentlyDropped()
        {
            var practice = new StudentPractice { AppType = WorkspaceAppType.DrawIO, StudentId = Owner.UserId };
            PracticeWorkspaceService.OpenDrawing(practice, 45);
            practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly; // Tạm khóa ở tab khác, vẫn InProgress

            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, true, null), Is.EqualTo(DrawingCloseAction.Refuse));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, false, practice.WorkspaceOpenId), Is.EqualTo(DrawingCloseAction.Ignore));

            practice.Status = PracticeStatus.Submitted; // giáo viên đã thu bài
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, true, null), Is.EqualTo(DrawingCloseAction.Ignore));
        }

        [Test]
        public async Task ATeacherLockIsNeverSkippedOrUndoneByStudentCloses()
        {
            var practice = new StudentPractice { AppType = WorkspaceAppType.DrawIO, StudentId = Owner.UserId, CloudFileId = string.Empty };
            PracticeWorkspaceService.OpenDrawing(practice, 45);
            Guid? opened = practice.WorkspaceOpenId;
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 30, SchoolId = 1 };

            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, teacher, false, Guid.NewGuid()), Is.EqualTo(DrawingCloseAction.Apply));
            Assert.That(await PracticeWorkspaceService.ApplyGradeAsync(new NoDriveStorage(), practice, teacher.UserId, 8m, null), Is.True);
            Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));

            // Mọi lệnh đóng đến sau khóa của giáo viên đều bị bỏ qua: không mở khóa, không ghi đè thời điểm thu bài.
            DateTime? collectedAt = practice.ClosedOrSubmittedAt;
            Assert.That(collectedAt, Is.Not.Null);
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, false, opened), Is.EqualTo(DrawingCloseAction.Ignore));
            Assert.That(PracticeWorkspaceService.ResolveDrawingClose(practice, Owner, true, null), Is.EqualTo(DrawingCloseAction.Ignore));
            Assert.That(practice.ClosedOrSubmittedAt, Is.EqualTo(collectedAt));
            Assert.That(PracticeWorkspaceService.ReopenBlockReason(practice), Is.Not.Null);
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(practice, Owner), Is.Not.Null);
        }

        [TestCase(0, "Giá trị điểm số không hợp lệ. Vui lòng nhập số từ 0 đến 10.")]
        [TestCase(null, "Mã bài thực hành không hợp lệ.")]
        [TestCase(-1, "Mã bài thực hành không hợp lệ.")]
        public async Task GradingDistinguishesZeroPracticeIdFromMissingOrInvalidId(int? practiceId, string expectedMessage)
        {
            using (var db = new ItExamDbContext())
            {
                var service = new PracticeWorkspaceService(db, new NoDriveStorage());
                var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 30, SchoolId = 1 };

                var result = await service.GradePracticeAsync(practiceId, "invalid score", null, teacher);

                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Is.EqualTo(expectedMessage));
            }
        }

        [Test]
        public async Task GradingADrawingLocksItWithoutAnyDriveCall()
        {
            var practice = new StudentPractice
            {
                AppType = WorkspaceAppType.DrawIO, CloudFileId = string.Empty,
                Status = PracticeStatus.Submitted, AccessMode = WorkspaceAccessMode.AnyoneCanEdit
            };
            Assert.That(await PracticeWorkspaceService.ApplyGradeAsync(new NoDriveStorage(), practice, 30, 7.5m, "Tốt"), Is.True);
            Assert.That(practice.Status, Is.EqualTo(PracticeStatus.Graded));
            Assert.That(practice.AccessMode, Is.EqualTo(WorkspaceAccessMode.AnyoneViewOnly));
            Assert.That(practice.ClosedOrSubmittedAt, Is.Not.Null);
            Assert.That(PracticeWorkspaceService.DrawingUploadBlockReason(practice, Owner), Is.Not.Null);
        }

        [Test]
        public void DrawingImagesStayOutOfPracticeListRows()
        {
            Assert.That(typeof(StudentPractice).GetProperties().Any(p => p.PropertyType == typeof(byte[])), Is.False);
            Assert.That(typeof(StudentPracticeImage).GetProperty(nameof(StudentPracticeImage.Content)).PropertyType,
                Is.EqualTo(typeof(byte[])));
        }

        [Test]
        public void DrawingUploadsMustBePngWithinTheSizeLimit()
        {
            byte[] png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            Assert.That(ExamPracticeRules.IsPng(png), Is.True);
            Assert.That(ExamPracticeRules.IsPng(new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0, 0, 0 }), Is.False);
            var huge = new byte[ExamPracticeRules.MaxImageBytes + 1];
            Array.Copy(png, huge, png.Length);
            Assert.That(ExamPracticeRules.IsPng(huge), Is.False);
        }

        private sealed class NoDriveStorage : IPracticeFileStorage
        {
            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileAsync(string templateFileId, string fileName,
                CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new AssertionException("Drive must not be called.");
            public Task<(CloudFileMetadata File, string PermissionId)> CreatePracticeFileOnceAsync(string requestKey, string templateFileId,
                string fileName, CloudNativeDocType docType, string studentEmail, string parentFolderId = null) => throw new AssertionException("Drive must not be called.");
            public Task<string> OpenPracticeFileAsync(string cloudFileId, string permissionId, string studentEmail)
                => throw new AssertionException("Drive must not be called.");
            public Task<string> CreatePracticeFolderAsync(string parentFolderId, string name)
                => throw new AssertionException("Drive must not be called.");
            public Task<string> SavePrivateImageAsync(string existingFileId, string parentFolderId, string fileName, byte[] content)
                => throw new AssertionException("Drive must not be called.");
            public Task<byte[]> DownloadPrivateImageAsync(string fileId) => throw new AssertionException("Drive must not be called.");
            public Task DeletePrivateItemAsync(string fileId) => throw new AssertionException("Drive must not be called.");
            public Task<string> GetPrivateItemParentAsync(string fileId) => throw new AssertionException("Drive must not be called.");
            public Task SetPracticeFileEditableAsync(string cloudFileId, string permissionId, bool editable, string studentEmail = null)
                => throw new AssertionException("Drive must not be called.");
            public Task SetSubmittedPracticeViewerAsync(string fileId, string permissionId, WorkspaceAppType appType, bool allowPrivateDrawing = false)
                => throw new AssertionException("Drive must not be called.");
            public Task<string> GrantPracticeViewerAsync(string cloudFileId, string studentPermissionId, string teacherEmail, DateTime? cutoffLocal = null, DateTime? expiresAtUtc = null)
                => throw new AssertionException("Drive must not be called.");
            public Task RevokePracticeViewerAsync(string cloudFileId, string drivePermissionId)
                => throw new AssertionException("Drive must not be called.");
            public Task<System.IO.Stream> ExportPracticePdfAsync(string cloudFileId, bool usesPrivateStorage)
                => throw new AssertionException("Drive must not be called.");
            public Task<PracticeFileVerification> VerifyPracticeFileAsync(string cloudFileId, DateTime cutoffLocal)
                => throw new AssertionException("Drive must not be called.");
        }
    }
}
