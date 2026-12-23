using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Google;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;
using itexam_v2.Services.Questions.Strategies;

namespace itexam_v2.Services.Exams
{
    internal sealed class ExamSubmissionZipService
    {
        private readonly ItExamDbContext _db;
        private readonly GoogleDriveStorageProvider _storage;

        internal ExamSubmissionZipService(ItExamDbContext db, GoogleDriveStorageProvider storage)
        {
            _db = db;
            _storage = storage;
        }

        internal async Task<model_Result<ExamDrawingZipService.Download>> BuildAsync(
            int examId, int classId, UserSessionModel teacher, Guid? progressToken)
        {
            var selection = await ExamDrawingZipService.AuthorizedSelections(_db.Exams.AsNoTracking(),
                _db.TeacherClassAssignments.AsNoTracking(), teacher, examId, classId).FirstOrDefaultAsync();
            if (selection == null)
                return model_Result<ExamDrawingZipService.Download>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này.");

            var attempts = ExamDrawingZipService.SelectedAttempts(_db.ExamAttempts.AsNoTracking(), selection.SchoolId, examId, classId);
            var artifacts = _db.ExamPracticeArtifacts.AsNoTracking();
            var submissions = await Submissions(attempts, artifacts, selection.SchoolId).ToListAsync();
            var expected = await ExamDrawingZipService.ExpectedPracticals(attempts).ToListAsync();
            AddMissingDrawings(submissions, expected);
            var fileName = "Bai-lam_" + ExamDrawingZipService.SafeName(selection.ExamTitle, "De-kiem-tra") +
                "_" + ExamDrawingZipService.SafeName(selection.ClassName, "Lop") + ".zip";
            return await BuildArchiveAsync(submissions, fileName, teacher, progressToken);
        }

        internal async Task<model_Result<ExamDrawingZipService.Download>> BuildPendingAsync(
            ExamWorkflowService workflow, int examId, int? classId, UserSessionModel teacher, Guid? progressToken)
        {
            var result = await workflow.GetPendingSubmissionQueueAsync(teacher, examId, classId);
            if (!result.IsSuccess)
                return model_Result<ExamDrawingZipService.Download>.Fail(result.Message);

            var queue = result.Data;
            var ids = queue.Attempts.Select(a => a.AttemptId).ToArray();
            var submissions = new List<Submission>();
            for (int offset = 0; offset < ids.Length; offset += 500)
            {
                var batch = ids.Skip(offset).Take(500).ToArray();
                var attempts = _db.ExamAttempts.AsNoTracking().Where(a => batch.Contains(a.Id));
                var answers = ExamWorkflowService.PendingPracticalGradingAnswers(
                    ExamPracticeRules.PracticeAnswers(_db.ExamAttemptAnswers.AsNoTracking()));
                var expected = await (from attempt in attempts
                                      join answer in answers on attempt.Id equals answer.AttemptId
                                      select new ExamDrawingZipService.ExpectedPractical
                                      {
                                          AttemptId = attempt.Id,
                                          QuestionId = answer.QuestionId,
                                          StudentName = attempt.Student.FullName
                                      }).ToListAsync();
                var files = await (from file in Submissions(attempts, _db.ExamPracticeArtifacts.AsNoTracking(), teacher.SchoolId.Value)
                                   join answer in answers on new { file.AttemptId, file.QuestionId }
                                       equals new { answer.AttemptId, answer.QuestionId }
                                   select file).ToListAsync();
                submissions.AddRange(PendingSubmissions(files, expected));
            }

            var exam = queue.Exams.Single(e => e.ExamId == examId);
            var scope = classId.HasValue ? queue.Classes.Single(c => c.ClassId == classId.Value).ClassName : "TatCaLop";
            var fileName = ExamDrawingZipService.SafeName(scope, "Lop") + "_" +
                ExamDrawingZipService.SafeName(exam.Title, "De-kiem-tra") + "_ChuaCham.zip";
            return await BuildArchiveAsync(submissions, fileName, teacher, progressToken);
        }

        internal static IEnumerable<Submission> PendingSubmissions(IEnumerable<Submission> files,
            IEnumerable<ExamDrawingZipService.ExpectedPractical> expected)
        {
            var byAnswer = files.ToLookup(file => (file.AttemptId, file.QuestionId));
            foreach (var answer in expected)
            {
                var matches = byAnswer[(answer.AttemptId, answer.QuestionId)];
                foreach (var match in matches)
                    yield return match;
                if (!matches.Any())
                    yield return new Submission { AttemptId = answer.AttemptId, QuestionId = answer.QuestionId,
                        StudentName = answer.StudentName };
            }
        }

