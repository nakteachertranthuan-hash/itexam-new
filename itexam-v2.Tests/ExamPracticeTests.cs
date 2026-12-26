using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.SessionState;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Exams;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Dashboard;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions;
using itexam_v2.Services.Questions.Strategies;
using NUnit.Framework;

namespace ItExam.Tests
{
    [TestFixture]
    public class ExamPracticeTests
    {
        [Test]
        public void CaptureScopeUsesHistoricalClassAndRejectsMissingOrMismatchedOwnership()
        {
            var attempt = new ExamAttempt { Id = 17, StudentId = 23, ClassId = 4, Status = ExamAttemptStatus.Submitted,
                Exam = new Exam { SchoolId = 9 }, Student = new AppUser { Id = 23, SchoolId = 10 },
                SchoolClass = new SchoolClass { Id = 4, SchoolId = 9 } };
            var artifact = new ExamPracticeArtifact { AttemptId = 17, StudentId = 23, SchoolId = 9, Attempt = attempt };
            Assert.That(ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact), Is.True,
                "Historical class is authoritative even after an actual student transfer.");
            artifact.StudentId = 24;
            Assert.That(ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact), Is.False);
            Assert.That(ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact), Is.False);
            artifact.StudentId = 23;
            artifact.SchoolId = 10;
            Assert.That(ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact), Is.False);
            artifact.SchoolId = 9;
            attempt.Exam.SchoolId = null;
            Assert.That(ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact), Is.True);
            Assert.That(ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact), Is.False);
        }

        [Test]
        public void IndependentExpiryCursorAdvancesBeyondABatchOfPermanentlyInvalidRows()
        {
            var now = DateTime.Now;
            var schoolExam = new Exam { SchoolId = 1 };
            var rows = Enumerable.Range(1, 120)
                .Select(id => new ExamAttempt { Id = id, Exam = schoolExam, Status = ExamAttemptStatus.Doing, ExpiresAt = now.AddMinutes(-1) })
                .Concat(new[]
                {
                    new ExamAttempt { Id = 121, Exam = schoolExam, Status = ExamAttemptStatus.Submitted, ExpiresAt = now.AddMinutes(-1) },
                    new ExamAttempt { Id = 122, Exam = schoolExam, Status = ExamAttemptStatus.Doing, ExpiresAt = now.AddSeconds(-30) },
                    new ExamAttempt { Id = 123, Exam = schoolExam, Status = ExamAttemptStatus.Doing, ExpiresAt = now.AddMinutes(-1), VoidedAtUtc = DateTime.UtcNow },
                    new ExamAttempt { Id = 124, Exam = new Exam(), Status = ExamAttemptStatus.Doing, ExpiresAt = now.AddMinutes(-1) }
                }).AsQueryable();
            var first = ExamExpiryBackgroundWorker.CandidateIds(rows, 0, now).ToArray();
            Assert.That(first, Is.EqualTo(Enumerable.Range(1, ExamExpiryBackgroundWorker.BatchSize)));
            var second = ExamExpiryBackgroundWorker.CandidateIds(rows, first.Last(), now).ToArray();
            Assert.That(second, Is.EqualTo(Enumerable.Range(51, ExamExpiryBackgroundWorker.BatchSize)));
            Assert.That(ExamExpiryBackgroundWorker.CandidateIds(rows, second.Last(), now),
                Is.EqualTo(Enumerable.Range(101, 20)));
            Assert.That(ExamExpiryBackgroundWorker.CandidateIds(rows, 120, now), Is.Empty);
        }

        [Test]
        public void ExpiryScopeHoldsUnresolvedSchoolAndRespectsHistoricalClass()
        {
            var student = new AppUser { Id = 9, SchoolId = 2 };
            var attempt = new ExamAttempt { StudentId = 9, Student = student, Exam = new Exam() };
            Assert.That(ExamWorkflowService.HasResolvedExpirySchool(attempt), Is.False);
            attempt.Exam.SchoolId = 1;
            Assert.That(ExamWorkflowService.HasResolvedExpirySchool(attempt), Is.False);
            attempt.ClassId = 3;
            attempt.SchoolClass = new SchoolClass { Id = 3, SchoolId = 1 };
            Assert.That(ExamWorkflowService.HasResolvedExpirySchool(attempt), Is.True, "Historical class survives later transfer.");
            attempt.SchoolClass.SchoolId = 2;
            Assert.That(ExamWorkflowService.HasResolvedExpirySchool(attempt), Is.False);
            attempt.ClassId = null;
            attempt.Exam.SchoolId = 2;
            Assert.That(ExamWorkflowService.HasResolvedExpirySchool(attempt), Is.True);
        }

        [Test]
        public void PendingZipMatchesFilesByAttemptAndQuestionAndReportsOnlyPendingMissingFiles()
        {
            var pending = new[]
            {
                new ExamDrawingZipService.ExpectedPractical { AttemptId = 10, QuestionId = 20 },
                new ExamDrawingZipService.ExpectedPractical { AttemptId = 11, QuestionId = 21, StudentName = "Missing" }
            };
            var kept = new ExamSubmissionZipService.Submission { AttemptId = 10, QuestionId = 20, FileId = "kept" };
            var files = new[]
            {
                kept,
                new ExamSubmissionZipService.Submission { AttemptId = 10, QuestionId = 21, FileId = "graded" },
                new ExamSubmissionZipService.Submission { AttemptId = 11, QuestionId = 20, FileId = "graded" }
            };
            var actual = ExamSubmissionZipService.PendingSubmissions(files, pending).ToArray();
            Assert.That(actual.Length, Is.EqualTo(2));
            Assert.That(actual[0], Is.SameAs(kept));
            Assert.That(actual[1].AttemptId, Is.EqualTo(11));
            Assert.That(actual[1].QuestionId, Is.EqualTo(21));
            Assert.That(actual[1].FileId, Is.Null);
            Assert.That(ExamSubmissionZipService.PendingSubmissions(files,
                Array.Empty<ExamDrawingZipService.ExpectedPractical>()), Is.Empty);
        }

        [Test]
        public async Task PendingZipRejectsAnInvalidBoundClassBeforeSelectingAnArchive()
        {
            using (var controller = new ExamDrawingZipController(new ZipProgressSession()))
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new ZipProgressContext() };
                controller.ModelState.AddModelError("classId", "Invalid class");
                var result = (ContentResult)await controller.DownloadPendingSubmissions(104);
                Assert.That(controller.Response.StatusCode, Is.EqualTo(400));
                Assert.That(result.Content, Does.Contain("hợp lệ"));
            }
        }

        [Test]
        public void DrawingZipRequiresAnAssignmentForTheSameSchoolClassAndExamSubject()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 1, SchoolId = 10, SubjectId = 1 };
            var classA = new SchoolClass { Id = 20, SchoolId = 10, ClassName = "8A" };
            var classB = new SchoolClass { Id = 21, SchoolId = 10, ClassName = "8B" };
            var foreignClass = new SchoolClass { Id = 22, SchoolId = 11 };
            var exams = new[]
            {
                new Exam { Id = 0, SchoolId = 10, SubjectId = 2, Title = "Sơ đồ" },
                new Exam { Id = 2, SchoolId = 11, SubjectId = 2 },
                new Exam { Id = 3, SchoolId = 10, SubjectId = 3 }
            }.AsQueryable();
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 1, ClassId = 20, SchoolClass = classA, SubjectId = 2 },
                new TeacherClassAssignment { TeacherId = 1, ClassId = 20, SchoolClass = classA, SubjectId = 3, IsActive = false },
                new TeacherClassAssignment { TeacherId = 1, ClassId = 21, SchoolClass = classB, SubjectId = 1 },
                new TeacherClassAssignment { TeacherId = 1, ClassId = 22, SchoolClass = foreignClass, SubjectId = 2 },
                new TeacherClassAssignment { TeacherId = 9, ClassId = 21, SchoolClass = classB, SubjectId = 2 }
            }.AsQueryable();

            var allowed = ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 0, 20).Single();
            Assert.That(allowed.ClassName, Is.EqualTo("8A"));
            Assert.That(allowed.ExamTitle, Is.EqualTo("Sơ đồ"));
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 0, 21), Is.Empty);
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 0, 22), Is.Empty);
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 2, 20), Is.Empty);
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 3, 20), Is.Empty);
            teacher.Role = UserRole.Admin;
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 0, 20), Is.Empty);
            teacher.Role = UserRole.Student;
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 0, 20), Is.Empty);
        }

        [Test]
        public void DrawingZipAllowsReadOnlyAccessForAnArchivedSecondarySubjectAssignment()
        {
            var teacher = new UserSessionModel { Role = UserRole.Teacher, UserId = 1, SchoolId = 10, SubjectId = 1 };
            var archivedClass = new SchoolClass { Id = 20, SchoolId = 10, ClassName = "8A", IsActive = false };
            var exams = new[] { new Exam { Id = 4, SchoolId = 10, SubjectId = 2 } }.AsQueryable();
            var assignment = new TeacherClassAssignment { TeacherId = 1, ClassId = 20, SchoolClass = archivedClass, SubjectId = 2 };
            var assignments = new[] { assignment }.AsQueryable();

            Assert.That(AccessScopeService.TeachingAssignments(assignments, teacher, 1, includeArchivedClasses: true), Is.Empty);
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 4, 20).Single().ClassName, Is.EqualTo("8A"));
            assignment.IsActive = false;
            Assert.That(ExamDrawingZipService.AuthorizedSelections(exams, assignments, teacher, 4, 20), Is.Empty);
        }

        [Test]
        public void DrawingZipIncludesRetakesAndOnlyFinalizedNonVoidedDrawingsForTheSelectedClass()
        {
            var exam = new Exam { Id = 4, SchoolId = 10 };
            var student = new AppUser { Id = 7, SchoolId = 10, ClassId = 20, Role = UserRole.Student };
            ExamAttempt Attempt(int id, int? classId, ExamAttemptStatus status) => new ExamAttempt
            {
                Id = id, Exam = exam, ExamId = exam.Id, Student = student, StudentId = student.Id, ClassId = classId, Status = status
            };
            var voided = Attempt(6, 20, ExamAttemptStatus.Submitted);
            voided.VoidedAtUtc = DateTime.UtcNow;
            var otherExam = Attempt(7, 20, ExamAttemptStatus.Submitted);
            otherExam.ExamId = 5;
            var attempts = new[]
            {
                Attempt(1, 20, ExamAttemptStatus.Submitted),
                Attempt(2, 20, ExamAttemptStatus.TimeoutSubmitted),
                Attempt(3, null, ExamAttemptStatus.Submitted),
                Attempt(4, 21, ExamAttemptStatus.Submitted),
                Attempt(5, 20, ExamAttemptStatus.Doing),
                voided,
                otherExam
            }.AsQueryable();
            var artifacts = attempts.Select(a => new ExamPracticeArtifact
            {
                AttemptId = a.Id, SchoolId = 10, StudentId = 7, QuestionId = 1, AppType = WorkspaceAppType.DrawIO
            }).ToList();
            artifacts.Add(new ExamPracticeArtifact { AttemptId = 1, SchoolId = 10, StudentId = 7, QuestionId = 2, AppType = WorkspaceAppType.GoogleDocs });
            artifacts.Add(new ExamPracticeArtifact { AttemptId = 1, SchoolId = 11, StudentId = 7, QuestionId = 3, AppType = WorkspaceAppType.DrawIO });
            artifacts.Add(new ExamPracticeArtifact { AttemptId = 1, SchoolId = 10, StudentId = 8, QuestionId = 4, AppType = WorkspaceAppType.DrawIO });

            var scoped = ExamDrawingZipService.SelectedAttempts(attempts, 10, 4, 20);
            var drawings = ExamDrawingZipService.Drawings(scoped, artifacts.AsQueryable(), 10).ToList();
            Assert.That(drawings.Select(a => a.AttemptId), Is.EqualTo(new[] { 1, 2, 3 }));
            Assert.That(drawings.Select(a => a.QuestionId), Is.All.EqualTo(1));

            var submissions = ExamSubmissionZipService.Submissions(scoped, artifacts.AsQueryable(), 10);
            Assert.That(submissions, Is.Empty, "Artifacts without files are not downloadable");
            foreach (var artifact in artifacts)
            {
                if (artifact.AppType == WorkspaceAppType.DrawIO)
                    artifact.DrawingFileId = "drawing";
                else
                    artifact.CloudFileId = "office";
            }
            Assert.That(submissions.Select(s => s.AttemptId), Is.EquivalentTo(new[] { 1, 2, 3, 1 }));
            Assert.That(submissions.Single(s => s.QuestionId == 2).FileId, Is.EqualTo("office"));
        }

        [TestCase("document", ".docx")]
        [TestCase("spreadsheet", ".xlsx")]
        [TestCase("presentation", ".pptx")]
        public void SubmissionZipExportsGoogleOfficeInEditableFormats(string kind, string extension)
        {
            var format = GoogleDriveStorageProvider.ExamSubmissionExportFormat("application/vnd.google-apps." + kind);
            Assert.That(format.Extension, Is.EqualTo(extension));
            Assert.That(format.MimeType, Does.StartWith("application/vnd.openxmlformats-officedocument."));
            Assert.That(GoogleDriveStorageProvider.ExamSubmissionExportFormat("application/octet-stream").MimeType, Is.Null);
        }

        [Test]
        public async Task SubmissionZipWithoutLinkedGoogleAccountSkipsDriveOriginalsButNotDrawings()
        {
            var drawing = new ExamSubmissionZipService.Submission { IsDrawing = true, FileId = "png", QuestionId = 1 };
            var sheet = new ExamSubmissionZipService.Submission { FileId = "sheet", QuestionId = 2 };
            using (var buffer = new MemoryStream())
            {
                await ExamSubmissionZipService.WriteArchiveAsync(buffer, new[] { sheet, drawing }, submission =>
                {
                    Assert.That(submission, Is.SameAs(drawing));
                    return Task.FromResult(("Drawing.png", (Stream)new MemoryStream(new byte[] { 42 })));
                }, canDownloadOriginals: false);
                buffer.Position = 0;
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Read))
                {
                    Assert.That(archive.Entries.Count, Is.EqualTo(2));
                    Assert.That(archive.Entries.First().Name, Does.EndWith(".png"));
                    using (var reader = new StreamReader(archive.GetEntry("THIEU_TEP.txt").Open()))
                        Assert.That(reader.ReadToEnd(), Does.Contain(PracticeGradingGrantService.GoogleLinkRequiredMessage));
                }
            }
        }

        [Test]
        public async Task SubmissionZipUsesSavedPdfWhenVerifiedDriveOriginalWasDeleted()
        {
            var submission = new ExamSubmissionZipService.Submission
            {
                ArtifactId = 42, FileId = "deleted", HasContent = true, ContentType = "application/pdf", VerifiedAndLocked = true
            };
            var notFound = new Google.GoogleApiException("drive", "File not found") { HttpStatusCode = System.Net.HttpStatusCode.NotFound };
            var (name, content) = await ExamSubmissionZipService.ReadSubmissionAsync(submission,
                _ => Task.FromException<(string, Stream)>(new IOException("Download failed", notFound)), id =>
                {
                    Assert.That(id, Is.EqualTo(42));
                    return Task.FromResult(Encoding.ASCII.GetBytes("%PDF-1.4"));
                });
            Assert.That(name, Is.EqualTo("Bai-lam.pdf"));
            using (var reader = new StreamReader(content))
                Assert.That(reader.ReadToEnd(), Is.EqualTo("%PDF-1.4"));

            Assert.ThrowsAsync<InvalidOperationException>(() => ExamSubmissionZipService.ReadSubmissionAsync(submission,
                _ => Task.FromException<(string, Stream)>(new InvalidOperationException("Revision changed")),
                _ => throw new AssertionException("Must not mask failed revision verification")));
        }

        [Test]
        public async Task SubmissionZipListsRequiredDrawingWithoutAnUploadUsingPinnedOptions()
        {
            var attempt = new ExamAttempt
            {
                Id = 0, Student = new AppUser { FullName = "An" },
                Answers = new List<ExamAttemptAnswer>
                {
                    new ExamAttemptAnswer { QuestionId = 1, QuestionTypeAtStart = QuestionType.CloudPractice,
                        OptionsJsonAtStart = "{\"appType\":4}", Question = new Question { OptionsJson = "{\"appType\":2}" } },
                    new ExamAttemptAnswer { QuestionId = 2, QuestionTypeAtStart = QuestionType.CloudPractice,
                        OptionsJsonAtStart = "{\"appType\":4}", Question = new Question() },
                    new ExamAttemptAnswer { QuestionId = 3, QuestionTypeAtStart = QuestionType.CloudPractice,
                        OptionsJsonAtStart = "{\"appType\":2}", Question = new Question() }
                }
            };
            var submissions = new List<ExamSubmissionZipService.Submission>
            {
                new ExamSubmissionZipService.Submission { AttemptId = 0, QuestionId = 2, IsDrawing = true, FileId = "uploaded" }
            };
            ExamSubmissionZipService.AddMissingDrawings(submissions, ExamDrawingZipService.ExpectedPracticals(new[] { attempt }.AsQueryable()));
            Assert.That(submissions.Select(s => s.QuestionId), Is.EqualTo(new[] { 2, 1 }));
            using (var buffer = new MemoryStream())
            {
                await ExamSubmissionZipService.WriteArchiveAsync(buffer, submissions,
                    item => Task.FromResult(item.FileId == null ? (null, (Stream)null)
                        : ("drawing.png", (Stream)new MemoryStream(new byte[] { 42 }))));
                buffer.Position = 0;
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Read))
                using (var reader = new StreamReader(archive.GetEntry("THIEU_TEP.txt").Open()))
                    Assert.That(reader.ReadToEnd(), Does.Contain("[Thi #0]_An_Cau1"));
            }
        }

        [Test]
        public async Task SubmissionZipKeepsDifferentFormatsAndBytesAndListsUnreadableFiles()
        {
            var submissions = new[] { "Bảng / tính.xlsx", "BẢNG _ TÍNH.XLSX", "Tài liệu.docx",
                "Sơ đồ.png", "Bài nộp.custom", null }.Select((name, index) => new ExamSubmissionZipService.Submission
                {
                    ArtifactId = index, AttemptId = 0, QuestionId = 1, StudentName = "../An\\Bình", FileId = name,
                    IsDrawing = index == 3
                }).ToArray();
            using (var buffer = new MemoryStream())
            {
                await ExamSubmissionZipService.WriteArchiveAsync(buffer, submissions, item => item.FileId == null
                    ? Task.FromException<(string, Stream)>(new IOException())
                    : Task.FromResult((item.FileId, (Stream)new MemoryStream(new byte[] { (byte)item.ArtifactId }))));

                buffer.Position = 0;
                using (var archive = new ZipArchive(buffer, ZipArchiveMode.Read))
                {
                    var entries = archive.Entries.ToArray();
                    Assert.That(entries.Select(e => e.FullName), Is.EqualTo(new[]
                    {
                        "[Thi #0]__An_Bình_Bảng _ tính_Cau1.xlsx",
                        "[Thi #0]__An_Bình_BẢNG _ TÍNH (2)_Cau1.XLSX",
                        "[Thi #0]__An_Bình_Tài liệu_Cau1.docx",
                        "[Thi #0]__An_Bình_Cau1.png",
                        "[Thi #0]__An_Bình_Bài nộp_Cau1.custom",
                        "THIEU_TEP.txt"
                    }));
                    for (int i = 0; i < entries.Length - 1; i++)
                    {
                        Assert.That(ExamPracticeGradeWorkbook.TryParseSubmissionFileName(entries[i].FullName,
                            out int attemptId, out _, out int questionId), Is.True);
                        Assert.That((attemptId, questionId), Is.EqualTo((0, 1)));
                        using (var entry = entries[i].Open())
                            Assert.That(entry.ReadByte(), Is.EqualTo(i));
                    }
                    using (var reader = new StreamReader(entries.Last().Open()))
                        Assert.That(reader.ReadToEnd(), Does.Contain("[Thi #0]__An_Bình_Cau1"));
                }
            }
        }

        [Test]
        public async Task DrawingZipWritesLegacyAndDrivePngsAndListsMissingFiles()
        {
            byte[] legacyPng = { 137, 80, 78, 71, 13, 10, 26, 10, 1 };
            byte[] drivePng = { 137, 80, 78, 71, 13, 10, 26, 10, 2 };
            var drawings = new[]
            {
                new ExamDrawingZipService.Drawing { AttemptId = 1, StudentName = "Ảnh / Tên", QuestionId = 10, ArtifactId = 2 },
                new ExamDrawingZipService.Drawing { AttemptId = 2, StudentName = "Ảnh / Tên", QuestionId = 10, DrawingFileId = "drive-ok" },
                new ExamDrawingZipService.Drawing { AttemptId = 2, StudentName = "Ảnh / Tên", QuestionId = 11, DrawingFileId = "drive-missing" },
                new ExamDrawingZipService.Drawing { AttemptId = 3, StudentName = "..", QuestionId = 10 },
                new ExamDrawingZipService.Drawing { AttemptId = 4, StudentName = "Lỗi", QuestionId = 10, ArtifactId = 4 }
            };

            using (var buffer = new MemoryStream())
            {
                var progress = new List<ExamDrawingZipService.ZipProgress>();
                await ExamDrawingZipService.WriteArchiveAsync(buffer, drawings,
                    id => Task.FromResult(id == 2 ? legacyPng : new byte[] { 0 }),
                    id => id == "drive-ok" ? Task.FromResult(drivePng) : Task.FromException<byte[]>(new IOException()),
                    progress.Add);
                Assert.That(progress.Select(p => (p.Stage, p.Completed, p.Total)),
                    Is.EqualTo(new[] { ("fetching", 0, 5), ("fetching", 1, 5), ("fetching", 2, 5), ("fetching", 3, 5),
                        ("fetching", 4, 5), ("fetching", 5, 5), ("compressing", 5, 5) }));
                buffer.Position = 0;
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Read))
                {
                    const string legacyName = "[Thi #1]_Ảnh _ Tên_Cau10.png";
                    const string driveName = "[Thi #2]_Ảnh _ Tên_Cau10.png";
                    Assert.That(zip.Entries.Select(entry => entry.FullName),
                        Is.EqualTo(new[] { legacyName, driveName, "THIEU_TEP.txt" }));
                    byte[] ReadPng(string name)
                    {
                        using (var stream = zip.GetEntry(name).Open())
                        using (var bytes = new MemoryStream())
                        {
                            stream.CopyTo(bytes);
                            return bytes.ToArray();
                        }
                    }
                    CollectionAssert.AreEqual(legacyPng, ReadPng(legacyName));
                    CollectionAssert.AreEqual(drivePng, ReadPng(driveName));
                    using (var report = new StreamReader(zip.GetEntry("THIEU_TEP.txt").Open()))
                    {
                        var lines = (await report.ReadToEndAsync()).Split(new[] { Environment.NewLine }, StringSplitOptions.None);
                        Assert.That(lines, Has.Length.EqualTo(3));
                        Assert.That(lines[0], Does.StartWith("[Thi #2]_Ảnh _ Tên_Cau11.png").And.Contain("Google Drive"));
                        Assert.That(lines[1], Does.StartWith("[Thi #3]_Hoc-sinh_Cau10.png"));
                        Assert.That(lines[2], Does.StartWith("[Thi #4]_Lỗi_Cau10.png"));
                    }
                }
            }
        }

        [Test]
        public void DrawingZipProgressEndpointOnlyReturnsTheRequestingTeachersProgress()
        {
            var token = Guid.NewGuid();
            var owner = new UserSessionModel { UserId = 14, SchoolId = 1, Role = UserRole.Teacher };
            var snapshot = new ExamDrawingZipService.ZipProgress("fetching", 2, 5);
            ExamDrawingZipService.ReportProgress(owner, token, snapshot);
            var session = new ZipProgressSession { User = owner };
            using (var controller = new ExamDrawingZipController(session))
            {
                controller.ControllerContext = new ControllerContext { HttpContext = new ZipProgressContext() };
                Assert.That(((JsonResult)controller.Progress(token)).Data, Is.SameAs(snapshot));
                session.User = new UserSessionModel { UserId = 15, SchoolId = 1, Role = UserRole.Teacher };
                Assert.That(((HttpStatusCodeResult)controller.Progress(token)).StatusCode, Is.EqualTo(204));
                session.User = new UserSessionModel { UserId = 14, SchoolId = 1, Role = UserRole.Admin };
                Assert.That(((HttpStatusCodeResult)controller.Progress(token)).StatusCode, Is.EqualTo(204));
            }
            var sessionState = (SessionStateAttribute)Attribute.GetCustomAttribute(typeof(ExamDrawingZipController), typeof(SessionStateAttribute));
            Assert.That(sessionState.Behavior, Is.EqualTo(SessionStateBehavior.ReadOnly));
        }

        private sealed class ZipProgressSession : ISessionHelper
        {
            public UserSessionModel User { get; set; }
            public UserSessionModel GetCurrentSession() => User;
            public void SetSession(UserSessionModel session) => throw new NotSupportedException();
            public void SetAuthCookie(UserSessionModel session) => throw new NotSupportedException();
            public void RenewAuthCookie(string username, TimeSpan minimumLifetime) => throw new NotSupportedException();
            public void ClearSession() => throw new NotSupportedException();
        }

        private sealed class ZipProgressContext : HttpContextBase
        {
            public override HttpResponseBase Response { get; } = new ZipProgressResponse();
        }

        private sealed class ZipProgressResponse : HttpResponseBase
        {
            public override HttpCachePolicyBase Cache { get; } = new ZipProgressCache();
            public override int StatusCode { get; set; }
            public override bool TrySkipIisCustomErrors { get; set; }
            public override void AppendHeader(string name, string value) { }
        }

        private sealed class ZipProgressCache : HttpCachePolicyBase
        {
            public override void SetCacheability(HttpCacheability cacheability) { }
            public override void SetNoStore() { }
        }

        [Test]
        public async Task TeacherDashboardSchedulesSweepWithoutWaitingAndCoalescesPendingWork()
        {
            var jobs = new Queue<Func<CancellationToken, Task>>();
            var calls = new List<int>();
            var finish = new TaskCompletionSource<bool>();
            var sweep = new TeacherDashboardExpirySweep(jobs.Enqueue, (teacherId, stopping) =>
            {
                calls.Add(teacherId);
                return finish.Task;
            });

            sweep.Enqueue(7);
            sweep.Enqueue(7);
            Assert.That(jobs, Has.Count.EqualTo(1));
            Assert.That(calls, Is.Empty);

            var running = jobs.Dequeue()(CancellationToken.None);
            Assert.That(running.IsCompleted, Is.False);
            sweep.Enqueue(7);
            Assert.That(jobs, Is.Empty);
            Assert.That(calls, Is.EqualTo(new[] { 7 }));

            finish.SetResult(true);
            await running;
            sweep.Enqueue(7);
            await jobs.Dequeue()(CancellationToken.None);
            Assert.That(calls, Is.EqualTo(new[] { 7, 7 }));
        }

        [TestCase("0.5", 500)]
        [TestCase("0,5", 500)]
        [TestCase("0,01", 10)]
        [TestCase("10.00", 10000)]
        [TestCase(null, 0)]
        [TestCase("", 0)]
        [TestCase("-0,5", 0)]
        [TestCase("0", 0)]
        [TestCase("0.501", 501)]
        [TestCase("0,500", 500)]
        [TestCase("0.125", 125)]
        [TestCase("0,001", 1)]
        [TestCase("0.0001", 0)]
        [TestCase("10.001", 0)]
        [TestCase("foo", 0)]
        [TestCase("1e0", 0)]
        [TestCase("1,000.00", 0)]
        [TestCase("10.01", 0)]
        [TestCase("1000", 0)]
        [TestCase("100000000000000000000000000000", 0)]
        public void ExamQuestionScoreBindsFromVietnameseForm(string text, int expectedThousandths)
        {
            var values = new NameValueCollection { { "SelectedQuestions[0].QuestionId", "123" } };
            if (text != null)
                values.Add("SelectedQuestions[0].Score", text);
            AssertExamQuestionScoreBinding(
                new NameValueCollectionValueProvider(values, CultureInfo.GetCultureInfo("vi-VN")),
                new ControllerContext(), expectedThousandths);
        }

        [TestCase("0.5", 500)]
        [TestCase("\"0.5\"", 500)]
        [TestCase("\"0,5\"", 500)]
        [TestCase("0.501", 501)]
        [TestCase("0.125", 125)]
        [TestCase("\"0,125\"", 125)]
        [TestCase("0.1251", 0)]
        [TestCase("\"1,2,3\"", 0)]
        [TestCase("null", 0)]
        public void ExamQuestionScoreBindsFromJson(string jsonScore, int expectedThousandths)
        {
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(
                "{\"SelectedQuestions\":[{\"QuestionId\":123,\"Score\":" + jsonScore + "}]}")))
            {
                var controller = new ControllerContext { HttpContext = new JsonContext(stream) };
                var provider = new JsonValueProviderFactory().GetValueProvider(controller);
                AssertExamQuestionScoreBinding(provider, controller, expectedThousandths);
            }
        }

        private static void AssertExamQuestionScoreBinding(IValueProvider provider, ControllerContext controller, int expectedThousandths)
        {
            var context = new ModelBindingContext
            {
                ModelMetadata = ModelMetadataProviders.Current.GetMetadataForType(null, typeof(ExamUpsertViewModel)),
                ValueProvider = provider
            };
            var exam = (ExamUpsertViewModel)new DefaultModelBinder().BindModel(controller, context);

            Assert.That(exam.SelectedQuestions.Single().QuestionId, Is.EqualTo(123));
            if (expectedThousandths > 0)
            {
                Assert.That(context.ModelState.IsValidField("SelectedQuestions[0].Score"), Is.True);
                Assert.That(exam.SelectedQuestions.Single().Score, Is.EqualTo(expectedThousandths / 1000m));
            }
            else
            {
                Assert.That(context.ModelState["SelectedQuestions[0].Score"].Errors.Select(error => error.ErrorMessage),
                    Does.Contain(ExamQuestionPickItem.InvalidScoreMessage));
            }
        }

        private sealed class JsonContext : HttpContextBase
        {
            public JsonContext(Stream stream)
            {
                Request = new JsonRequest(stream);
            }

            public override HttpRequestBase Request { get; }
        }

        private sealed class JsonRequest : HttpRequestBase
        {
            public JsonRequest(Stream stream)
            {
                InputStream = stream;
            }

            public override string ContentType => "application/json";
            public override Stream InputStream { get; }
        }

        [Test]
        public void ExamsWithoutPracticeKeepFreeScores()
        {
            var picked = new[] { (QuestionType.SingleChoice, 2m), (QuestionType.Matching, 0.5m) };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, null), Is.Null);
        }

        [Test]
        public void ManualExamNeedsSevenAutoAndThreePracticePoints()
        {
            var valid = new[] { (QuestionType.SingleChoice, 4m), (QuestionType.TrueFalseCluster, 3m), (QuestionType.CloudPractice, 3m) };
            Assert.That(ExamPracticeRules.ValidateMixedScore(valid, null), Is.Null);

            var invalid = new[] { (QuestionType.SingleChoice, 8m), (QuestionType.CloudPractice, 2m) };
            Assert.That(ExamPracticeRules.ValidateMixedScore(invalid, null), Does.Contain("8 điểm tự chấm").And.Contain("2 điểm thực hành"));
        }

        [Test]
        public void MixedExamPreservesSevenAndThreeWithFractionalQuestionScores()
        {
            var picked = Enumerable.Repeat((QuestionType.SingleChoice, 0.5m), 14)
                .Concat(Enumerable.Repeat((QuestionType.CloudPractice, 1.5m), 2)).ToArray();
            var matrix = new Dictionary<QuestionType, int> { [QuestionType.SingleChoice] = 14, [QuestionType.CloudPractice] = 2 };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, null), Is.Null);
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Is.Null);
            matrix[QuestionType.SingleChoice] = 13;
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Is.Not.Null);
        }

        [Test]
        public void OrderingQuestionsCountTowardTheSevenAutoGradedPoints()
        {
            var picked = new[] { (QuestionType.SingleChoice, 5m), (QuestionType.Ordering, 2m), (QuestionType.CloudPractice, 3m) };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, null), Is.Null);
        }

        [Test]
        public void MatrixExamChecksDrawCountTimesScore()
        {
            var picked = new[]
            {
                (QuestionType.SingleChoice, 1m), (QuestionType.SingleChoice, 1m), (QuestionType.SingleChoice, 1m),
                (QuestionType.Matching, 2m), (QuestionType.Matching, 2m),
                (QuestionType.CloudPractice, 1.5m), (QuestionType.CloudPractice, 1.5m), (QuestionType.CloudPractice, 1.5m)
            };
            var matrix = new Dictionary<QuestionType, int>
            {
                [QuestionType.SingleChoice] = 3, [QuestionType.Matching] = 2, [QuestionType.CloudPractice] = 2
            };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Is.Null);

            matrix[QuestionType.CloudPractice] = 1;
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Is.Not.Null);
        }

        [Test]
        public void MatrixExamRejectsMixedScoresWithinAType()
        {
            var picked = new[] { (QuestionType.SingleChoice, 3.5m), (QuestionType.SingleChoice, 3m), (QuestionType.CloudPractice, 3m) };
            var matrix = new Dictionary<QuestionType, int> { [QuestionType.SingleChoice] = 2, [QuestionType.CloudPractice] = 1 };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Does.Contain("cùng số điểm"));
        }

        [Test]
        public void MatrixWithoutPracticeDrawIsUnchanged()
        {
            var picked = new[] { (QuestionType.SingleChoice, 3.5m), (QuestionType.CloudPractice, 9m) };
            var matrix = new Dictionary<QuestionType, int> { [QuestionType.SingleChoice] = 1, [QuestionType.CloudPractice] = 0 };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, matrix), Is.Null);
        }

        [Test]
        public void MatrixWithOrderingAndPracticeNeedsSevenPlusThree()
        {
            Assert.That(ExamQuestionMatrix.TryParse("{\"1\":3,\"8\":2,\"7\":1}", out var counts), Is.True);
            var picked = new[]
            {
                (QuestionType.SingleChoice, 1m), (QuestionType.SingleChoice, 1m), (QuestionType.SingleChoice, 1m), (QuestionType.SingleChoice, 1m),
                (QuestionType.Ordering, 2m), (QuestionType.Ordering, 2m), (QuestionType.Ordering, 2m),
                (QuestionType.CloudPractice, 3m)
            };
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, counts), Is.Null);

            counts[QuestionType.Ordering] = 1;
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, counts), Does.Contain("5 điểm tự chấm"));
        }

        [Test]
        public void OrderingAndPracticeStrategiesAreBothRegistered()
        {
            var factory = new QuestionStrategyFactory();
            Assert.That(factory.GetStrategy(QuestionType.Ordering).SupportedType, Is.EqualTo(QuestionType.Ordering));
            Assert.That(factory.GetStrategy(QuestionType.CloudPractice).SupportedType, Is.EqualTo(QuestionType.CloudPractice));
        }

        [Test]
        public void MatrixAcceptsPracticeTypeButStillRejectsEssay()
        {
            Assert.That(ExamQuestionMatrix.TryParse("{\"1\":3,\"7\":1}", out var counts), Is.True);
            Assert.That(counts[QuestionType.CloudPractice], Is.EqualTo(1));
            Assert.That(ExamQuestionMatrix.TryParse("{\"6\":1}", out _), Is.False);
        }

        [TestCase("{\"appType\":1}", "{}", true)]
        [TestCase("{\"appType\":3,\"templateFileId\":\"1AbC_d-EfGh2345\"}", "{\"rubric\":\"Đủ 3 slide\"}", true)]
        [TestCase("{\"appType\":4}", "{}", true)]
        [TestCase("{\"appType\":4,\"templateFileId\":\"abc\"}", "{}", false)]
        [TestCase("{\"appType\":1,\"templateFileId\":\"../x\"}", "{}", false)]
        [TestCase("{\"appType\":9}", "{}", false)]
        [TestCase("{}", "{}", false)]
        public void PracticePayloadValidation(string options, string answerKey, bool expected)
        {
            Assert.That(new CloudPracticeQuestionHelper().ValidatePayload(options, answerKey).IsSuccess, Is.EqualTo(expected));
        }

        [Test]
        public void QuestionTemplateReplacementRejectsAStaleEditorWithoutBlockingManualIds()
        {
            Assert.That(TeacherExamManageService.IsStaleTemplateEdit("id:deleted-starter", "new-starter", "Mau.docx", true), Is.True);
            Assert.That(TeacherExamManageService.IsStaleTemplateEdit("id:new-starter", "new-starter", "Mau.docx", true), Is.False);
            Assert.That(TeacherExamManageService.IsStaleTemplateEdit(null, "new-starter", "Mau.docx", true), Is.True);
            Assert.That(TeacherExamManageService.IsStaleTemplateEdit(null, "manual-id", null, true), Is.False);
            Assert.That(TeacherExamManageService.IsStaleTemplateEdit("id:new-starter", null, null, true), Is.True);
        }

        [Test]
        public void OfficeUploadTakesPrecedenceOverAnInvalidManualLink()
        {
            var model = new QuestionUpsertViewModel { QuestionType = QuestionType.CloudPractice,
                OptionsJson = "{\"appType\":1,\"templateFileId\":\"https://drive.google.com/open?id=invalid\"}" };
            var strategy = new CloudPracticeQuestionHelper();
            string withoutUpload = TeacherExamManageService.OptionsForQuestionSave(model, false);
            string withUpload = TeacherExamManageService.OptionsForQuestionSave(model, true);

            Assert.That(strategy.ValidatePayload(withoutUpload, "{}").IsSuccess, Is.False);
            Assert.That(strategy.ValidatePayload(withUpload, "{}").IsSuccess, Is.True);
            Assert.That(strategy.ValidatePayload(withUpload, "{\"rubric\":").IsSuccess, Is.False);
        }

        [Test]
        public void ClientOptionsHideTemplateAndPracticeIsRegistered()
        {
            var helper = new CloudPracticeQuestionHelper();
            string client = helper.BuildClientOptionsJson("{\"appType\":2,\"templateFileId\":\"secretFile\"}", true);
            Assert.That(client, Does.Contain("\"appType\":2").And.Not.Contain("secretFile"));
            Assert.That(new QuestionStrategyFactory().GetStrategy(QuestionType.CloudPractice), Is.InstanceOf<CloudPracticeQuestionHelper>());
        }

        [Test]
        public void PracticeAnswersAreLeftForManualGradingInsteadOfZero()
        {
            var grade = new CloudPracticeQuestionHelper().Grade("{}", "{\"practice\":\"uploaded\"}", 3m, QuestionScoringRule.AllOrNothing);
            Assert.That(grade.IsSuccess, Is.True);
            Assert.That(grade.Data.RequiresManualGrading, Is.True);
            Assert.That(grade.Data.EarnedScore, Is.Zero);
        }

        [Test]
        public void ResultIsProvisionalUntilTeacherGradesPractice()
        {
            var attempt = MixedAttempt();
            var result = ExamWorkflowService.BuildAttemptResult(attempt);

            Assert.That(result.IsProvisional, Is.True);
            Assert.That(result.PendingManualCount, Is.EqualTo(1));
            Assert.That(result.PendingManualMaxScore, Is.EqualTo(3m));
            Assert.That(result.FullyCorrectCount, Is.EqualTo(1));
            Assert.That(result.QuestionReviews.Single(q => q.QuestionType == QuestionType.CloudPractice).IsPendingManualGrade, Is.True);
            Assert.That(result.MaxPossibleScore, Is.EqualTo(10m));
            Assert.That(result.ProvisionalMaxScore, Is.EqualTo(7m), "Điểm tạm tính hiển thị trên 7, không phải trên 10");
            var practiceReview = result.QuestionReviews.Single(q => q.QuestionType == QuestionType.CloudPractice);
            Assert.That(practiceReview.AnswerKeyJson, Is.Null, "Không gửi rubric cho học sinh");
            Assert.That(practiceReview.OptionsJson, Is.Null);

            var practice = attempt.Answers.Single(a => a.RequiresManualGrading);
            ExamWorkflowService.ApplyManualGrade(attempt, practice, 2.5m, "  Thiếu tiêu đề  ", 42, new DateTime(2026, 11, 25));

            Assert.That(attempt.TotalScore, Is.EqualTo(9.5m));
            Assert.That(practice.TeacherFeedback, Is.EqualTo("Thiếu tiêu đề"));
            Assert.That(practice.ManualGradedByUserId, Is.EqualTo(42));
            var graded = ExamWorkflowService.BuildAttemptResult(attempt);
            Assert.That(graded.IsProvisional, Is.False);
            Assert.That(graded.QuestionReviews.Single(q => q.QuestionType == QuestionType.CloudPractice).IsManuallyGraded, Is.True);
        }

        [Test]
        public void ArtifactSummaryIsAttachedToItsQuestion()
        {
            var artifacts = new List<ExamPracticeArtifactSummary>
            {
                new ExamPracticeArtifactSummary { QuestionId = 2, AppType = WorkspaceAppType.DrawIO, HasContent = true, ContentType = "image/png" }
            };
            var result = ExamWorkflowService.BuildAttemptResult(MixedAttempt(), null, artifacts);
            Assert.That(result.QuestionReviews.Single(q => q.QuestionId == 2).Artifact.HasContent, Is.True);
            Assert.That(result.QuestionReviews.Single(q => q.QuestionId == 1).Artifact, Is.Null);
        }

        [TestCase(0, true)]
        [TestCase(3, true)]
        [TestCase(2.25, true)]
        [TestCase(3.25, false)]
        [TestCase(-1, false)]
        [TestCase(1.125, true)]
        [TestCase(1.1251, false)]
        public void ManualScoreMustStayWithinQuestionMax(decimal score, bool valid)
        {
            Assert.That(ExamPracticeRules.ValidateManualScore(score, 3m) == null, Is.EqualTo(valid));
        }

        [Test]
        public void SevenThreeCheckRejectsTheoryTotalOneCentShort()
        {
            var picked = new[] { 2.33m, 2.33m, 2.33m }
                .Select(score => (QuestionType.SingleChoice, score))
                .Concat(new[] { (QuestionType.CloudPractice, 3m) });
            Assert.That(ExamPracticeRules.ValidateMixedScore(picked, null), Does.Contain("6.99 điểm tự chấm"));
        }

        [Test]
        public void CutoffBuffersLockCompletionAndLegacyEvidenceButNeverExceedsDeadlineGrace()
        {
            var expires = new DateTime(2026, 11, 25, 9, 0, 0);
            var submitted = expires.AddMinutes(-10);
            Assert.That(ExamPracticeRules.SubmissionCutoff(submitted, expires), Is.EqualTo(submitted.AddSeconds(30)));
            Assert.That(ExamPracticeRules.SubmissionCutoff(submitted, expires, submitted.AddSeconds(4)),
                Is.EqualTo(submitted.AddSeconds(34)));
            Assert.That(ExamPracticeRules.SubmissionCutoff(submitted, expires, capturedAt: submitted.AddSeconds(3)),
                Is.EqualTo(submitted.AddSeconds(33)));
            Assert.That(ExamPracticeRules.SubmissionCutoff(null, expires), Is.EqualTo(expires.AddSeconds(30)));
            Assert.That(ExamPracticeRules.SubmissionCutoff(expires.AddHours(2), expires), Is.EqualTo(expires.AddSeconds(30)));
            Assert.That(ExamPracticeRules.SubmissionCutoff(submitted, expires, expires.AddMinutes(2)),
                Is.EqualTo(expires.AddSeconds(30)));
        }

        [Test]
        public void DriveEditsAfterTheCutoffAreFlaggedForTheTeacher()
        {
            var cutoff = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Local);
            Assert.That(ExamPracticeRules.LateEditError(cutoff.ToUniversalTime(), cutoff), Is.Null);
            Assert.That(ExamPracticeRules.LateEditError(cutoff.AddMilliseconds(1).ToUniversalTime(), cutoff), Does.Contain("sau giờ nộp"));
            Assert.That(ExamPracticeRules.LateEditError(cutoff.AddMinutes(5).ToUniversalTime(), cutoff), Does.Contain("sau giờ nộp"));
            Assert.That(ExamPracticeRules.LateEditError(null, cutoff), Is.Not.Null);
        }

        [Test]
        public void OnlySchoolTeachersCanGradePractice()
        {
            Assert.That(ExamWorkflowService.CanGradePractice(new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }), Is.True);
            Assert.That(ExamWorkflowService.CanGradePractice(new UserSessionModel { Role = UserRole.Admin, SchoolId = 1 }), Is.False, "Quản trị trường chỉ xem thống kê");
            Assert.That(ExamWorkflowService.CanGradePractice(new UserSessionModel { Role = UserRole.Admin }), Is.False, "Quản trị hệ thống");
            Assert.That(ExamWorkflowService.CanGradePractice(new UserSessionModel { Role = UserRole.Student, SchoolId = 1 }), Is.False);
            Assert.That(ExamWorkflowService.CanGradePractice(null), Is.False);
        }

        [Test]
        public void SchoolAdminGradeRequestIsRejectedBeforeTouchingData()
        {
            var service = new ExamWorkflowService(new itexam_v2.Data.ItExamDbContext(), new DenyAuth(), new QuestionStrategyFactory());
            var input = new PracticeGradeInputModel { AttemptId = 1, QuestionId = 2, Score = 1m };
            var result = service.GradePracticeAnswerAsync(input, new UserSessionModel { Role = UserRole.Admin, SchoolId = 1 }).Result;
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Does.Contain("Chỉ giáo viên"));
        }

        [TestCase(UserRole.Admin, 1)]
        [TestCase(UserRole.Admin, null)]
        [TestCase(UserRole.Student, 1)]
        [TestCase(UserRole.Teacher, null)]
        public async System.Threading.Tasks.Task AttemptGradeRejectsUnqualifiedRoles(UserRole role, int? schoolId)
        {
            using (var db = new itexam_v2.Data.ItExamDbContext())
            {
                var service = new ExamWorkflowService(db, new DenyAuth(), new QuestionStrategyFactory());
                var result = await service.GradeAttemptAsync(new ExamAttemptGradeInputModel { AttemptId = 0, Score = "6.5" },
                    new UserSessionModel { Role = role, SchoolId = schoolId });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Does.Contain("Chỉ giáo viên"));
                var details = await service.GetAttemptPracticeGradeDetailsAsync(0, new UserSessionModel { Role = role, SchoolId = schoolId });
                Assert.That(details.IsSuccess, Is.False);
                Assert.That(details.Message, Is.EqualTo(result.Message));
            }
        }

        [Test]
        public void AttemptGradeScopeRequiresTheSameSchoolSubjectAndRecordedClass()
        {
            var attempts = new[]
            {
                ScopedAttempt(0, 1, 1, 2, 3),
                ScopedAttempt(1, 2, 1, 2, 3),
                ScopedAttempt(2, 1, 2, 2, 3),
                ScopedAttempt(3, 1, 1, 1, 3),
                ScopedAttempt(4, 1, 1, 2, 4),
                ScopedAttempt(5, 1, 1, 2, null),
                ScopedAttempt(6, 1, 1, 2, null)
            };
            var histories = new[] { new StudentClassHistory { StudentId = 6, ClassId = 3 } };
            var eligible = ExamWorkflowService.TeacherReviewableAttempts(attempts.AsQueryable(),
                histories.AsQueryable(), 1, new[] { new TeacherClassAssignment { SubjectId = 2, ClassId = 3 } }.AsQueryable());
            Assert.That(eligible.Select(a => a.Id), Is.EquivalentTo(new[] { 0, 5, 6 }));
        }

        [Test]
        public void ArchivedSecondaryClassKeepsExamHistorySeparateFromActiveTeachingScope()
        {
            var teacher = new UserSessionModel { UserId = 9, Role = UserRole.Teacher, SchoolId = 1, SubjectId = 1 };
            var archived = new SchoolClass { SchoolId = 1, IsActive = false };
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 2, ClassId = 3, SchoolClass = archived },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 2, ClassId = 4, SchoolClass = archived, IsActive = false },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 2, ClassId = 5, SchoolClass = new SchoolClass { SchoolId = 2 } },
                new TeacherClassAssignment { TeacherId = 10, SubjectId = 2, ClassId = 6, SchoolClass = archived }
            }.AsQueryable();
            var attempts = Enumerable.Range(3, 4).Select(c => ScopedAttempt(c, 1, 1, 2, c)).AsQueryable();
            var histories = Enumerable.Empty<StudentClassHistory>().AsQueryable();

            Assert.That(AccessScopeService.TeachingSubjectIds(assignments, teacher, 1), Is.EqualTo(new[] { 1 }));
            Assert.That(AccessScopeService.TeachingAssignments(assignments, teacher, 1, includeArchivedClasses: true), Is.Empty);
            Assert.That(ExamWorkflowService.TeacherReviewableAttempts(attempts, histories, 1,
                AccessScopeService.HistoricalTeachingAssignments(assignments, teacher)).Select(a => a.Id),
                Is.EqualTo(new[] { 3 }));
        }

        [Test]
        public void SecondarySubjectResultsRequireAnAssignmentInThatSubjectAndClass()
        {
            var teacher = new UserSessionModel { UserId = 9, Role = UserRole.Teacher, SchoolId = 1, SubjectId = 1 };
            var schoolClass = new SchoolClass { SchoolId = 1 };
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 1, ClassId = 3, SchoolClass = schoolClass },
                new TeacherClassAssignment { TeacherId = 9, SubjectId = 2, ClassId = 4, SchoolClass = schoolClass }
            }.AsQueryable();
            var attempts = new[]
            {
                ScopedAttempt(0, 1, 1, 1, 3),
                ScopedAttempt(1, 1, 1, 1, 4),
                ScopedAttempt(2, 1, 1, 2, 3),
                ScopedAttempt(3, 1, 1, 2, 4),
                ScopedAttempt(4, 1, 1, 3, 4)
            }.AsQueryable();
            var scoped = AccessScopeService.TeachingAssignments(assignments, teacher, 1, includeArchivedClasses: true);

            Assert.That(ExamWorkflowService.TeacherReviewableAttempts(attempts,
                Enumerable.Empty<StudentClassHistory>().AsQueryable(), 1, scoped).Select(a => a.Id),
                Is.EquivalentTo(new[] { 0, 3 }));
        }

        [TestCase("6.5")]
        [TestCase("6,5")]
        public void AttemptGradeParsesBothDecimalSeparatorsUnderVietnameseCulture(string input)
        {
            var original = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("vi-VN");
                Assert.That(ExamWorkflowService.TryParseGradeScore(input, out decimal score), Is.True);
                Assert.That(score, Is.EqualTo(6.5m));
                Assert.That(ExamWorkflowService.TryParseGradeScore("1.000,50", out _), Is.False);
                Assert.That(ExamWorkflowService.TryParseGradeScore("", out _), Is.False);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = original;
            }
        }

        [TestCase(ExamAttemptStatus.Submitted)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted)]
        public void AttemptGradeKeepsQuestionScoresAndRemainsOfficialWhenAQuestionIsRegraded(ExamAttemptStatus status)
        {
            var attempt = MixedAttempt();
            attempt.Status = status;
            var now = new DateTime(2026, 12, 5);
            var practice = attempt.Answers.Single(a => a.RequiresManualGrading);
            ExamWorkflowService.ApplyManualGrade(attempt, practice, 2.5m, "Nhận xét câu thực hành", 42, now);
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, "  Nhận xét toàn bài  ", 42, now), Is.Null);
            Assert.That(attempt.TeacherGradedByUserId, Is.EqualTo(42));
            Assert.That(attempt.TeacherGradedAt, Is.EqualTo(now));
            Assert.That(practice.EarnedScore, Is.EqualTo(2.5m));

            ExamWorkflowService.ApplyManualGrade(attempt, practice, 3m, null, 42, now);
            var student = new UserSessionModel { Role = UserRole.Student };
            var result = ExamWorkflowService.BuildAttemptResult(attempt, student);
            Assert.That(result.TotalScore, Is.EqualTo(6.5m));
            Assert.That(result.TeacherGradedAt, Is.EqualTo(now));
            Assert.That(result.TeacherFeedback, Is.EqualTo("Nhận xét toàn bài"));

            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 0m, " ", 43, now), Is.Null);
            Assert.That(attempt.TotalScore, Is.Zero);
            Assert.That(attempt.TeacherFeedback, Is.Null);
            Assert.That(attempt.TeacherGradedByUserId, Is.EqualTo(43));
        }

        [Test]
        public void AttemptGradeRejectsInProgressPendingAndInvalidGradesWithoutChangingTotal()
        {
            var attempt = MixedAttempt();
            var now = new DateTime(2026, 12, 5);
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, null, 42, now), Is.Not.Null);
            attempt.Status = ExamAttemptStatus.Submitted;
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, null, 42, now), Is.Not.Null);
            attempt.Answers.Single(a => a.RequiresManualGrading).ManualGradedAt = now;
            foreach (decimal score in new[] { -1m, 10.01m, 6.5011m })
                Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, score, null, 42, now), Is.Not.Null);
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, new string('x', 1001), 42, now), Is.Not.Null);
            Assert.That(attempt.TotalScore, Is.EqualTo(7m));
            Assert.That(attempt.TeacherGradedAt, Is.Null);
        }

        [Test]
        public void AttemptGradeEndpointRequiresVerifiedTeacherAndAntiforgery()
        {
            var method = typeof(itexam_v2.Controllers.ExamController).GetMethod("GradeAttempt");
            var auth = method.GetCustomAttributes(typeof(itexam_v2.Filters.CustomAuthAttribute), false)
                .Cast<itexam_v2.Filters.CustomAuthAttribute>().Single();
            var roles = (UserRole[])typeof(itexam_v2.Filters.CustomAuthAttribute)
                .GetField("_allowedRoles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(auth);
            Assert.That(roles, Is.EquivalentTo(new[] { UserRole.Teacher }));
            Assert.That(auth.VerifyWithDatabase, Is.True);
            Assert.That(method.IsDefined(typeof(System.Web.Mvc.HttpPostAttribute), false), Is.True);
            Assert.That(method.IsDefined(typeof(System.Web.Mvc.ValidateAntiForgeryTokenAttribute), false), Is.True);
        }

        [Test]
        public void VoidAttemptEndpointRequiresVerifiedTeacherAndAntiforgery()
        {
            var method = typeof(itexam_v2.Controllers.ExamController).GetMethod("VoidAttempt");
            var auth = method.GetCustomAttributes(typeof(itexam_v2.Filters.CustomAuthAttribute), false)
                .Cast<itexam_v2.Filters.CustomAuthAttribute>().Single();
            var roles = (UserRole[])typeof(itexam_v2.Filters.CustomAuthAttribute)
                .GetField("_allowedRoles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(auth);
            Assert.That(roles, Is.EquivalentTo(new[] { UserRole.Teacher }));
            Assert.That(auth.VerifyWithDatabase, Is.True);
            Assert.That(method.IsDefined(typeof(System.Web.Mvc.HttpPostAttribute), false), Is.True);
            Assert.That(method.IsDefined(typeof(System.Web.Mvc.ValidateAntiForgeryTokenAttribute), false), Is.True);
        }

        [TestCase(UserRole.Admin, 1)]
        [TestCase(UserRole.Admin, null)]
        [TestCase(UserRole.Student, 1)]
        [TestCase(UserRole.Teacher, null)]
        public async System.Threading.Tasks.Task VoidAttemptRejectsUnqualifiedRoles(UserRole role, int? schoolId)
        {
            using (var db = new itexam_v2.Data.ItExamDbContext())
            {
                var service = new ExamWorkflowService(db, new DenyAuth(), new QuestionStrategyFactory());
                var result = await service.VoidAttemptAsync(new VoidExamAttemptInputModel { AttemptId = 0 },
                    new UserSessionModel { Role = role, SchoolId = schoolId });
                Assert.That(result.IsSuccess, Is.False);
                Assert.That(result.Message, Does.Contain("Chỉ giáo viên"));
            }
        }

        [TestCase(ExamAttemptStatus.Submitted)]
        [TestCase(ExamAttemptStatus.TimeoutSubmitted)]
        public void VoidKeepsHistoryAndRestoresOneAttempt(ExamAttemptStatus status)
        {
            var now = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
            var student = new UserSessionModel { UserId = 7, Role = UserRole.Student };
            var latest = new ExamAttempt { Id = 0, StudentId = 7, Status = status, TotalScore = 9, SubmitTime = now };
            var older = new ExamAttempt { Id = 1, StudentId = 7, Status = ExamAttemptStatus.Submitted, TotalScore = 4, SubmitTime = now.AddDays(-1) };
            var doing = new ExamAttempt { Id = 2, StudentId = 7, Status = ExamAttemptStatus.Doing };
            var attempts = new[] { latest, older, doing }.AsQueryable();
            Assert.That(ExamWorkflowService.CountedAttempts(attempts).Count(), Is.EqualTo(2));
            Assert.That(ExamWorkflowService.ApplyAttemptVoid(doing, null, 42, now), Is.Not.Null);
            Assert.That(ExamWorkflowService.ApplyAttemptVoid(latest, "  Mạng kém  ", 42, now), Is.Null);
            Assert.That(ExamWorkflowService.ApplyAttemptVoid(latest, "new reason", 99, now.AddHours(1)), Is.Not.Null);
            Assert.That(latest.VoidedByUserId, Is.EqualTo(42));
            Assert.That(latest.VoidedAtUtc, Is.EqualTo(now));
            Assert.That(latest.VoidReason, Is.EqualTo("Mạng kém"));
            Assert.That(latest.Status, Is.EqualTo(status));
            Assert.That(latest.TotalScore, Is.EqualTo(9m));
            Assert.That(ExamWorkflowService.BuildAttemptResult(latest).VoidedAtUtc, Is.EqualTo(now));
            Assert.That(ExamWorkflowService.CountedAttempts(attempts).ToList(), Is.EqualTo(new[] { older }));
            Assert.That(ExamWorkflowService.StudentFinalizedAttempts(attempts, student).ToList(), Is.EqualTo(new[] { older }));
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(latest, 2, null, 42, now), Does.Contain("đã hủy"));
            Assert.That(ExamWorkflowService.TryApplyPracticeGrade(latest, null, null, new PracticeGradeInputModel(),
                42, now), Does.Contain("đã hủy"));
            Assert.That(latest.TotalScore, Is.EqualTo(9m));
        }

        [Test]
        public void RosterAndExportUseLatestUnvoidedScore()
        {
            var now = DateTime.UtcNow;
            var voided = new DashboardService.ClassExamAttempt
            {
                Id = 1, Status = ExamAttemptStatus.TimeoutSubmitted, TotalScore = 9m, SubmitTime = now, VoidedAtUtc = now
            };
            var valid = new DashboardService.ClassExamAttempt
            {
                Id = 0, Status = ExamAttemptStatus.Submitted, TotalScore = 4m, SubmitTime = now.AddDays(-1), HasPracticeQuestions = true
            };
            var row = DashboardService.BuildExamRosterResult(new[] { voided, valid }, true, false);
            Assert.That(row.AttemptId, Is.EqualTo(0));
            Assert.That(row.CanVoidAttempt, Is.True);
            Assert.That(row.HasPracticeQuestions, Is.True);
            Assert.That(row.VoidedAttemptIds, Is.EqualTo(new[] { 1 }));
            Assert.That(ExamResultsWorkbook.ToRow(row, null).TotalScore, Is.EqualTo(4m));

            row = DashboardService.BuildExamRosterResult(new[] { voided }, true, false);
            Assert.That(row.StatusCode, Is.EqualTo("NotStarted"));
            Assert.That(row.AttemptId, Is.Null);
            Assert.That(row.CanVoidAttempt, Is.False);
            Assert.That(row.HasPracticeQuestions, Is.False);
            Assert.That(ExamResultsWorkbook.ToRow(row, null).TotalScore, Is.Null);

            row = DashboardService.BuildExamRosterResult(new[] { voided, valid }, false, false);
            Assert.That(row.CanVoidAttempt, Is.False);
            Assert.That(row.VoidedAttemptIds, Is.Empty);
        }

        [Test]
        public void ReadOnlyRosterIncludesVoidedAttemptsWithoutGrantingManagement()
        {
            var now = DateTime.UtcNow;
            var attempts = new[]
            {
                new DashboardService.ClassExamAttempt
                {
                    Id = 3, Status = ExamAttemptStatus.TimeoutSubmitted, VoidedAtUtc = now, SubmitTime = now
                },
                new DashboardService.ClassExamAttempt
                {
                    Id = 4, Status = ExamAttemptStatus.Submitted, HasPracticeQuestions = true, SubmitTime = now.AddDays(-1)
                }
            };

            var row = DashboardService.BuildExamRosterResult(attempts, false, false, canViewVoidedAttempts: true);
            Assert.That(row.VoidedAttemptIds, Is.EqualTo(new[] { 3 }));
            Assert.That(row.AttemptId, Is.EqualTo(4));
            Assert.That(row.CanVoidAttempt, Is.False);
            Assert.That(row.HasPracticeQuestions, Is.False);
        }

        [Test]
        public void ReadOnlyRosterExcludesVoidedAttemptsTheTeacherCannotReview()
        {
            var attempts = new[]
            {
                ScopedAttempt(1, 1, 1, 2, 3),
                ScopedAttempt(2, 1, 2, 2, 3),
                ScopedAttempt(3, 1, 2, 2, 3),
                ScopedAttempt(4, 1, 1, 2, 3)
            };
            attempts[0].VoidedAtUtc = attempts[1].VoidedAtUtc = attempts[3].VoidedAtUtc = DateTime.UtcNow;
            attempts[3].Status = ExamAttemptStatus.Doing;
            var assignments = new[] { new TeacherClassAssignment { ClassId = 3, SubjectId = 2 } }.AsQueryable();
            var histories = new[] { new StudentClassHistory { ClassId = 3, StudentId = 2, SchoolId = 1 } }.AsQueryable();

            var eligible = DashboardService.ReadOnlyExamRosterAttempts(attempts.AsQueryable(), histories, 1, assignments);

            Assert.That(eligible.Select(a => a.Id), Is.EqualTo(new[] { 1, 3 }));
        }

        [Test]
        public void AttemptPracticeGradeDetailsRequiresVerifiedTeacher()
        {
            var method = typeof(itexam_v2.Controllers.ExamController).GetMethod("AttemptPracticeGradeDetails");
            var auth = method.GetCustomAttributes(typeof(itexam_v2.Filters.CustomAuthAttribute), false)
                .Cast<itexam_v2.Filters.CustomAuthAttribute>().Single();
            var roles = (UserRole[])typeof(itexam_v2.Filters.CustomAuthAttribute)
                .GetField("_allowedRoles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(auth);
            Assert.That(roles, Is.EquivalentTo(new[] { UserRole.Teacher }));
            Assert.That(auth.VerifyWithDatabase, Is.True);
            Assert.That(method.IsDefined(typeof(System.Web.Mvc.HttpGetAttribute), false), Is.True);
        }

        [Test]
        public void WholeAttemptGradeStillRequiresKnownMaxAndNoPendingPractice()
        {
            var attempt = MixedAttempt();
            attempt.Status = ExamAttemptStatus.Submitted;
            var now = new DateTime(2026, 12, 5);
            string pending = ExamWorkflowService.AttemptGradeBlockReason(true, 10m);
            Assert.That(pending, Does.Contain("câu thực hành"));
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, null, 42, now), Is.EqualTo(pending));

            var practice = attempt.Answers.Single(a => a.RequiresManualGrading);
            practice.ManualGradedAt = now;
            practice.MaxScoreAtStart = null;
            string unknownMax = ExamWorkflowService.AttemptGradeBlockReason(false, null);
            Assert.That(unknownMax, Does.Contain("điểm tối đa"));
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.5m, null, 42, now), Is.EqualTo(unknownMax));
            Assert.That(ExamWorkflowService.AttemptGradeBlockReason(false, 10m), Is.Null);
            Assert.That(ExamWorkflowService.CapAttemptGradeMax(1050m), Is.EqualTo(999.999m));
            practice.MaxScoreAtStart = 3m;
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.1251m, null, 42, now), Is.Not.Null);
            Assert.That(ExamWorkflowService.ApplyAttemptGrade(attempt, 6.125m, null, 42, now), Is.Null);
            Assert.That(attempt.TotalScore, Is.EqualTo(6.125m));
        }

        [Test]
        public void ExamAnswerScoresSumExactlyToTheThousandth()
        {
            var attempt = MixedAttempt();
            var practice = attempt.Answers.Single(a => a.RequiresManualGrading);
            var objective = attempt.Answers.Single(a => !a.RequiresManualGrading);
            objective.EarnedScore = 0.125m;
            ExamWorkflowService.ApplyManualGrade(attempt, practice, 0.125m, null, 42, new DateTime(2026, 12, 5));

            Assert.That(practice.EarnedScore, Is.EqualTo(0.125m));
            Assert.That(attempt.TotalScore, Is.EqualTo(0.250m));
            Assert.That(ExamPracticeRules.TotalScore(Enumerable.Repeat(objective, 7).Concat(new[] { practice })), Is.EqualTo(1m));
        }

        [Test]
        public void ExamRosterPracticeDetectionUsesTheAttemptQuestionsNotTheCurrentExamPool()
        {
            var practice = new Question { QuestionType = QuestionType.CloudPractice };
            var objective = new Question { QuestionType = QuestionType.SingleChoice };
            var answers = new[]
            {
                new ExamAttemptAnswer { AttemptId = 0, QuestionTypeAtStart = QuestionType.CloudPractice, Question = objective },
                new ExamAttemptAnswer { AttemptId = 1, QuestionTypeAtStart = QuestionType.SingleChoice, Question = practice },
                new ExamAttemptAnswer { AttemptId = 2, Question = practice },
                new ExamAttemptAnswer { AttemptId = 3, Question = objective },
                new ExamAttemptAnswer { AttemptId = 4, RequiresManualGrading = true }
            };
            var practiceAttemptIds = ExamPracticeRules.PracticeAnswers(answers.AsQueryable()).Select(a => a.AttemptId);
            Assert.That(practiceAttemptIds, Is.EquivalentTo(new[] { 0, 2, 4 }));
        }

        [Test]
        public void PracticeGradePopupShowsOnlyPracticeQuestionsAndSharesSaveRestrictions()
        {
            var unverified = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleDocs,
                HasDriveFile = true,
                HasPrivateDriveFile = true
            };
            var verified = new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleSlides,
                HasDriveFile = true,
                HasPrivateDriveFile = true,
                DriveLockedAt = DateTime.Now,
                DriveVerifiedAtUtc = DateTime.UtcNow
            };
            var answer = new ExamAttemptAnswer { RequiresManualGrading = true, MaxScoreAtStart = 2m };
            var questions = ExamWorkflowService.BuildPracticeGradeQuestions(new[]
            {
                new ExamQuestionReviewViewModel { QuestionId = 3, QuestionType = QuestionType.SingleChoice },
                new ExamQuestionReviewViewModel { QuestionId = 0, DisplayOrder = 2, QuestionType = QuestionType.CloudPractice,
                    RequiresManualGrading = true, ContentHtml = "<p>Làm &amp; nộp</p>", Artifact = unverified, MaxScore = 2m },
                new ExamQuestionReviewViewModel { QuestionId = 1, DisplayOrder = 3, QuestionType = QuestionType.CloudPractice,
                    RequiresManualGrading = true, Artifact = verified, MaxScore = 2m, IsManuallyGraded = true,
                    EarnedScore = 0m, TeacherFeedback = "Nhận xét" },
                new ExamQuestionReviewViewModel { QuestionId = 2, DisplayOrder = 4, QuestionType = QuestionType.CloudPractice,
                    RequiresManualGrading = true, Artifact = new ExamPracticeArtifactSummary
                    { AppType = WorkspaceAppType.DrawIO, HasContent = true } }
            });
            Assert.That(questions.Select(q => q.QuestionId), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(questions[0].Title, Is.EqualTo("Làm & nộp"));
            Assert.That(questions[0].DisplayOrder, Is.EqualTo(2));
            Assert.That(questions[0].Score, Is.Null);
            Assert.That(questions[0].HasVerifiedOriginal, Is.False);
            Assert.That(questions[0].BlockReason, Is.EqualTo(ExamPracticeRules.ValidatePracticeGrade(answer, unverified, 1m)));
            Assert.That(questions[1].Score, Is.EqualTo(0m));
            Assert.That(questions[1].TeacherFeedback, Is.EqualTo("Nhận xét"));
            Assert.That(questions[1].HasVerifiedOriginal, Is.True);
            Assert.That(questions[1].BlockReason, Is.Null);
            Assert.That(questions[2].HasDrawing, Is.True);
            Assert.That(questions[2].BlockReason, Does.Contain("điểm tối đa"));
        }

        private static ExamAttempt ScopedAttempt(int id, int examSchool, int studentSchool, int subject, int? classId)
        {
            return new ExamAttempt
            {
                Id = id, Exam = new Exam { SchoolId = examSchool, SubjectId = subject },
                StudentId = id, Student = new AppUser { SchoolId = studentSchool, ClassId = id == 5 || id == 4 ? 3 : 4, Role = UserRole.Student },
                ClassId = classId, Status = ExamAttemptStatus.Submitted
            };
        }

        [Test]
        public void SchoolAdminCannotReadPracticeArtifactsEvenByDirectLink()
        {
            var service = new ExamWorkflowService(new itexam_v2.Data.ItExamDbContext(), new DenyAuth(), new QuestionStrategyFactory());
            var result = service.GetPracticeArtifactAsync(1, 2, new UserSessionModel { Role = UserRole.Admin, SchoolId = 1 }).Result;
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Is.EqualTo(ExamWorkflowService.SchoolAdminPracticeMessage));
            Assert.That(ExamWorkflowService.IsSchoolAdmin(new UserSessionModel { Role = UserRole.Admin, SchoolId = 1 }), Is.True);
            Assert.That(ExamWorkflowService.IsSchoolAdmin(new UserSessionModel { Role = UserRole.Teacher, SchoolId = 1 }), Is.False);
            Assert.That(ExamWorkflowService.IsSchoolAdmin(new UserSessionModel { Role = UserRole.Student, SchoolId = 1 }), Is.False);
        }

        [Test]
        public void ExpirySweepWaitsForTheAnswerGracePeriod()
        {
            var expires = new DateTime(2026, 11, 25, 9, 0, 0);
            var attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing, ExpiresAt = expires };
            Assert.That(ExamWorkflowService.CanSweepExpired(attempt, expires.AddSeconds(10)), Is.False);
            Assert.That(ExamWorkflowService.CanSweepExpired(attempt, expires.AddSeconds(30)), Is.False);
            Assert.That(ExamWorkflowService.CanSweepExpired(attempt, expires.AddSeconds(31)), Is.True);
            attempt.Status = ExamAttemptStatus.Submitted;
            Assert.That(ExamWorkflowService.CanSweepExpired(attempt, expires.AddMinutes(5)), Is.False);
        }

        [Test]
        public void GradingRefusesDriveWorkWithoutVerifiedOnTimeCopy()
        {
            var answer = new ExamAttemptAnswer { RequiresManualGrading = true, MaxScoreAtStart = 3m };
            var captured = new DateTime(2026, 11, 25, 9, 0, 0);
            Func<string, bool, DateTime?, ExamPracticeArtifactSummary> drive = (error, content, at) => new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.GoogleDocs, HasDriveFile = true, HasContent = content, CapturedAt = at,
                CaptureError = error, HasPrivateDriveFile = true, DriveVerifiedAtUtc = at, DriveLockedAt = at
            };

            foreach (var unverified in new[]
            {
                drive("Tệp bị sửa lúc 09:05:00, sau giờ nộp 09:00:00.", true, captured),
                drive("Không xác minh được thời điểm sửa cuối của tệp.", true, captured),
                drive("Không thu được bài làm: timeout", false, null),
                drive(null, false, null)
            })
            {
                Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, unverified, 0m), Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
                Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, unverified, 2m), Is.EqualTo(ExamPracticeRules.NoVerifiedCopyMessage));
            }
            Assert.That(ExamPracticeRules.IsPendingManualGrade(answer), Is.True, "Điểm vẫn chờ, không tự tính 0");

            Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, drive(null, true, captured), 2m), Is.Null);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, new ExamPracticeArtifactSummary
            {
                AppType = WorkspaceAppType.DrawIO, HasContent = true, ContentType = "image/png"
            }, 2m), Is.Null);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, null, 0m), Is.Null, "Học sinh không mở bài làm");
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(answer, drive(null, true, captured), 3.5m), Is.Not.Null);
            Assert.That(ExamPracticeRules.ValidatePracticeGrade(new ExamAttemptAnswer(), null, 1m), Is.Not.Null);
        }

        [Test]
        public void LateEditWarningsDoNotPointToInaccessibleDriveHistory()
        {
            var cutoff = new DateTime(2026, 11, 25, 9, 0, 0, DateTimeKind.Local);
            Assert.That(ExamPracticeRules.LateEditError(cutoff.AddMinutes(5).ToUniversalTime(), cutoff), Does.Not.Contain("lịch sử"));
            Assert.That(ExamPracticeRules.LateEditError(null, cutoff), Does.Not.Contain("lịch sử"));
        }

        [Test]
        public void GradingEndpointAllowsOnlyTheTeacherRole()
        {
            var auth = typeof(itexam_v2.Controllers.ExamController).GetMethod("GradePracticeAnswer")
                .GetCustomAttributes(typeof(itexam_v2.Filters.CustomAuthAttribute), false)
                .Cast<itexam_v2.Filters.CustomAuthAttribute>().Single();
            var roles = (UserRole[])typeof(itexam_v2.Filters.CustomAuthAttribute)
                .GetField("_allowedRoles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(auth);
            Assert.That(roles, Is.EquivalentTo(new[] { UserRole.Teacher }));
        }

        [Test]
        public void OnlyRealPngFilesAreAccepted()
        {
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D };
            Assert.That(ExamPracticeRules.IsPng(png), Is.True);
            Assert.That(ExamPracticeRules.IsPng(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0 }), Is.False);
            Assert.That(ExamPracticeRules.IsPng(png.Concat(new byte[ExamPracticeRules.MaxImageBytes]).ToArray()), Is.False);
            Assert.That(ExamPracticeRules.IsPng(null), Is.False);
        }

        [TestCase(WorkspaceAppType.GoogleDocs, CloudNativeDocType.Document)]
        [TestCase(WorkspaceAppType.GoogleSheets, CloudNativeDocType.Spreadsheet)]
        [TestCase(WorkspaceAppType.GoogleSlides, CloudNativeDocType.Presentation)]
        public void ExamPracticeCreatesTheMatchingGoogleFileType(WorkspaceAppType app, CloudNativeDocType expected)
        {
            Assert.That(ExamPracticeRules.DocTypeFor(app), Is.EqualTo(expected));
        }

        private static ExamAttempt MixedAttempt()
        {
            var answers = new List<ExamAttemptAnswer>
            {
                new ExamAttemptAnswer
                {
                    QuestionId = 1, Question = new Question { Id = 1, QuestionType = QuestionType.SingleChoice },
                    MaxScoreAtStart = 7m, EarnedScore = 7m, IsCorrect = true
                },
                new ExamAttemptAnswer
                {
                    QuestionId = 2, Question = new Question { Id = 2, QuestionType = QuestionType.CloudPractice },
                    MaxScoreAtStart = 3m, RequiresManualGrading = true
                }
            };
            return new ExamAttempt { Exam = new Exam { AllowStudentViewResult = true }, Answers = answers, TotalScore = 7m };
        }
    }

    internal class DenyAuth : itexam_v2.Services.Auth.IAuthVerificationService
    {
        public System.Threading.Tasks.Task<itexam_v2.Common.Models.model_Result<UserSessionModel>> VerifyActiveSessionAsync(
            bool forceDbCheck = true, bool requireCompletedProfile = true)
        {
            throw new InvalidOperationException("Không được chạm tới phiên đăng nhập");
        }
    }
}
