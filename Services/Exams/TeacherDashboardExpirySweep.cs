using System;
using System.Collections.Concurrent;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions;

namespace itexam_v2.Services.Exams
{
    internal sealed class TeacherDashboardExpirySweep
    {
        private static readonly TeacherDashboardExpirySweep Hosted =
            new TeacherDashboardExpirySweep(HostingEnvironment.QueueBackgroundWorkItem, RunAsync);

        private readonly ConcurrentDictionary<int, byte> _pending = new ConcurrentDictionary<int, byte>();
        private readonly Action<Func<CancellationToken, Task>> _queue;
        private readonly Func<int, CancellationToken, Task> _sweep;

        internal TeacherDashboardExpirySweep(Action<Func<CancellationToken, Task>> queue,
            Func<int, CancellationToken, Task> sweep)
        {
            _queue = queue;
            _sweep = sweep;
        }

        internal static void Schedule(int teacherId)
        {
            if (HostingEnvironment.IsHosted)
                Hosted.Enqueue(teacherId);
        }

        internal void Enqueue(int teacherId)
        {
            if (!_pending.TryAdd(teacherId, 0))
                return;

            try
            {
                _queue(async stopping =>
                {
                    try
                    {
                        stopping.ThrowIfCancellationRequested();
                        await _sweep(teacherId, stopping);
                    }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning("Teacher dashboard expiry sweep failed: {0}", ex.GetType().Name);
                    }
                    finally
                    {
                        _pending.TryRemove(teacherId, out _);
                    }
                });
            }
            catch (InvalidOperationException ex)
            {
                _pending.TryRemove(teacherId, out _);
                Trace.TraceWarning("Teacher dashboard expiry sweep queue unavailable: {0}", ex.GetType().Name);
            }
        }

        private static async Task RunAsync(int teacherId, CancellationToken stopping)
        {
            using (var db = new ItExamDbContext())
            {
                var teacher = await db.Users.AsNoTracking()
                    .Where(u => u.Id == teacherId && u.IsActive && u.Role == UserRole.Teacher)
                    .Select(u => new UserSessionModel
                    {
                        UserId = u.Id,
                        Role = u.Role,
                        SchoolId = u.SchoolId,
                        SubjectId = u.SubjectId
                    })
                    .SingleOrDefaultAsync(stopping);
                if (teacher == null)
                    return;

                var service = new ExamWorkflowService(db, new AuthVerificationService(db, new SessionHelper()),
                    new QuestionStrategyFactory());
                await service.FinalizeExpiredAttemptsAsync(teacher, stopping);
            }
        }
    }
    /// <summary>
    /// System-owned bounded expiry maintenance. It has no user-facing route or authorization bypass:
    /// an attempt is rechecked under its existing SQL row lock before finalizing. Fresh contexts
    /// isolate grading/SQL failures, and the cursor advances even on corrupt attempts.
    /// No promise of exact-time processing while the IIS application pool is asleep.
    /// </summary>
    internal sealed class ExamExpiryBackgroundWorker : IRegisteredObject
    {
        internal const int BatchSize = 50;
        private static int _started;
        private static int _running;
        private static int _cursor;
        private readonly Timer _timer;

        private ExamExpiryBackgroundWorker()
        {
            _timer = new Timer(_ => Wake(), null, Timeout.Infinite, Timeout.Infinite);
            HostingEnvironment.RegisterObject(this);
            _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(15));
        }

        internal static void Start()
        {
            if (!QaIsolation.Enabled && HostingEnvironment.IsHosted && Interlocked.Exchange(ref _started, 1) == 0)
                _ = new ExamExpiryBackgroundWorker();
        }

        public void Stop(bool immediate)
        {
            _timer.Dispose();
            HostingEnvironment.UnregisterObject(this);
        }

        private static void Wake()
        {
            if (QaIsolation.Enabled || !HostingEnvironment.IsHosted || Interlocked.Exchange(ref _running, 1) != 0)
                return;
            try { HostingEnvironment.QueueBackgroundWorkItem(RunAsync); }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _running, 0);
                Trace.TraceWarning("Exam expiry wake failed: {0}", ex.GetType().Name);
            }
        }

        private static async Task RunAsync(CancellationToken stopping)
        {
            try
            {
                if (!QaIsolation.Enabled)
                    _cursor = await SweepBatchAsync(() => new ItExamDbContext(), _cursor, DateTime.Now, stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
            catch (Exception ex) { Trace.TraceWarning("Exam expiry worker failed: {0}", ex.GetType().Name); }
            finally { Interlocked.Exchange(ref _running, 0); }
        }

        internal static IQueryable<int> CandidateIds(IQueryable<itexam_v2.Models.Entities.ExamAttempt> attempts,
            int afterId, DateTime now)
        {
            DateTime graceEnded = ExamWorkflowService.ExpirySweepCutoff(now);
            return attempts.Where(a => a.Id > afterId && a.Status == ExamAttemptStatus.Doing && a.VoidedAtUtc == null &&
                a.Exam != null && a.Exam.SchoolId.HasValue && a.ExpiresAt < graceEnded).OrderBy(a => a.Id).Select(a => a.Id).Take(BatchSize);
        }

        internal static async Task<int> SweepBatchAsync(Func<ItExamDbContext> openDb, int afterId, DateTime now,
            CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return afterId;
            int[] ids;
            using (var db = openDb())
                ids = await CandidateIds(db.ExamAttempts.AsNoTracking(), afterId, now).ToArrayAsync(stopping);
            if (ids.Length == 0) return 0; // rotate to the beginning, including any earlier failed rows
            var elapsed = Stopwatch.StartNew();
            foreach (int id in ids)
            {
                stopping.ThrowIfCancellationRequested();
                // A failed or malformed attempt must not starve healthier later rows forever.
                afterId = id;
                try
                {
                    using (var db = openDb())
                    {
                        var service = new ExamWorkflowService(db, new AuthVerificationService(db, new SessionHelper()),
                            new QuestionStrategyFactory());
                        await service.FinalizeExpiredAttemptAsync(id, stopping);
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Exam expiry deferred: attemptId={0}; exception={1}", id, ex.GetType().Name);
                }
                if (elapsed.Elapsed >= TimeSpan.FromSeconds(10))
                    break;
            }
            return afterId;
        }
    }
}
