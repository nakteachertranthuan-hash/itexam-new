using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Data.SqlClient;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Mvc.Async;
using System.Web.Routing;
using ClosedXML.Excel;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Migrations;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    [NonParallelizable]
    public class Auth01ExportScopeTests
    {
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/Z0kAAAAASUVORK5CYII=");
        private const string MismatchedFileId = "fixture-mismatched-private-id";
        private const string ProvidedName = "provided-only";
        private const string WrongExamStudent = "audit-wrong-exam-student";
        private const string OtherSchoolStudent = "audit-other-school-student";

        [Test]
        public void ArtifactScopeAndSubmittedViewerPublicationAreIndependentGates()
        {
            var artifact = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleDocs,
                CloudFileId = "synthetic-view-proof",
                HasDriveFile = true, HasPrivateDriveFile = true,
                HasContent = true, ContentType = "application/pdf",
                CapturedAt = DateTime.Now, DriveLockedAt = DateTime.Now, DriveVerifiedAtUtc = DateTime.UtcNow,
                SubmittedViewerVerifiedAtUtc = DateTime.UtcNow,
                ScopeMismatch = true
            };
            Assert.That(artifact.BlocksGrading, Is.True);
            Assert.That(artifact.HasArchivedPdfPreview, Is.False);
            Assert.That(artifact.HasVerifiedOriginal, Is.False);
            Assert.That(artifact.OriginalViewUrl, Is.Null);

            artifact.ScopeMismatch = false;
            artifact.SubmittedViewerVerifiedAtUtc = null;
            Assert.That(artifact.HasVerifiedOriginal, Is.True, "verified capture remains independent of publication");
            Assert.That(artifact.BlocksGrading, Is.False);
            Assert.That(artifact.OriginalViewUrl, Is.Null, "no student link until submitted viewer is verified");
            artifact.SubmittedViewerVerifiedAtUtc = DateTime.UtcNow;
            Assert.That(artifact.OriginalViewUrl, Does.Contain("synthetic-view-proof"));
            artifact.SubmittedViewerError = "synthetic publication error";
            Assert.That(artifact.OriginalViewUrl, Is.Null);
            Assert.That(artifact.BlocksGrading, Is.False);
        }

        [Test]
        public async Task ExportScopeMatrixUsesAuthorizedClassSubjectAndArtifactOwnership()
        {
            var cs = LocalConnection();
            new DbMigrator(new Configuration { TargetDatabase = new DbConnectionInfo(cs, "System.Data.SqlClient") }).Update();
            UserSessionModel teacher, otherTeacher, student, admin;
            int ownClass, movedClass, archivedClass, revokedClass, crossClass, archivedSecondaryClass;
            int primaryExam, secondaryExam, outsideExam, differentExam, unrelatedExam;
            int ownerAttempt, archivedAttempt, secondaryAttempt, crossAttempt, oldTransferredAttempt, differentAttempt;
            int ownDraw, ownDocs, ownDocsWrongStudent, crossDraw, secondaryDraw, otherAttemptStudent, outsideSchoolId;
            using (var db = Open(cs))
            {
                var school = await db.Schools.SingleAsync();
                var outside = new School { SchoolCode = "AUTH01-EXPORT-S2", SchoolName = "Synthetic other school" };
                db.Schools.Add(outside);
                var primary = await db.Subjects.FirstAsync();
                var secondary = new Subject { SubjectCode = "AUTH01-EXPORT-SUB2", SubjectName = "Archived secondary subject" };
                var unrelated = new Subject { SubjectCode = "AUTH01-EXPORT-SUB3", SubjectName = "Unassigned subject" };
                db.Subjects.AddRange(new[] { secondary, unrelated });
                await db.SaveChangesAsync();
                outsideSchoolId = outside.Id;

                var own = Class(school.Id, "Export own");
                var moved = Class(school.Id, "Export unassigned");
                var archived = Class(school.Id, "Export archived primary", false);
                var revoked = Class(school.Id, "Export revoked");
                var crossing = Class(outside.Id, "Export cross-school private label");
                var secondaryClass = Class(school.Id, "Export secondary archive", false);
                db.Classes.AddRange(new[] { own, moved, archived, revoked, crossing, secondaryClass });
                await db.SaveChangesAsync();
                ownClass = own.Id; movedClass = moved.Id; archivedClass = archived.Id;
                revokedClass = revoked.Id; crossClass = crossing.Id; archivedSecondaryClass = secondaryClass.Id;

                var t = NewTeacher(school.Id, primary.Id, "audit-export-teacher");
                var t2 = NewTeacher(outside.Id, primary.Id, "audit-export-other-teacher");
                // Same-school transfer: current class differs, saved attempt remains in own class.
                var owner = NewStudent(moved, "audit-export-owner");
                var archivedUser = NewStudent(archived, "audit-archived-primary");
                var unassignedUser = NewStudent(moved, "audit-unassigned-class");
                var revokedUser = NewStudent(revoked, "audit-revoked-class");
                var archivedSecondaryUser = NewStudent(secondaryClass, "audit-archived-secondary");
                var outsider = NewStudent(crossing, OtherSchoolStudent);
                // Cross-school transferred historical student: keep old summary policy, not direct access.
                var transferred = NewStudent(crossing, "audit-cross-transfer-history");
                var different = NewStudent(own, WrongExamStudent);
                var loginAdmin = await db.Users.FirstAsync(u => u.Role == UserRole.Admin);
                foreach (var account in new[] { t, t2, owner, archivedUser, unassignedUser, revokedUser, archivedSecondaryUser, outsider, transferred, different })
                    LoginDeviceGuardService.StartSession(account, DateTime.UtcNow);
                LoginDeviceGuardService.StartSession(loginAdmin, DateTime.UtcNow);
                db.Users.AddRange(new[] { t, t2, owner, archivedUser, unassignedUser, revokedUser, archivedSecondaryUser, outsider, transferred, different });
                await db.SaveChangesAsync();
                teacher = Session(t); otherTeacher = Session(t2); student = Session(owner); admin = Session(loginAdmin);
                otherAttemptStudent = outsider.Id;

                db.TeacherClassAssignments.AddRange(new[]
                {
                    Assign(t.Id, own, primary.Id),
                    Assign(t.Id, archived, primary.Id),
                    Assign(t.Id, revoked, primary.Id, false),
                    Assign(t.Id, crossing, primary.Id), // deliberately invalid cross-school assignment
                    Assign(t.Id, secondaryClass, secondary.Id), // archived-only secondary; read-only history
                    Assign(t2.Id, crossing, primary.Id)
                });
                db.StudentClassHistories.AddRange(new[] { History(owner.Id, own), History(transferred.Id, own) });
                await db.SaveChangesAsync();

                var draw = Question(school.Id, primary.Id, t.Id, WorkspaceAppType.DrawIO);
                var docs = Question(school.Id, primary.Id, t.Id, WorkspaceAppType.GoogleDocs);
                var docsWrongStudent = Question(school.Id, primary.Id, t.Id, WorkspaceAppType.GoogleDocs);
                var otherDraw = Question(outside.Id, primary.Id, t2.Id, WorkspaceAppType.DrawIO);
                var archivedOtherDraw = Question(school.Id, secondary.Id, t.Id, WorkspaceAppType.DrawIO);
                db.Questions.AddRange(new[] { draw, docs, docsWrongStudent, otherDraw, archivedOtherDraw });
                await db.SaveChangesAsync();
                ownDraw = draw.Id; ownDocs = docs.Id; ownDocsWrongStudent = docsWrongStudent.Id; crossDraw = otherDraw.Id; secondaryDraw = archivedOtherDraw.Id;

                var e1 = Exam(school.Id, primary.Id, t.Id, "Synthetic primary export");
                var e2 = Exam(school.Id, secondary.Id, t.Id, "Synthetic archived secondary export");
                var e3 = Exam(outside.Id, primary.Id, t2.Id, "Synthetic private other exam");
                var e4 = Exam(school.Id, primary.Id, t.Id, "Synthetic different authorized exam");
                var e5 = Exam(school.Id, unrelated.Id, t.Id, "Synthetic unassigned subject exam");
                db.Exams.AddRange(new[] { e1, e2, e3, e4, e5 });
                await db.SaveChangesAsync();
                primaryExam = e1.Id; secondaryExam = e2.Id; outsideExam = e3.Id; differentExam = e4.Id; unrelatedExam = e5.Id;
                var a1 = Attempt(e1.Id, owner.Id, own.Id);
                var a2 = Attempt(e1.Id, archivedUser.Id, archived.Id);
                var a3 = Attempt(e2.Id, archivedSecondaryUser.Id, secondaryClass.Id);
                var a4 = Attempt(e3.Id, outsider.Id, crossing.Id);
                var a5 = Attempt(e1.Id, transferred.Id, own.Id);
                var a6 = Attempt(e4.Id, different.Id, own.Id);
                var a7 = Attempt(e1.Id, unassignedUser.Id, moved.Id);
                var a8 = Attempt(e1.Id, revokedUser.Id, revoked.Id);
                a5.TotalScore = 6.4m;
                db.ExamAttempts.AddRange(new[] { a1, a2, a3, a4, a5, a6, a7, a8 });
                await db.SaveChangesAsync();
                ownerAttempt = a1.Id; archivedAttempt = a2.Id; secondaryAttempt = a3.Id; crossAttempt = a4.Id;
                oldTransferredAttempt = a5.Id; differentAttempt = a6.Id;

                db.ExamAttemptAnswers.AddRange(new[]
                {
                    Answer(a1.Id, draw), Answer(a1.Id, docs), Answer(a1.Id, docsWrongStudent), Answer(a2.Id, draw), Answer(a3.Id, archivedOtherDraw),
                    Answer(a4.Id, otherDraw), Answer(a5.Id, draw, 6.4m), Answer(a6.Id, draw), Answer(a7.Id, draw), Answer(a8.Id, draw)
                });
                db.ExamPracticeArtifacts.AddRange(new[]
                {
                    Drawing(a1.Id, draw.Id, school.Id, owner.Id),
                    Drawing(a2.Id, draw.Id, school.Id, archivedUser.Id),
                    Drawing(a3.Id, archivedOtherDraw.Id, school.Id, archivedSecondaryUser.Id),
                    Drawing(a4.Id, otherDraw.Id, outside.Id, outsider.Id),
                    Drawing(a5.Id, draw.Id, school.Id, transferred.Id),
                    Drawing(a7.Id, draw.Id, school.Id, unassignedUser.Id),
                    Drawing(a8.Id, draw.Id, school.Id, revokedUser.Id),
                    // Independently test a wrong school with correct student, and a wrong
                    // student with correct school. Neither may disclose file IDs or grade.
                    new ExamPracticeArtifact
                    {
                        AttemptId = a1.Id, QuestionId = docs.Id, SchoolId = outside.Id, StudentId = owner.Id,
                        AppType = WorkspaceAppType.GoogleDocs, CloudFileId = MismatchedFileId + "-school",
                        PermissionId = StudentPractice.PrivatePermissionPrefix + "synthetic", ContentType = "application/pdf",
                        Content = new byte[] { 1 }, CapturedAt = DateTime.Now, DriveLockedAt = DateTime.Now,
                        DriveVerifiedAtUtc = DateTime.UtcNow
                    },
                    new ExamPracticeArtifact
                    {
                        AttemptId = a1.Id, QuestionId = docsWrongStudent.Id, SchoolId = school.Id, StudentId = outsider.Id,
                        AppType = WorkspaceAppType.GoogleDocs, CloudFileId = MismatchedFileId + "-student",
                        PermissionId = StudentPractice.PrivatePermissionPrefix + "synthetic", ContentType = "application/pdf",
                        Content = new byte[] { 2 }, CapturedAt = DateTime.Now, DriveLockedAt = DateTime.Now,
                        DriveVerifiedAtUtc = DateTime.UtcNow
                    }
                });
                await db.SaveChangesAsync();
            }

            // Run the actual CustomAuth implementation with real persisted session stamps and
            // real direct action descriptors; service/SQL tests below independently verify row scopes.
            foreach (var endpoint in new[]
            {
                (typeof(TeacherDashboardController), nameof(TeacherDashboardController.ExportExamResults)),
                (typeof(TeacherDashboardController), nameof(TeacherDashboardController.DownloadPracticeGradeTemplate)),
                (typeof(TeacherDashboardController), nameof(TeacherDashboardController.PreviewPracticeGradeImport)),
                (typeof(TeacherDashboardController), nameof(TeacherDashboardController.CommitPracticeGradeImport)),
                (typeof(ExamDrawingZipController), nameof(ExamDrawingZipController.Download)),
                (typeof(ExamDrawingZipController), nameof(ExamDrawingZipController.DownloadSubmissions)),
                (typeof(ExamDrawingZipController), nameof(ExamDrawingZipController.DownloadPendingSubmissions))
            })
            {
                Assert.That(DirectAuthorize(cs, endpoint.Item1, endpoint.Item2, teacher), Is.EqualTo(200), endpoint.Item2);
                Assert.That(DirectAuthorize(cs, endpoint.Item1, endpoint.Item2, student), Is.EqualTo(403), endpoint.Item2);
                Assert.That(DirectAuthorize(cs, endpoint.Item1, endpoint.Item2, admin), Is.EqualTo(403), endpoint.Item2);
                Assert.That(DirectAuthorize(cs, endpoint.Item1, endpoint.Item2, null), Is.EqualTo(401), endpoint.Item2);
            }

            // A provider that throws on every actual access. All expected ZIP contents are
            // the synthetic bytes in SQL, and unauthorized requests must never invoke a provider.
            int providerCalls = 0;
            var storage = new GoogleDriveStorageProvider(() =>
            {
                providerCalls++;
                throw new InvalidOperationException("The export fixture must not access Drive.");
            });
            using (var db = Open(cs))
            {
                var auth = new AuthVerificationService(db, new FixtureSession(teacher));
                var workflow = new ExamWorkflowService(db, auth, new QuestionStrategyFactory());
                var dashboard = new DashboardService(db, auth, storage);
                var grade = new ExamPracticeGradeImportService(db, workflow);
                var zip = new ExamSubmissionZipService(db, storage);
                var drawingZip = new ExamDrawingZipService(db, new ExamPracticeService(db, auth, storage));

                var ownTemplate = await grade.BuildTemplateAsync(primaryExam, ownClass, teacher);
                Assert.That(ownTemplate.IsSuccess, Is.True, ownTemplate.Message);
                AssertTemplateAttempts(ownTemplate.Data.Content, new[] { ownerAttempt, ownerAttempt, ownerAttempt });
                using (var stream = new MemoryStream(ownTemplate.Data.Content))
                using (var wb = new XLWorkbook(stream))
                    Assert.That(wb.Worksheet(ExamPracticeGradeWorkbook.GuideSheet).Cell(3, 1).GetString(),
                        Does.Contain("Export own").And.Not.Contain("Export cross-school private label"));
                var allTemplate = await grade.BuildTemplateAsync(primaryExam, null, teacher);
                Assert.That(allTemplate.IsSuccess, Is.True, allTemplate.Message);
                AssertTemplateAttempts(allTemplate.Data.Content, new[] { ownerAttempt, ownerAttempt, ownerAttempt, archivedAttempt });
                var archivedTemplate = await grade.BuildTemplateAsync(primaryExam, archivedClass, teacher);
                Assert.That(archivedTemplate.IsSuccess, Is.True, archivedTemplate.Message);
                AssertTemplateAttempts(archivedTemplate.Data.Content, new[] { archivedAttempt });

                foreach (var forbidden in new[]
                {
                    (primaryExam, (int?)movedClass, teacher), (primaryExam, (int?)revokedClass, teacher),
                    (primaryExam, (int?)crossClass, teacher), (outsideExam, (int?)crossClass, teacher),
                    (secondaryExam, (int?)archivedSecondaryClass, teacher), (secondaryExam, (int?)null, teacher),
                    (unrelatedExam, (int?)null, teacher), (primaryExam, (int?)0, teacher),
                    (primaryExam, (int?)ownClass, student), (primaryExam, (int?)ownClass, otherTeacher),
                    (primaryExam, (int?)ownClass, admin)
                })
                {
                    var denied = await grade.BuildTemplateAsync(forbidden.Item1, forbidden.Item2, forbidden.Item3);
                    Assert.That(denied.IsSuccess, Is.False);
                    Assert.That(denied.Data, Is.Null, "No unauthorized workbook or class label.");
                }
                Assert.That((await grade.PreviewImportAsync(unrelatedExam, null, teacher)).IsSuccess, Is.False);
                Assert.That((await grade.PreviewImportAsync(secondaryExam, null, teacher)).IsSuccess, Is.False);

                var ownZip = await zip.BuildAsync(primaryExam, ownClass, teacher, null);
                Assert.That(ownZip.IsSuccess, Is.True, ownZip.Message);
                AssertZipAttempts(ownZip.Data, new[] { ownerAttempt });
                var ownDrawZip = await drawingZip.BuildAsync(primaryExam, ownClass, teacher);
                Assert.That(ownDrawZip.IsSuccess, Is.True, ownDrawZip.Message);
                AssertZipAttempts(ownDrawZip.Data, new[] { ownerAttempt });
                var historicalZip = await zip.BuildAsync(secondaryExam, archivedSecondaryClass, teacher, null);
                Assert.That(historicalZip.IsSuccess, Is.True, historicalZip.Message);
                AssertZipAttempts(historicalZip.Data, new[] { secondaryAttempt });
                var archivedZip = await zip.BuildAsync(primaryExam, archivedClass, teacher, null);
                Assert.That(archivedZip.IsSuccess, Is.True, archivedZip.Message);
                AssertZipAttempts(archivedZip.Data, new[] { archivedAttempt });
                foreach (var forbidden in new[]
                {
                    (primaryExam, movedClass, teacher), (primaryExam, revokedClass, teacher),
                    (primaryExam, crossClass, teacher), (outsideExam, crossClass, teacher),
                    (primaryExam, ownClass, student), (primaryExam, ownClass, admin),
                    (primaryExam, ownClass, otherTeacher)
                })
                {
                    var denied = await zip.BuildAsync(forbidden.Item1, forbidden.Item2, forbidden.Item3, null);
                    Assert.That(denied.IsSuccess, Is.False);
                    Assert.That(denied.Data, Is.Null);
                    var deniedDraw = await drawingZip.BuildAsync(forbidden.Item1, forbidden.Item2, forbidden.Item3);
                    Assert.That(deniedDraw.IsSuccess, Is.False);
                    Assert.That(deniedDraw.Data, Is.Null);
                }
                Assert.That(providerCalls, Is.Zero, "No network access in export fixture.");

                // Preserve explicit historical roster reporting: an old school's nonvoided
                // score summary can remain on its old class sheet. Direct result, ZIP, grade
                // template and current other school's exam remain inaccessible.
                var scoreWorkbook = await dashboard.ExportExamResultsAsync(primaryExam, teacher);
                Assert.That(scoreWorkbook.IsSuccess, Is.True, scoreWorkbook.Message);
                using (var stream = new MemoryStream(scoreWorkbook.Data.Content))
                using (var wb = new XLWorkbook(stream))
                {
                    Assert.That(wb.Worksheets.Select(ws => ws.Name), Is.EquivalentTo(new[] { "Export own", "Export archived primary" }));
                    var rows = wb.Worksheet("Export own").RowsUsed().Where(r => r.RowNumber() >= 4).ToList();
                    Assert.That(rows.Select(r => r.Cell(2).GetString()), Does.Contain("audit-export-owner").And.Contain("audit-cross-transfer-history")
                        .And.Not.Contain("audit-unassigned-class").And.Not.Contain(OtherSchoolStudent));
                    var historical = rows.Single(r => r.Cell(2).GetString() == "audit-cross-transfer-history");
                    Assert.That(historical.Cell(9).GetDouble(), Is.EqualTo(6.4).Within(0.001));
                }
                var secondaryWorkbook = await dashboard.ExportExamResultsAsync(secondaryExam, teacher);
                Assert.That(secondaryWorkbook.IsSuccess, Is.True);
                using (var stream = new MemoryStream(secondaryWorkbook.Data.Content))
                using (var wb = new XLWorkbook(stream))
                    Assert.That(wb.Worksheets.Select(ws => ws.Name), Is.EqualTo(new[] { "Export secondary archive" }));
                Assert.That((await dashboard.ExportExamResultsAsync(outsideExam, teacher)).IsSuccess, Is.False);
                Assert.That((await dashboard.ExportExamResultsAsync(primaryExam, otherTeacher)).IsSuccess, Is.False);
                Assert.That((await dashboard.ExportExamResultsAsync(primaryExam, student)).IsSuccess, Is.False);
                Assert.That((await workflow.GetAttemptResultAsync(oldTransferredAttempt, teacher, false)).IsSuccess, Is.False);

                // Corrupt ownership in an otherwise authorized attempt: the result exposes
                // only a blocked placeholder, never the unrelated Drive link or file content.
                foreach (var viewer in new[] { student, teacher })
                {
                    var result = await workflow.GetAttemptResultAsync(ownerAttempt, viewer, false);
                    Assert.That(result.IsSuccess, Is.True, result.Message);
                    Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(result.Data), Does.Not.Contain(MismatchedFileId));
                    foreach (int invalidQuestion in new[] { ownDocs, ownDocsWrongStudent })
                    {
                        var artifact = result.Data.QuestionReviews.Single(q => q.QuestionId == invalidQuestion).Artifact;
                        Assert.That(artifact, Is.Not.Null);
                        Assert.That(artifact.ScopeMismatch, Is.True);
                        Assert.That(artifact.BlocksGrading, Is.True);
                        Assert.That(artifact.HasVerifiedOriginal, Is.False);
                        Assert.That(artifact.HasContent, Is.False);
                        Assert.That(artifact.CloudFileId, Is.Null);
                        Assert.That(artifact.OriginalViewUrl, Is.Null);
                        Assert.That(artifact.CaptureError, Does.Not.Contain(MismatchedFileId));
                        Assert.That((await workflow.GetPracticeArtifactAsync(ownerAttempt, invalidQuestion, viewer)).IsSuccess, Is.False);
                    }
                }
                foreach (int invalidQuestion in new[] { ownDocs, ownDocsWrongStudent })
                {
                    var mismatchGrade = await workflow.GradePracticeAnswerAsync(
                        new PracticeGradeInputModel { AttemptId = ownerAttempt, QuestionId = invalidQuestion, Score = 1m }, teacher);
                    Assert.That(mismatchGrade.IsSuccess, Is.False);
                    Assert.That((await workflow.RecheckPracticeAsync(ownerAttempt, invalidQuestion, teacher)).IsSuccess, Is.False);
                }
                Assert.That(await db.ExamPracticeCaptureJobs.CountAsync(), Is.Zero);

                // Workbook supplied with actual authorized valid + mismatched artifact,
                // unauthorized cross-school attempt and skipped wrong-exam candidate.
                // Preview must not enrich denied rows from the database.
                var upload = ExamPracticeGradeWorkbook.BuildTemplate(primaryExam, "Synthetic upload", "Fixture", new[]
                {
                    UploadRow(primaryExam, ownerAttempt, ownDraw, "audit-export-owner", 2.5m),
                    UploadRow(primaryExam, ownerAttempt, ownDocs, "audit-export-owner", 1m),
                    UploadRow(primaryExam, ownerAttempt, ownDocsWrongStudent, "audit-export-owner", 1m),
                    UploadRow(primaryExam, crossAttempt, crossDraw, ProvidedName, 3m),
                    UploadRow(primaryExam, differentAttempt, ownDraw, ProvidedName, null)
                });
                using (var stream = new MemoryStream(upload))
                {
                    var preview = await grade.PreviewImportAsync(primaryExam, stream, teacher);
                    Assert.That(preview.IsSuccess, Is.True, preview.Message);
                    Assert.That(preview.Data.ValidCount, Is.EqualTo(1));
                    Assert.That(preview.Data.ErrorCount, Is.EqualTo(3));
                    Assert.That(preview.Data.SkippedCount, Is.EqualTo(1));
                    foreach (int invalidQuestion in new[] { ownDocs, ownDocsWrongStudent })
                        Assert.That(preview.Data.Rows.Single(r => r.QuestionId == invalidQuestion && r.AttemptId == ownerAttempt).Status, Is.EqualTo("Error"));
                    Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(preview.Data), Does.Not.Contain(MismatchedFileId).And.Not.Contain(OtherSchoolStudent).And.Not.Contain(WrongExamStudent));
                    var denied = preview.Data.Rows.Single(r => r.AttemptId == crossAttempt);
                    Assert.That(denied.Status, Is.EqualTo("Error"));
                    Assert.That(denied.StudentName, Is.EqualTo(ProvidedName));
                    Assert.That(denied.ClassName, Is.Null);
                    Assert.That(denied.CurrentScore, Is.Null);
                    Assert.That(denied.MaxScore, Is.Null);
                    var skipped = preview.Data.Rows.Single(r => r.AttemptId == differentAttempt);
                    Assert.That(skipped.Status, Is.EqualTo("Skipped"));
                    Assert.That(skipped.StudentName, Is.EqualTo(ProvidedName));
                    Assert.That(skipped.ClassName, Is.Null);
                }
                using (var stream = new MemoryStream(upload))
                {
                    var commit = await grade.CommitImportAsync(primaryExam, stream, teacher);
                    Assert.That(commit.IsSuccess, Is.True, commit.Message);
                    Assert.That(commit.Data.AppliedCount, Is.EqualTo(1));
                    Assert.That(commit.Data.ErrorCount, Is.EqualTo(3));
                }
                var validGrade = await db.ExamAttemptAnswers.AsNoTracking().SingleAsync(a => a.AttemptId == ownerAttempt && a.QuestionId == ownDraw);
                Assert.That(validGrade.EarnedScore, Is.EqualTo(2.5m));
                Assert.That(validGrade.ManualGradedAt, Is.Not.Null);
                foreach (int invalidQuestion in new[] { ownDocs, ownDocsWrongStudent })
                    Assert.That(await db.ExamAttemptAnswers.Where(a => a.AttemptId == ownerAttempt && a.QuestionId == invalidQuestion)
                        .Select(a => a.ManualGradedAt).SingleAsync(), Is.Null);
                Assert.That(await db.ExamAttemptAnswers.Where(a => a.AttemptId == crossAttempt)
                    .Select(a => a.ManualGradedAt).SingleAsync(), Is.Null);
                Assert.That(await db.ExamPracticeArtifacts.Where(a => a.AttemptId == ownerAttempt && a.QuestionId == ownDocs)
                    .Select(a => a.SchoolId).SingleAsync(), Is.EqualTo(outsideSchoolId), "Preserve historical evidence; do not silently repair it.");
                Assert.That(await db.ExamPracticeArtifacts.Where(a => a.AttemptId == ownerAttempt && a.QuestionId == ownDocsWrongStudent)
                    .Select(a => a.StudentId).SingleAsync(), Is.EqualTo(otherAttemptStudent), "Preserve corrupt historical evidence; do not silently reassign it.");
                Assert.That(providerCalls, Is.Zero);
            }

            // Revoked assignment's previously authorized direct downloads become denied.
            using (var db = Open(cs))
            {
                var assignment = await db.TeacherClassAssignments.SingleAsync(a => a.TeacherId == teacher.UserId && a.ClassId == ownClass);
                assignment.IsActive = false;
                await db.SaveChangesAsync();
            }
            using (var db = Open(cs))
            {
                var workflow = new ExamWorkflowService(db, new AuthVerificationService(db, new FixtureSession(teacher)), new QuestionStrategyFactory());
                var grade = new ExamPracticeGradeImportService(db, workflow);
                Assert.That((await grade.BuildTemplateAsync(primaryExam, ownClass, teacher)).IsSuccess, Is.False);
                Assert.That((await new ExamSubmissionZipService(db, storage).BuildAsync(primaryExam, ownClass, teacher, null)).IsSuccess, Is.False);
                Assert.That((await workflow.GetAttemptResultAsync(ownerAttempt, teacher, false)).IsSuccess, Is.False);
                Assert.That(providerCalls, Is.Zero);
            }
        }

        private static int DirectAuthorize(string cs, Type target, string method, UserSessionModel session)
        {
            var info = target.GetMethod(method);
            var descriptor = new TaskAsyncActionDescriptor(info, method, new ReflectedAsyncControllerDescriptor(target));
            var auth = target.GetCustomAttributes(typeof(CustomAuthAttribute), true).OfType<CustomAuthAttribute>().Single();
            Assert.That(auth.VerifyWithDatabase, Is.True);
            var route = new RouteData();
            route.Values["controller"] = target.Name.Replace("Controller", "");
            route.Values["action"] = method;
            var http = new AuthHttp(info.IsDefined(typeof(HttpPostAttribute), false) ? "POST" : "GET");
            var context = new AuthorizationContext(new ControllerContext(http, route, new FixtureController()), descriptor);
            auth.AuthorizeRequest(context, new FixtureSession(session), () => Open(cs));
            if (context.Result == null) return 200;
            Assert.That(context.Result, Is.InstanceOf<JsonResult>());
            return http.FixtureResponse.StatusCode;
        }

        private static void AssertTemplateAttempts(byte[] content, IEnumerable<int> expected)
        {
            using (var stream = new MemoryStream(content))
            {
                var parsed = ExamPracticeGradeWorkbook.ParseWorkbook(stream);
                Assert.That(parsed.IsSuccess, Is.True, parsed.Message);
                Assert.That(parsed.Data.Select(r => r.AttemptId.Value), Is.EquivalentTo(expected));
            }
        }

        private static void AssertZipAttempts(ExamDrawingZipService.Download download, IEnumerable<int> expected)
        {
            Assert.That(download, Is.Not.Null);
            using (var content = download.Content)
            using (var archive = new ZipArchive(content, ZipArchiveMode.Read))
            {
                var entries = archive.Entries.Where(e => e.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).ToList();
                var attempted = new List<int>();
                foreach (var entry in entries)
                {
                    Assert.That(ExamPracticeGradeWorkbook.TryParseSubmissionFileName(entry.Name, out int attemptId,
                        out _, out _), Is.True, entry.Name);
                    attempted.Add(attemptId);
                    using (var data = entry.Open())
                    using (var copied = new MemoryStream())
                    {
                        data.CopyTo(copied);
                        Assert.That(copied.ToArray(), Is.EqualTo(Png));
                    }
                }
                Assert.That(attempted, Is.EquivalentTo(expected));
                Assert.That(archive.Entries.Count, Is.EqualTo(entries.Count), "No unexpected manifest, missing files or unrelated entries.");
                Assert.That(archive.Entries.Any(e => e.Name.Contains(MismatchedFileId)), Is.False);
            }
        }

        private static PracticeGradeTemplateRow UploadRow(int exam, int attempt, int question, string name, decimal? score) =>
            new PracticeGradeTemplateRow
            {
                ExamId = exam, AttemptId = attempt, QuestionId = question,
                FileName = ExamPracticeGradeWorkbook.BuildSubmissionFileName(attempt, name, question),
                StudentName = name, ExistingScore = score
            };
        private static SchoolClass Class(int school, string name, bool active = true) => new SchoolClass
        { SchoolId = school, ClassName = name, Grade = GradeLevel.Grade6, SchoolYear = active ? "2026-2027" : "2025-2026", IsActive = active };
        private static AppUser NewStudent(SchoolClass cls, string name) => new AppUser
        { Username = name, FullName = name, Email = name + "@example.test", Role = UserRole.Student, SchoolId = cls.SchoolId, ClassId = cls.Id };
        private static AppUser NewTeacher(int school, int subject, string name) => new AppUser
        { Username = name, FullName = name, Email = name + "@example.test", Role = UserRole.Teacher, SchoolId = school, SubjectId = subject };
        private static TeacherClassAssignment Assign(int teacher, SchoolClass cls, int subject, bool active = true) =>
            new TeacherClassAssignment { TeacherId = teacher, ClassId = cls.Id, SubjectId = subject, SchoolYear = cls.SchoolYear, IsActive = active };
        private static StudentClassHistory History(int student, SchoolClass cls) => new StudentClassHistory
        { StudentId = student, SchoolId = cls.SchoolId, ClassId = cls.Id, SchoolYear = cls.SchoolYear, Grade = cls.Grade, Status = StudentClassHistoryStatus.Transferred, EffectiveTo = DateTime.Now };
        private static Exam Exam(int school, int subject, int teacher, string title) => new Exam
        { SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6, Title = title, AllowStudentViewResult = true, IsPublished = true };
        private static Question Question(int school, int subject, int teacher, WorkspaceAppType app) => new Question
        {
            SchoolId = school, SubjectId = subject, CreatedByUserId = teacher, Grade = GradeLevel.Grade6, QuestionType = QuestionType.CloudPractice,
            ContentHtml = "<p>Synthetic practice question</p>", OptionsJson = "{\"appType\":" + ((int)app) + "}", AnswerKeyJson = "{}"
        };
        private static ExamAttempt Attempt(int exam, int student, int cls) => new ExamAttempt
        { ExamId = exam, StudentId = student, ClassId = cls, ExpiresAt = DateTime.Now, SubmitTime = DateTime.Now, Status = ExamAttemptStatus.Submitted };
        private static ExamAttemptAnswer Answer(int attempt, Question question, decimal? graded = null) => new ExamAttemptAnswer
        {
            AttemptId = attempt, QuestionId = question.Id, MaxScoreAtStart = 10m,
            QuestionTypeAtStart = question.QuestionType, ContentHtmlAtStart = question.ContentHtml,
            OptionsJsonAtStart = question.OptionsJson, AnswerKeyJsonAtStart = question.AnswerKeyJson,
            RequiresManualGrading = true, EarnedScore = graded ?? 0m, ManualGradedAt = graded.HasValue ? DateTime.Now : (DateTime?)null
        };
        private static ExamPracticeArtifact Drawing(int attempt, int question, int school, int student) => new ExamPracticeArtifact
        { AttemptId = attempt, QuestionId = question, SchoolId = school, StudentId = student, AppType = WorkspaceAppType.DrawIO, Content = Png, ContentType = "image/png", CapturedAt = DateTime.Now };
        private static UserSessionModel Session(AppUser user) => new UserSessionModel
        { UserId = user.Id, Username = user.Username, FullName = user.FullName, Role = user.Role, SchoolId = user.SchoolId, ClassId = user.ClassId, SubjectId = user.SubjectId, SecurityStamp = user.SecurityStamp, Grade = GradeLevel.Grade6, IsProfileCompleted = true };

        private static ItExamDbContext Open(string cs)
        {
            var db = new ItExamDbContext();
            db.Database.Connection.ConnectionString = cs;
            return db;
        }

        private static string LocalConnection()
        {
            string configured = Environment.GetEnvironmentVariable("ITEXAM_SECURITY_TEST_SQL");
            if (string.IsNullOrWhiteSpace(configured)) Assert.Ignore("Set ITEXAM_SECURITY_TEST_SQL for a fresh private LocalDB database.");
            var sql = new SqlConnectionStringBuilder(configured);
            Assert.That(sql.DataSource, Is.EqualTo(@"(localdb)\ITExam_CI").IgnoreCase);
            Assert.That(sql.IntegratedSecurity, Is.True);
            Assert.That(sql.InitialCatalog, Does.StartWith("ITExam_Security_"));
            Assert.That(sql.AttachDBFilename, Is.Empty);
            Assert.That(sql.FailoverPartner, Is.Empty);
            sql.InitialCatalog += "_ExportScope";
            return sql.ConnectionString;
        }

        private sealed class FixtureSession : ISessionHelper
        {
            private UserSessionModel _session;
            internal FixtureSession(UserSessionModel session) { _session = session; }
            public UserSessionModel GetCurrentSession() => _session;
            public void SetSession(UserSessionModel session) => _session = session;
            public void SetAuthCookie(UserSessionModel session) { }
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) { }
            public void ClearSession() => _session = null;
        }
        private sealed class FixtureController : Controller { }
        private sealed class AuthHttp : HttpContextBase
        {
            public override IDictionary Items { get; } = new Hashtable();
            internal AuthHttp(string method) { Request = new AjaxRequest(method); }
            public override HttpRequestBase Request { get; }
            internal AuthResponse FixtureResponse { get; } = new AuthResponse();
            public override HttpResponseBase Response => FixtureResponse;
        }
        private sealed class AjaxRequest : HttpRequestBase
        {
            internal AjaxRequest(string method) { HttpMethod = method; }
            public override string HttpMethod { get; }
            public override NameValueCollection Headers { get; } = new NameValueCollection { { "X-Requested-With", "XMLHttpRequest" } };
            public override string this[string key] => Headers[key];
        }
        private sealed class AuthResponse : HttpResponseBase
        {
            public override int StatusCode { get; set; } = 200;
            public override bool SuppressFormsAuthenticationRedirect { get; set; }
            public override bool TrySkipIisCustomErrors { get; set; }
            public override NameValueCollection Headers { get; } = new NameValueCollection();
        }
    }
}
