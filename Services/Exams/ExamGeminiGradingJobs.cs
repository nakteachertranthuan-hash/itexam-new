using System;
using System.Collections.Generic;
using System.Linq;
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
        private bool OnlyUngraded { get; set; }
        private string Criteria { get; set; }
        private SheetsGradingWorkbook Workbook { get; set; }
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
                FileHash = gradingFile?.FileHash, QuestionId = questionId, OnlyUngraded = onlyUngraded,
                Criteria = criteria, Workbook = gradingFile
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
                        RunAsync(job, key, grade ?? (token => GradeAsync(job, scope, token)),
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

        internal static Guid? FindUnfinishedRegrade(int examId, int classId, bool sheets, UserSessionModel owner, string sessionId) =>
            owner != null && Jobs.Get(Key(owner.UserId)) is ExamGeminiGradingJobs job && job.Matches(owner, sessionId) &&
            job.ExamId == examId && job.ClassId == classId && job.Sheets == sheets && job.Result?.Data?.RegradeRemaining > 0
                ? (Guid?)job.Id : null;

        internal static model_Result<Guid> ContinueRegrade(Guid id, UserSessionModel owner, string sessionId,
            Action<Func<CancellationToken, Task>> enqueue = null,
            Func<ISet<(int AttemptId, int QuestionId)>, CancellationToken, Task<model_Result<GeminiGradingPreview>>> grade = null)
        {
            lock (Gate)
            {
                var job = Find(id, owner, sessionId);
                var previous = job?.Result;
                if (previous?.IsSuccess != true || !(previous.Data?.RegradeRemaining > 0))
                    return model_Result<Guid>.Fail("Không còn lượt chấm lại chưa hoàn tất để tiếp tục.");

                var targets = new HashSet<(int AttemptId, int QuestionId)>(previous.Data.Rows
                    .Where(row => row.DeadlineDeferred).Select(row => (row.AttemptId, row.QuestionId)));
                string key = Key(owner.UserId);
                job._cancellation = new CancellationTokenSource(Lifetime);
                Volatile.Write(ref job._result, null);
                Jobs.Set(key, job, DateTimeOffset.UtcNow.Add(Lifetime));
                try
                {
                    (enqueue ?? HostingEnvironment.QueueBackgroundWorkItem)(stopping =>
                        RunAsync(job, key, token => grade == null ? GradeAsync(job, owner, token, targets)
                            : grade(targets, token), stopping, previous.Data));
                }
                catch (InvalidOperationException)
                {
                    job._cancellation.Dispose();
                    Volatile.Write(ref job._result, previous);
                    return model_Result<Guid>.Fail("Không thể tiếp tục chấm Gemini lúc này. Vui lòng thử lại.");
                }
                return model_Result<Guid>.Success(job.Id);
            }
        }

        private bool Matches(UserSessionModel owner, string sessionId) =>
            owner.IsTeacher && owner.SchoolId == SchoolId && string.Equals(SessionId, sessionId, StringComparison.Ordinal);

        private static async Task<model_Result<GeminiGradingPreview>> GradeAsync(ExamGeminiGradingJobs job,
            UserSessionModel scope, CancellationToken token, ISet<(int AttemptId, int QuestionId)> targets = null)
        {
            using (var db = new ItExamDbContext())
            {
                var auth = new AuthVerificationService(db, new SessionHelper());
                var drive = new GoogleDriveStorageProvider();
                var practice = new ExamPracticeService(db, auth, drive);
                var workflow = new ExamWorkflowService(db, auth, new QuestionStrategyFactory(), practiceService: practice);
                var service = new ExamGeminiDrawioGradingService(db, practice, new GeminiHttpClient(),
                    workflow.FinalizeExpiredAttemptsForExamAsync, drive: drive);
                return await service.GradeAsync(job.ExamId, job.ClassId, job.OnlyUngraded, job.Criteria, scope,
                    job.Workbook, job.QuestionId, token, targets);
            }
        }

        private static async Task RunAsync(ExamGeminiGradingJobs job, string key,
            Func<CancellationToken, Task<model_Result<GeminiGradingPreview>>> grade, CancellationToken stopping,
            GeminiGradingPreview previous = null)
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
                if (previous != null && !job._cancellation.IsCancellationRequested && !stopping.IsCancellationRequested)
                {
                    if (result.IsSuccess && result.Data?.Rows != null)
                    {
                        var updates = result.Data.Rows.ToDictionary(row => (row.AttemptId, row.QuestionId));
                        result.Data.Rows = previous.Rows.Select(row => !row.DeadlineDeferred ? row :
                            updates.TryGetValue((row.AttemptId, row.QuestionId), out var updated) ? updated : null)
                            .Where(row => row != null).ToList();
                    }
                    else
                        result = model_Result<GeminiGradingPreview>.Success(new GeminiGradingPreview
                        {
                            Rows = previous.Rows, ContinuationError = result.Message
                        });
                }
                if (result.IsSuccess && result.Data?.Rows != null && !job.OnlyUngraded)
                    result.Data.RegradeRemaining = result.Data.Rows.Count(row => row.DeadlineDeferred);
                if (!(result.Data?.RegradeRemaining > 0))
                    job.Workbook = null;
                Volatile.Write(ref job._result, result);
                if (!job._cancellation.IsCancellationRequested && ReferenceEquals(Jobs.Get(key), job))
                    Jobs.Set(key, job, DateTimeOffset.UtcNow.Add(Lifetime));
                job._cancellation.Dispose();
            }
        }
    }
}