        private async Task<model_Result<ExamDrawingZipService.Download>> BuildArchiveAsync(
            List<Submission> submissions, string fileName, UserSessionModel teacher, Guid? progressToken)
        {
            if (submissions.Count == 0)
                return model_Result<ExamDrawingZipService.Download>.Success(null);

            bool canDownloadOriginals = !submissions.Any(s => s.RequiresGoogleLink) ||
                await PracticeGradingGrantService.FindTeacherGoogleLinkAsync(_db.UserLogins.AsNoTracking(), teacher) != null;
            var stream = OpenTemporaryFile();
            try
            {
                await WriteArchiveAsync(stream, submissions.OrderBy(s => s.AttemptId).ThenBy(s => s.QuestionId).ToList(),
                    ReadSubmissionAsync, canDownloadOriginals,
                    progress => ExamDrawingZipService.ReportProgress(teacher, progressToken, progress));
                stream.Position = 0;
                return model_Result<ExamDrawingZipService.Download>.Success(new ExamDrawingZipService.Download
                {
                    Content = stream,
                    FileName = fileName
                });
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal static IQueryable<Submission> Submissions(IQueryable<ExamAttempt> attempts,
            IQueryable<ExamPracticeArtifact> artifacts, int schoolId)
        {
            return from attempt in attempts
                   join artifact in artifacts on attempt.Id equals artifact.AttemptId
                   where artifact.SchoolId == schoolId && artifact.StudentId == attempt.StudentId &&
                       (artifact.DrawingFileId != null || artifact.CloudFileId != null || artifact.Content != null)
                   select new Submission
                   {
                       ArtifactId = artifact.Id,
                       AttemptId = attempt.Id,
                       StudentName = attempt.Student.FullName,
                       QuestionId = artifact.QuestionId,
                       IsDrawing = artifact.AppType == WorkspaceAppType.DrawIO,
                       FileId = artifact.AppType == WorkspaceAppType.DrawIO ? artifact.DrawingFileId : artifact.CloudFileId,
                       HasContent = artifact.Content != null,
                       ContentType = artifact.ContentType,
                       PermissionId = artifact.PermissionId,
                       CutoffLocal = artifact.DriveVerificationCutoff,
                       RevisionId = artifact.DriveVerifiedRevisionId,
                       VerifiedAndLocked = artifact.DriveLockedAt.HasValue && artifact.DriveVerifiedAtUtc.HasValue &&
                           artifact.CaptureError == null
                   };
        }

        internal static void AddMissingDrawings(List<Submission> submissions,
            IEnumerable<ExamDrawingZipService.ExpectedPractical> expected)
        {
            var existing = new HashSet<(int, int)>(submissions.Select(s => (s.AttemptId, s.QuestionId)));
            foreach (var answer in expected)
                if (CloudPracticeQuestionHelper.TryReadOptions(answer.Options, out var options) &&
                    options.AppType == WorkspaceAppType.DrawIO && existing.Add((answer.AttemptId, answer.QuestionId)))
                    submissions.Add(new Submission { AttemptId = answer.AttemptId, QuestionId = answer.QuestionId,
                        StudentName = answer.StudentName, IsDrawing = true });
        }

        private Task<(string FileName, Stream Content)> ReadSubmissionAsync(Submission submission) =>
            ReadSubmissionAsync(submission, item => _storage.DownloadExamSubmissionAsync(item.FileId, item.IsDrawing,
                item.PermissionId, item.CutoffLocal, item.RevisionId, OpenTemporaryFile),
                id => _db.ExamPracticeArtifacts.AsNoTracking().Where(a => a.Id == id)
                    .Select(a => a.Content).FirstOrDefaultAsync());

        internal static async Task<(string FileName, Stream Content)> ReadSubmissionAsync(Submission submission,
            Func<Submission, Task<(string FileName, Stream Content)>> readDrive, Func<int, Task<byte[]>> readSaved)
        {
            if (!string.IsNullOrWhiteSpace(submission.FileId))
            {
                if (!submission.IsDrawing && !submission.VerifiedAndLocked)
                    return (null, null);
                try
                {
                    return await readDrive(submission);
                }
                catch (Exception ex) when (!submission.IsDrawing && submission.HasContent &&
                    submission.ContentType == "application/pdf" && IsMissingDriveFile(ex))
                {
                }
            }
            if (!submission.HasContent || (!submission.IsDrawing && !submission.VerifiedAndLocked))
                return (null, null);

            var content = await readSaved(submission.ArtifactId);
            if (content == null || (submission.IsDrawing && !ExamPracticeRules.IsPng(content)))
                return (null, null);

            var extension = submission.IsDrawing ? ".png"
                : (submission.ContentType == "application/pdf" ? ".pdf" : ".bin");
            return ("Bai-lam" + extension, new MemoryStream(content, writable: false));
        }

        private static bool IsMissingDriveFile(Exception error)
        {
            for (var current = error; current != null; current = current.InnerException)
                if (current is FileNotFoundException || (current is GoogleApiException drive &&
                    (drive.HttpStatusCode == HttpStatusCode.NotFound || drive.HttpStatusCode == HttpStatusCode.Gone)))
                    return true;
            return false;
        }

        internal static async Task WriteArchiveAsync(Stream destination, IReadOnlyList<Submission> submissions,
            Func<Submission, Task<(string FileName, Stream Content)>> read, bool canDownloadOriginals = true,
            Action<ExamDrawingZipService.ZipProgress> report = null)
        {
            var missing = new List<string>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int completed = 0;
            report?.Invoke(new ExamDrawingZipService.ZipProgress("fetching", completed, submissions.Count));
            using (var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var submission in submissions)
                {
                    var linkRequired = submission.RequiresGoogleLink && !canDownloadOriginals;
                    (string FileName, Stream Content) file = default;
                    try
                    {
                        if (!linkRequired)
                            file = await read(submission);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Trace.TraceWarning("Exam ZIP file unavailable: attemptId={0}; questionId={1}; exception={2}",
                            submission.AttemptId, submission.QuestionId, ex.GetType().Name);
                    }

                    using (var content = file.Content)
                    {
                        if (content == null)
                            missing.Add(EntryName(submission, null, null) + " — " + (linkRequired
                                ? PracticeGradingGrantService.GoogleLinkRequiredMessage
                                : "Không có tệp bài nộp đọc được hoặc tệp chưa được xác minh."));
                        else
                        {
                            var name = EntryName(submission, file.FileName, names);
                            using (var entry = archive.CreateEntry(name, CompressionLevel.Fastest).Open())
                                await content.CopyToAsync(entry);
                        }
                    }
                    report?.Invoke(new ExamDrawingZipService.ZipProgress("fetching", ++completed, submissions.Count));
                }
                report?.Invoke(new ExamDrawingZipService.ZipProgress("compressing", completed, submissions.Count));
                if (missing.Count > 0)
                    using (var writer = new StreamWriter(archive.CreateEntry("THIEU_TEP.txt").Open(), Encoding.UTF8))
                        await writer.WriteAsync(string.Join(Environment.NewLine, missing));
            }
        }

        private static string EntryName(Submission submission, string fileName, HashSet<string> used)
        {
            var student = EntryComponent(submission.StudentName, "Hoc-sinh");
            var dot = fileName?.LastIndexOf('.') ?? -1;
            var extension = dot > 0 && fileName.Length - dot <= 16
                ? ExamDrawingZipService.SafeName(fileName.Substring(dot + 1), "") : "";
            var stem = EntryComponent(extension.Length == 0 ? fileName : fileName.Substring(0, dot), "Bai-lam");
            var label = !submission.IsDrawing && fileName != null ? student + "_" + stem : student;
            var suffix = extension.Length == 0 ? "" : "." + extension;
            for (int i = 1; ; i++)
            {
                var name = ExamPracticeGradeWorkbook.BuildSubmissionFileName(submission.AttemptId,
                    i == 1 ? label : label + " (" + i + ")", submission.QuestionId) + suffix;
                if (used == null || used.Add(name))
                    return name;
            }
        }

        private static string EntryComponent(string value, string fallback)
        {
            var name = ExamDrawingZipService.SafeName(value, fallback);
            int length = name.Length;
            while (Encoding.UTF8.GetByteCount(name.Substring(0, length)) > 80)
                length--;
            if (length > 0 && char.IsHighSurrogate(name[length - 1]))
                length--;
            return name.Substring(0, length).TrimEnd(' ', '.');
        }

        private static FileStream OpenTemporaryFile() =>
            new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);

        internal sealed class Submission
        {
            public int ArtifactId { get; set; }
            public int AttemptId { get; set; }
            public string StudentName { get; set; }
            public int QuestionId { get; set; }
            public bool IsDrawing { get; set; }
            public string FileId { get; set; }
            public bool HasContent { get; set; }
            public string ContentType { get; set; }
            public string PermissionId { get; set; }
            public DateTime? CutoffLocal { get; set; }
            public string RevisionId { get; set; }
            public bool VerifiedAndLocked { get; set; }
            public bool RequiresGoogleLink => !IsDrawing && !string.IsNullOrWhiteSpace(FileId);
        }
    }
}
