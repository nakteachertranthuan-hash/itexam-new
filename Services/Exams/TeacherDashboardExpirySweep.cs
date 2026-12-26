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
}
