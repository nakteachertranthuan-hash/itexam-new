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
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
        private static string Key(int teacherId) => "ExamGeminiGrading:" + teacherId;

        internal Guid Id { get; } = Guid.NewGuid();
        internal int ExamId { get; private set; }
        internal int ClassId { get; private set; }
        internal bool Sheets { get; private set; }
        private string FileHash { get; set; }
        private int? QuestionId { get; set; }
        private int? SchoolId { get; set; }
        private string SessionId { get; set; }
        private CancellationTokenSource _cancellation;
        private model_Result<GeminiGradingPreview> _result;
        internal model_Result<GeminiGradingPreview> Result => Volatile.Read(ref _result);

        internal static model_Result<Guid> Start(int examId, int classId, bool onlyUngraded, string criteria,
            UserSessionModel owner, string sessionId, SheetsGradingWorkbook gradingFile = null, int? questionId = null,
            Action<Func<CancellationToken, Task>> enqueue = null,
            Func<CancellationToken, Task<model_Result<GeminiGradingPreview>>> grade = null, TimeSpan? lifetime = null)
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
                var current = Jobs.Get(key) as ExamGeminiGradingJobs;
                if (current != null && current.Result == null)
                {
                    if (!current.Matches(owner, sessionId) || examId != current.ExamId || classId != current.ClassId ||
                        sheets != current.Sheets)
                        return model_Result<Guid>.Fail("Bạn đang có lượt chấm Gemini chưa hoàn tất.");
                    if (job.QuestionId == current.QuestionId && string.Equals(job.FileHash, current.FileHash, StringComparison.Ordinal))
                        return model_Result<Guid>.Success(current.Id);
                }
                var jobLifetime = lifetime ?? Lifetime;
                var expiresAt = DateTimeOffset.UtcNow.Add(jobLifetime);
                job._cancellation = new CancellationTokenSource(jobLifetime);
                try
                {
                    (enqueue ?? HostingEnvironment.QueueBackgroundWorkItem)(stopping =>
                        RunAsync(job, key, grade ?? (token => GradeAsync(job, onlyUngraded, criteria, gradingFile, scope, token)),
                            stopping));
                }
                catch (InvalidOperationException)
                {
                    job._cancellation.Dispose();
                    return model_Result<Guid>.Fail("Không thể bắt đầu chấm Gemini lúc này. Vui lòng thử lại.");
                }
                Jobs.Set(key, job, expiresAt);
                if (current != null && current.Result == null)
                    current._cancellation.Cancel();
            }
            return model_Result<Guid>.Success(job.Id);
        }

        internal static ExamGeminiGradingJobs Find(Guid id, UserSessionModel owner, string sessionId) =>
            owner != null && Jobs.Get(Key(owner.UserId)) is ExamGeminiGradingJobs job &&
                id == job.Id && job.Matches(owner, sessionId) ? job : null;

        private bool Matches(UserSessionModel owner, string sessionId) =>
            owner.IsTeacher && owner.SchoolId == SchoolId && string.Equals(SessionId, sessionId, StringComparison.Ordinal);

        private static async Task<model_Result<GeminiGradingPreview>> GradeAsync(ExamGeminiGradingJobs job, bool onlyUngraded,
            string criteria, SheetsGradingWorkbook gradingFile, UserSessionModel scope, CancellationToken token)
        {
            using (var db = new ItExamDbContext())
            {
                var auth = new AuthVerificationService(db, new SessionHelper());
                var drive = new GoogleDriveStorageProvider();
                var practice = new ExamPracticeService(db, auth, drive);
                var workflow = new ExamWorkflowService(db, auth, new QuestionStrategyFactory(), practiceService: practice);
                var service = new ExamGeminiDrawioGradingService(db, practice, new GeminiHttpClient(),
                    workflow.FinalizeExpiredAttemptsForExamAsync, drive: drive);
                return await service.GradeAsync(job.ExamId, job.ClassId, onlyUngraded, criteria, scope, gradingFile, job.QuestionId, token);
            }
        }

        private static async Task RunAsync(ExamGeminiGradingJobs job, string key,
            Func<CancellationToken, Task<model_Result<GeminiGradingPreview>>> grade, CancellationToken stopping)
        {
            model_Result<GeminiGradingPreview> result;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, job._cancellation.Token))
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                result = await grade(linked.Token);
                linked.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                result = model_Result<GeminiGradingPreview>.Fail("Lượt chấm Gemini đã bị hủy. Các bài chưa lưu điểm vẫn chờ chấm.");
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
                if (!job._cancellation.IsCancellationRequested && ReferenceEquals(Jobs.Get(key), job))
                    Jobs.Set(key, job, DateTimeOffset.UtcNow.Add(Lifetime));
                job._cancellation.Dispose();
            }
        }
    }
}
