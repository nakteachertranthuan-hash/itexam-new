using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PracticeInstructionFileTests
    {
        [Test]
        public async Task ConcurrentPdfReadersShareOneDownloadAndGetIndependentReadOnlyStreams()
        {
            var cache = new PracticeInstructionPdfCache(10, TimeSpan.FromMinutes(5));
            var download = new TaskCompletionSource<byte[]>();
            int downloads = 0;
            var pending = Enumerable.Range(0, 100).Select(_ => cache.OpenAsync("file", () =>
            {
                downloads++;
                return download.Task;
            })).ToArray();

            download.SetResult(new byte[] { 1, 2 });
            var streams = await Task.WhenAll(pending);
            try
            {
                Assert.That(downloads, Is.EqualTo(1));
                Assert.That(streams.Distinct().Count(), Is.EqualTo(100));
                foreach (var stream in streams)
                {
                    Assert.That(stream.CanWrite, Is.False);
                    Assert.That(stream.ReadByte(), Is.EqualTo(1));
                    Assert.That(stream.ReadByte(), Is.EqualTo(2));
                }
            }
            finally
            {
                foreach (var stream in streams) stream.Dispose();
            }
        }

        [Test]
        public async Task PdfCacheUsesTheReplacementIdAndExpiresOldBytes()
        {
            var now = DateTime.UtcNow;
            var cache = new PracticeInstructionPdfCache(10, TimeSpan.FromMinutes(5), () => now);
            Task<Stream> Open(string id, byte content) => cache.OpenAsync(id, () => Task.FromResult(new[] { content }));

            using (var original = await Open("old", 1))
            using (var replacement = await Open("new", 2))
            using (var cached = await Open("new", 3))
            {
                Assert.That(original.ReadByte(), Is.EqualTo(1));
                Assert.That(replacement.ReadByte(), Is.EqualTo(2));
                Assert.That(cached.ReadByte(), Is.EqualTo(2));
            }

            now = now.AddMinutes(5);
            using (var refreshed = await Open("new", 3))
                Assert.That(refreshed.ReadByte(), Is.EqualTo(3));
        }

        [Test]
        public async Task PdfCacheEvictsWithinTheByteBudgetAndDoesNotStoreOversizedFiles()
        {
            var cache = new PracticeInstructionPdfCache(3, TimeSpan.FromMinutes(5));
            Task<Stream> Open(string id, params byte[] content) => cache.OpenAsync(id, () => Task.FromResult(content));

            using (await Open("first", 1, 1)) { }
            using (await Open("second", 2, 2)) { }
            using (var first = await Open("first", 3, 3))
                Assert.That(first.ReadByte(), Is.EqualTo(3));
            using (await Open("large", 4, 4, 4, 4)) { }
            using (var large = await Open("large", 5, 5, 5, 5))
                Assert.That(large.ReadByte(), Is.EqualTo(5));
        }

        [Test]
        public async Task PdfDownloadFailureDoesNotPoisonTheCache()
        {
            var cache = new PracticeInstructionPdfCache(10, TimeSpan.FromMinutes(5));
            Assert.ThrowsAsync<IOException>(() => cache.OpenAsync("file", () => Task.FromException<byte[]>(new IOException())));

            using (var retry = await cache.OpenAsync("file", () => Task.FromResult(new byte[] { 7 })))
                Assert.That(retry.ReadByte(), Is.EqualTo(7));
        }

        [TestCase("docx", "word/document.xml", "wordprocessingml.document", "document")]
        [TestCase("xlsx", "xl/workbook.xml", "spreadsheetml.sheet", "spreadsheet")]
        [TestCase("pptx", "ppt/presentation.xml", "presentationml.presentation", "presentation")]
        public void OfficePackageMatchesExtensionAndSelectsCorrectConversion(string extension, string part, string type, string conversion)
        {
            using (var office = OfficePackage(part, type))
            {
                var upload = PracticeInstructionUpload.Read(@"C:\fakepath\De." + extension.ToUpperInvariant(), office);
                Assert.That(upload.FileName, Is.EqualTo("De." + extension));
                Assert.That(upload.PdfName(17), Is.EqualTo("[p17] De.pdf"));
                Assert.That(upload.ConversionMimeType, Is.EqualTo("application/vnd.google-apps." + conversion));
                office.Position = 0;
                Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.pdf", office));
                office.Position = 0;
                Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read(
                    extension == "docx" ? "De.pptx" : "De.docx", office));
            }
        }

        [Test]
        public void StarterTemplateRejectsPdfWrongApplicationSpoofedContentAndOversize()
        {
            var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF"));
            Assert.That(Assert.Throws<InvalidDataException>(() => PracticeTemplateFiles.Read(WorkspaceAppType.GoogleDocs, "De.pdf", pdf)).Message,
                Does.Contain("Không hỗ trợ PDF"));
            Assert.That(Assert.Throws<InvalidDataException>(() => PracticeTemplateFiles.Read(WorkspaceAppType.GoogleSlides, "De.docx", pdf)).Message,
                Does.Contain(".pptx"));
            Assert.Throws<InvalidDataException>(() => PracticeTemplateFiles.Read(WorkspaceAppType.GoogleDocs, "De.docx", pdf));
            Assert.Throws<InvalidDataException>(() => PracticeTemplateFiles.Read(WorkspaceAppType.DrawIO, "De.docx", pdf));
            Assert.That(Assert.Throws<InvalidDataException>(() => PracticeTemplateFiles.Read(WorkspaceAppType.GoogleDocs, "De.docx",
                new MemoryStream(new byte[PracticeInstructionUpload.MaxBytes + 1]))).Message, Is.EqualTo(PracticeTemplateFiles.TooLarge));
        }

        [Test]
        public async Task TemplateCleanupDoesNotTouchManualDriveIds()
        {
            var deleted = new List<string>();
            Func<string, Task> delete = id => { deleted.Add(id); return Task.CompletedTask; };
            await PracticeInstructionFileChanges.DeleteAsync(PracticeTemplateFiles.OwnedId("manual-id", null), delete);
            await PracticeInstructionFileChanges.DeleteAsync(PracticeTemplateFiles.OwnedId("uploaded-id", "Mau.docx"), delete);
            Assert.That(deleted, Is.EqualTo(new[] { "uploaded-id" }));
        }

        [Test]
        public void StarterCleanupFindsReferencesFromOtherTopicsQuestionsAndActiveAttempts()
        {
            const string id = "shared-starter-id";
            const string options = "{\"appType\":1,\"templateFileId\":\"shared-starter-id\"}";
            const string escapedOptions = "{\"appType\":1,\"templateFileId\":\"\\u0073hared-starter-id\"}";
            const string unrelated = "{\"appType\":1,\"templateFileId\":\"another-id\",\"note\":\"shared-starter-id\"}";
            var questions = new[] { new Question { Id = 22, QuestionType = QuestionType.CloudPractice, OptionsJson = options },
                new Question { Id = 23, QuestionType = QuestionType.CloudPractice, OptionsJson = unrelated } };
            var answers = new[]
            {
                new ExamAttemptAnswer { QuestionId = 33, QuestionTypeAtStart = QuestionType.CloudPractice,
                    OptionsJsonAtStart = escapedOptions, Attempt = new ExamAttempt { Status = ExamAttemptStatus.Doing } },
                new ExamAttemptAnswer { QuestionId = 44, QuestionTypeAtStart = QuestionType.CloudPractice,
                    OptionsJsonAtStart = options, Attempt = new ExamAttempt { Status = ExamAttemptStatus.Submitted } }
            };
            var topics = new[] { new PracticeTopic { Id = 55, TemplateFileId = id } };

            Assert.That(PracticeTemplateFiles.TopicsReferencing(topics.AsQueryable(), id).Single().Id, Is.EqualTo(55));
            Assert.That(PracticeTemplateFiles.QuestionReferenceCandidates(questions.AsQueryable(), answers.AsQueryable(), id)
                .Where(json => PracticeTemplateFiles.OptionsReference(json, id)), Is.EquivalentTo(new[] { options, escapedOptions }));
        }

        [Test]
        public void PdfIsNotConvertedAndEmptyOversizedOrMislabeledFilesAreRejected()
        {
            byte[] data = Encoding.ASCII.GetBytes("%PDF-1.7\n%%EOF");
            var pdf = PracticeInstructionUpload.Read("De.pdf", new MemoryStream(data));
            Assert.That(pdf.SourceMimeType, Is.EqualTo("application/pdf"));
            Assert.That(pdf.ConversionMimeType, Is.Null);
            Assert.That(pdf.Bytes, Is.EqualTo(data));
            Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.docx", new MemoryStream(data)));
            Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.pdf", new MemoryStream()));
            Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.pdf",
                new MemoryStream(new byte[PracticeInstructionUpload.MaxBytes + 1])));
            Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.docx",
                new MemoryStream(new byte[] { 0x50, 0x4b, 0x03, 0x04 })));
        }

        [Test]
        public void InstructionFolderUsesTheExistingSchoolFolderAndTemplateChild()
        {
            var folders = PracticeFolderPaths.ForTemplate(4, "THCS_NAK");
            Assert.That(folders.Select(f => f.Key), Is.EqualTo(new[] { "s4", "s4/template" }));
            Assert.That(folders.Select(f => f.Name), Is.EqualTo(new[] { "THCS_NAK", "TEMPLATE" }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PdfWithValidHeaderButNoEndMarkerNearTheEndIsRejected(bool earlierMarker)
        {
            string data = "%PDF-1.7\n" + (earlierMarker ? "%%EOF\n" : "") + new string('x', 2048);
            var error = Assert.Throws<InvalidDataException>(() => PracticeInstructionUpload.Read("De.pdf",
                new MemoryStream(Encoding.ASCII.GetBytes(data))));
            Assert.That(error.Message, Does.Contain("thiếu phần kết thúc"));
        }

        [Test]
        public void ViewerScopeMatchesStudentRosterAndStaffTopicManagement()
        {
            var sixth = (GradeLevel)6;
            var seventh = (GradeLevel)7;
            var topics = new[] {
                new PracticeTopic { Id = 1, SchoolId = 1, SubjectId = 10, Grade = sixth },
                new PracticeTopic { Id = 2, SchoolId = 1, SubjectId = 10, Grade = sixth, IsPublished = false },
                new PracticeTopic { Id = 3, SchoolId = 1, SubjectId = 11, Grade = sixth },
                new PracticeTopic { Id = 4, SchoolId = 1, SubjectId = 10, Grade = seventh },
                new PracticeTopic { Id = 5, SchoolId = 2, SubjectId = 10, Grade = sixth },
                new PracticeTopic { Id = 6, SubjectId = 10, Grade = sixth }
            }.AsQueryable();
            var subjects = new[] { 10 };
            var student = new UserSessionModel { SchoolId = 1, Grade = sixth, Role = UserRole.Student };
            var teacher = new UserSessionModel { SchoolId = 1, Role = UserRole.Teacher };
            var admin = new UserSessionModel { SchoolId = 1, Role = UserRole.Admin };

            Assert.That(PracticeWorkspaceService.InstructionTopicsForViewer(topics, student, subjects).Select(t => t.Id),
                Is.EqualTo(new[] { 1, 3 }));
            Assert.That(PracticeWorkspaceService.InstructionTopicsForViewer(topics, teacher, subjects).Select(t => t.Id),
                Is.EqualTo(new[] { 1, 2, 4 }));
            Assert.That(PracticeWorkspaceService.InstructionTopicsForViewer(topics, admin, subjects), Is.Empty);
            Assert.That(PracticeWorkspaceService.InstructionTopicsForViewer(topics, null, subjects), Is.Empty);
            student.Grade = null;
            Assert.That(PracticeWorkspaceService.InstructionTopicsForViewer(topics, student, subjects), Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task OnlyDeletesThePreviousFileAfterSavingTheReplacement(bool failSave)
        {
            var steps = new List<string>();
            Func<Task> replace = () => PracticeInstructionFileChanges.ReplaceAsync("old",
                () => { steps.Add("upload"); return Task.FromResult("new"); },
                id => { steps.Add("save " + id); return failSave ? Task.FromException(new IOException()) : Task.CompletedTask; },
                id => { steps.Add("delete " + id); return Task.CompletedTask; });
            if (failSave) Assert.ThrowsAsync<IOException>(async () => await replace());
            else await replace();

            Assert.That(steps, Is.EqualTo(new[] { "upload", "save new", failSave ? "delete new" : "delete old" }));
        }

        internal static MemoryStream OfficePackage(string part, string type)
        {
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            {
                using (var manifest = new StreamWriter(zip.CreateEntry("[Content_Types].xml").Open()))
                    manifest.Write("<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Override PartName='/" + part +
                        "' ContentType='application/vnd.openxmlformats-officedocument." + type + ".main+xml'/></Types>");
                using (var main = new StreamWriter(zip.CreateEntry(part).Open())) main.Write("<root/>");
            }
            stream.Position = 0;
            return stream;
        }
    }
}
