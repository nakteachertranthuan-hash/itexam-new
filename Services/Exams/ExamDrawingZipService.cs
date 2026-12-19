using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Caching;
using System.Text;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions.Strategies;

namespace itexam_v2.Services.Exams
{
    internal sealed class ExamDrawingZipService
    {
        private readonly ItExamDbContext _db;
        private readonly IExamPracticeService _practiceService;

        internal ExamDrawingZipService(ItExamDbContext db, IExamPracticeService practiceService)
        {
            _db = db;
            _practiceService = practiceService;
        }

        internal async Task<model_Result<Download>> BuildAsync(int examId, int classId, UserSessionModel teacher, Guid? progressToken = null)
        {
            var selection = await AuthorizedSelections(_db.Exams.AsNoTracking(), _db.TeacherClassAssignments.AsNoTracking(),
                teacher, examId, classId).FirstOrDefaultAsync();
            if (selection == null)
                return model_Result<Download>.Fail("Bạn không được phân công phụ trách lớp và môn của đề kiểm tra này.");

            var attempts = SelectedAttempts(_db.ExamAttempts.AsNoTracking(), selection.SchoolId, examId, classId);
            var artifacts = await Drawings(attempts, _db.ExamPracticeArtifacts.AsNoTracking(), selection.SchoolId).ToListAsync();
            var expected = await ExpectedPracticals(attempts).ToListAsync();
            var existing = new HashSet<(int, int)>(artifacts.Select(a => (a.AttemptId, a.QuestionId)));
            foreach (var answer in expected)
            {
                if (!existing.Contains((answer.AttemptId, answer.QuestionId)) &&
                    CloudPracticeQuestionHelper.TryReadOptions(answer.Options, out var options) && options.AppType == WorkspaceAppType.DrawIO)
                {
                    artifacts.Add(new Drawing { AttemptId = answer.AttemptId, StudentName = answer.StudentName, QuestionId = answer.QuestionId });
                }
            }

            if (artifacts.Count == 0)
                return model_Result<Download>.Success(null);

            var stream = new FileStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".zip"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            try
            {
                await WriteArchiveAsync(stream, artifacts, id => _db.ExamPracticeArtifacts.AsNoTracking()
                    .Where(a => a.Id == id).Select(a => a.Content).FirstOrDefaultAsync(), _practiceService.DownloadDrawingAsync,
                    progress => ReportProgress(teacher, progressToken, progress));
                stream.Position = 0;
                return model_Result<Download>.Success(new Download
                {
                    Content = stream,
                    FileName = "Anh-drawio_" + SafeName(selection.ExamTitle, "De-kiem-tra") + "_" + SafeName(selection.ClassName, "Lop") + ".zip"
                });
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        internal static IQueryable<Selection> AuthorizedSelections(IQueryable<Exam> exams,
            IQueryable<TeacherClassAssignment> assignments, UserSessionModel teacher, int examId, int classId)
        {
            if (!ExamWorkflowService.CanGradePractice(teacher))
                return exams.Where(e => false).Select(e => new Selection());

            var scopedAssignments = AccessScopeService.HistoricalTeachingAssignments(assignments, teacher);
            return from exam in AccessScopeService.ExamsInScope(exams, teacher)
                   where exam.Id == examId
                   from assignment in scopedAssignments
                   where assignment.ClassId == classId && assignment.SubjectId == exam.SubjectId
                   select new Selection { SchoolId = exam.SchoolId.Value, ExamTitle = exam.Title, ClassName = assignment.SchoolClass.ClassName };
        }

        internal static IQueryable<ExamAttempt> SelectedAttempts(IQueryable<ExamAttempt> attempts, int schoolId, int examId, int classId,
            DateTime? expiryCutoff = null)
        {
            var scoped = AccessScopeService.ExamAttemptsInSchool(attempts, schoolId);
            var selected = expiryCutoff.HasValue
                ? scoped.Where(a => a.Status == ExamAttemptStatus.Doing && a.ExpiresAt < expiryCutoff)
                : ExamWorkflowService.FinalizedResultAttempts(scoped);
            return selected
                .Where(a => a.ExamId == examId && !a.VoidedAtUtc.HasValue && a.Student.Role == UserRole.Student &&
                    (a.ClassId == classId || (!a.ClassId.HasValue && a.Student.ClassId == classId)));
        }

        internal static IQueryable<Drawing> Drawings(IQueryable<ExamAttempt> attempts, IQueryable<ExamPracticeArtifact> artifacts, int schoolId)
        {
            return from attempt in attempts
                   join artifact in artifacts on attempt.Id equals artifact.AttemptId
                   where artifact.SchoolId == schoolId && artifact.StudentId == attempt.StudentId && artifact.AppType == WorkspaceAppType.DrawIO
                   select new Drawing
                   {
                       ArtifactId = artifact.Id,
                       DrawingFileId = artifact.DrawingFileId,
                       AttemptId = attempt.Id,
                       StudentName = attempt.Student.FullName,
                       QuestionId = artifact.QuestionId
                   };
        }

        internal static IQueryable<ExpectedPractical> ExpectedPracticals(IQueryable<ExamAttempt> attempts)
        {
            return from attempt in attempts
                   from answer in attempt.Answers
                   where (answer.QuestionTypeAtStart ?? answer.Question.QuestionType) == QuestionType.CloudPractice
                   select new ExpectedPractical
                   {
                       AttemptId = attempt.Id,
                       StudentName = attempt.Student.FullName,
                       QuestionId = answer.QuestionId,
                       Options = answer.QuestionTypeAtStart.HasValue ? answer.OptionsJsonAtStart : answer.Question.OptionsJson
                   };
        }

        internal sealed class ExpectedPractical
        {
            public int AttemptId { get; set; }
            public string StudentName { get; set; }
            public int QuestionId { get; set; }
            public string Options { get; set; }
        }

        internal static async Task WriteArchiveAsync(Stream destination, IEnumerable<Drawing> drawings,
            Func<int, Task<byte[]>> readLegacy, Func<string, Task<byte[]>> readDrive, Action<ZipProgress> report = null)
        {
            var ordered = drawings.OrderBy(d => d.AttemptId).ThenBy(d => d.QuestionId).ToList();
            var missing = new List<string>();
            int completed = 0;
            report?.Invoke(new ZipProgress("fetching", completed, ordered.Count));
            using (var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var drawing in ordered)
                {
                    string name = ExamPracticeGradeWorkbook.BuildSubmissionFileName(drawing.AttemptId,
                        SafeName(drawing.StudentName, "Hoc-sinh"), drawing.QuestionId) + ".png";
                    byte[] content = null;
                    string failure = null;
                    if (!string.IsNullOrWhiteSpace(drawing.DrawingFileId))
                    {
                        try
                        {
                            content = await readDrive(drawing.DrawingFileId);
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            failure = "Không đọc được ảnh từ Google Drive.";
                        }
                    }
                    else if (drawing.ArtifactId.HasValue)
                    {
                        content = await readLegacy(drawing.ArtifactId.Value);
                    }

                    if (ExamPracticeRules.IsPng(content))
                    {
                        using (var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open())
                            await entry.WriteAsync(content, 0, content.Length);
                    }
                    else
                    {
                        missing.Add(name + " — " + (failure ?? "Không có ảnh PNG hợp lệ."));
                    }
                    report?.Invoke(new ZipProgress("fetching", ++completed, ordered.Count));
                }

                report?.Invoke(new ZipProgress("compressing", completed, ordered.Count));
                if (missing.Count > 0)
                {
                    using (var writer = new StreamWriter(archive.CreateEntry("THIEU_TEP.txt").Open(), Encoding.UTF8))
                        await writer.WriteAsync(string.Join(Environment.NewLine, missing));
                }
            }
        }

        internal static ZipProgress GetProgress(UserSessionModel teacher, Guid? progressToken)
        {
            string key = ProgressKey(teacher, progressToken);
            return key == null ? null : MemoryCache.Default.Get(key) as ZipProgress;
        }

        internal static void ReportProgress(UserSessionModel teacher, Guid? progressToken, ZipProgress progress)
        {
            string key = ProgressKey(teacher, progressToken);
            if (key != null)
                MemoryCache.Default.Set(key, progress, DateTimeOffset.UtcNow.AddMinutes(5));
        }

        private static string ProgressKey(UserSessionModel teacher, Guid? progressToken)
        {
            return ExamWorkflowService.CanGradePractice(teacher) && progressToken.HasValue && progressToken.Value != Guid.Empty
                ? $"ExamDrawingZip:{teacher.UserId}:{progressToken.Value:N}"
                : null;
        }

        internal sealed class ZipProgress
        {
            public ZipProgress(string stage, int completed, int total)
            {
                Stage = stage;
                Completed = completed;
                Total = total;
            }

            public string Stage { get; }
            public int Completed { get; }
            public int Total { get; }
        }

        internal static string SafeName(string name, string fallback)
        {
            const string invalid = "<>:\"/\\|?*";
            string cleaned = new string((name ?? "").Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c)
                .Take(80).ToArray()).Trim(' ', '.');
            return cleaned.Length == 0 ? fallback : cleaned;
        }

        internal sealed class Selection
        {
            public int SchoolId { get; set; }
            public string ExamTitle { get; set; }
            public string ClassName { get; set; }
        }

        internal sealed class Drawing
        {
            public int? ArtifactId { get; set; }
            public string DrawingFileId { get; set; }
            public int AttemptId { get; set; }
            public string StudentName { get; set; }
            public int QuestionId { get; set; }
        }

        internal sealed class Download
        {
            public Stream Content { get; set; }
            public string FileName { get; set; }
        }
    }
}
