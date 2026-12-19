using System;
using System.Runtime.Caching;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Questions;

namespace itexam_v2.Services.Exams
{
    internal sealed class ExamGeminiGradingJobs
    {
        private static readonly object Gate = new object();
        private static readonly MemoryCache Jobs = MemoryCache.Default;
        private static string Key(int teacherId) => "ExamGeminiGrading:" + teacherId;

        internal Guid Id { get; } = Guid.NewGuid();
        internal int ExamId { get; private set; }
        internal int ClassId { get; private set; }
        internal bool Sheets { get; private set; }
        private string FileHash { get; set; }
        private int? QuestionId { get; set; }
        private int? SchoolId { get; set; }
        private string SessionId { get; set; }
        private model_Result<GeminiGradingPreview> _result;
        internal model_Result<GeminiGradingPreview> Result => Volatile.Read(ref _result);

        internal static model_Result<Guid> Start(int examId, int classId, bool onlyUngraded, string criteria,
            UserSessionModel owner, string sessionId, SheetsGradingWorkbook gradingFile = null, int? questionId = null,
            Action<Func<CancellationToken, Task>> enqueue = null)
        {
            bool sheets = gradingFile != null;
            var scope = new UserSessionModel
            {
                UserId = owner.UserId, SchoolId = owner.SchoolId, Role = owner.Role, SubjectId = owner.SubjectId
            };
            var job = new ExamGeminiGradingJobs
            {
                ExamId = examId, ClassId = classId, SchoolId = scope.SchoolId, SessionId = sessionId, Sheets = sheets,
                FileHash = gradingFile?.FileHash, QuestionId = questionId
            };
            string key = Key(scope.UserId);
            lock (Gate)
            {
                if (Jobs.Get(key) is ExamGeminiGradingJobs current && current.Result == null)
                {
                    if (!current.Matches(owner, sessionId) || examId != current.ExamId || classId != current.ClassId ||
                        sheets != current.Sheets)
                        return model_Result<Guid>.Fail("Bạn đang có lượt chấm Gemini chưa hoàn tất.");
                    if (job.QuestionId == current.QuestionId && string.Equals(job.FileHash, current.FileHash, StringComparison.Ordinal))
                        return model_Result<Guid>.Success(current.Id);
                }
                try
                {
                    (enqueue ?? HostingEnvironment.QueueBackgroundWorkItem)(stopping =>
                        RunAsync(job, key, onlyUngraded, criteria, gradingFile, scope, stopping));
                }
                catch (InvalidOperationException)
                {
                    return model_Result<Guid>.Fail("Không thể bắt đầu chấm Gemini lúc này. Vui lòng thử lại.");
                }
                Jobs.Set(key, job, ObjectCache.InfiniteAbsoluteExpiration);
            }
            return model_Result<Guid>.Success(job.Id);
        }

        internal static ExamGeminiGradingJobs Find(Guid id, UserSessionModel owner, string sessionId) =>
            owner != null && Jobs.Get(Key(owner.UserId)) is ExamGeminiGradingJobs job &&
                id == job.Id && job.Matches(owner, sessionId) ? job : null;

        private bool Matches(UserSessionModel owner, string sessionId) =>
            owner.IsTeacher && owner.SchoolId == SchoolId && string.Equals(SessionId, sessionId, StringComparison.Ordinal);

        private static async Task RunAsync(ExamGeminiGradingJobs job, string key, bool onlyUngraded, string criteria,
            SheetsGradingWorkbook gradingFile, UserSessionModel scope, CancellationToken stopping)
        {
            model_Result<GeminiGradingPreview> result;
            try
            {
                stopping.ThrowIfCancellationRequested();
                using (var db = new ItExamDbContext())
                {
                    var auth = new AuthVerificationService(db, new SessionHelper());
                    var drive = new GoogleDriveStorageProvider();
                    var practice = new ExamPracticeService(db, auth, drive);
                    var workflow = new ExamWorkflowService(db, auth, new QuestionStrategyFactory(), practiceService: practice);
                    var service = new ExamGeminiDrawioGradingService(db, practice, new GeminiHttpClient(),
                        workflow.FinalizeExpiredAttemptsForExamAsync, wait => Task.Delay(wait, stopping), drive);
                    result = await service.GradeAsync(job.ExamId, job.ClassId, onlyUngraded, criteria, scope, gradingFile, job.QuestionId);
                }
            }
            catch (Exception)
            {
                result = model_Result<GeminiGradingPreview>.Fail(job.Sheets
                    ? "Không thể chấm Sheets bằng Gemini lúc này. Vui lòng thử lại hoặc chấm thủ công."
                    : "Không thể chấm bằng Gemini lúc này. Vui lòng thử lại hoặc tải ZIP ảnh.");
            }

            lock (Gate)
            {
                Volatile.Write(ref job._result, result);
                if (ReferenceEquals(Jobs.Get(key), job))
                    Jobs.Set(key, job, DateTimeOffset.UtcNow.AddMinutes(30));
            }
        }
    }
}
