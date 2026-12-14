using System;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Admin
{
    internal static class SubmittedPracticeRepair
    {
        private static readonly object Sync = new object();
        private static bool _running;
        private static string _status;

        internal static bool CanRepair(UserSessionModel user) => user?.IsAdmin == true && !user.SchoolId.HasValue;

        internal static string Status
        {
            get { lock (Sync) return _status; }
        }

        internal static void Start()
        {
            lock (Sync)
            {
                if (_running)
                    return;

                _running = true;
                _status = "Đang chuẩn bị kiểm tra tệp bài thực hành đã nộp…";
                try
                {
                    HostingEnvironment.QueueBackgroundWorkItem(RunAsync);
                }
                catch (InvalidOperationException)
                {
                    _running = false;
                    _status = "Không khởi động được tác vụ. Vui lòng thử lại.";
                }
            }
        }

        internal static IQueryable<StudentPractice> Candidates(IQueryable<StudentPractice> practices) =>
            practices.Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneViewOnly &&
                (p.Status == PracticeStatus.Submitted || p.Status == PracticeStatus.Reviewed || p.Status == PracticeStatus.Graded) &&
                (p.AppType == WorkspaceAppType.DrawIO ? p.DrawingFileId != null && p.DrawingFileId != "" :
                    p.CloudFileId != null && p.CloudFileId != ""));

        private static async Task RunAsync(CancellationToken stopping)
        {
            int done = 0, failed = 0;
            string outcome = "Đã hoàn tất.";
            try
            {
                var storage = new GoogleDriveStorageProvider();
                using (var db = new ItExamDbContext())
                {
                    var candidates = Candidates(db.StudentPractices.AsNoTracking());
                    var lastCandidate = await candidates.Select(p => (int?)p.Id).MaxAsync(stopping);
                    int? cursor = null;
                    while (lastCandidate.HasValue)
                    {
                        var page = candidates.Where(p => p.Id <= lastCandidate.Value);
                        if (cursor.HasValue)
                            page = page.Where(p => p.Id > cursor.Value);
                        var batch = await page.OrderBy(p => p.Id).Take(50).ToListAsync(stopping);
                        if (batch.Count == 0)
                            break;

                        foreach (var practice in batch)
                        {
                            stopping.ThrowIfCancellationRequested();
                            try
                            {
                                await PracticeWorkspaceService.PublishSubmittedFileAsync(storage, practice, allowPrivateDrawing: false);
                                done++;
                            }
                            catch (Exception ex)
                            {
                                failed++;
                                Trace.TraceWarning("Submitted practice repair failed: practiceId={0}; exception={1}",
                                    practice.Id, ex.GetType().Name);
                            }
                        }
                        cursor = batch[batch.Count - 1].Id;
                        lock (Sync) _status = FormatStatus("Đang xử lý…", done, failed);
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                outcome = "Tác vụ bị dừng. Hãy chạy lại để kiểm tra các tệp còn lại.";
            }
            catch (Exception ex)
            {
                Trace.TraceError("Submitted practice repair stopped: exception={0}", ex.GetType().Name);
                outcome = "Tác vụ chưa hoàn tất. Vui lòng thử lại.";
            }
            finally
            {
                lock (Sync)
                {
                    _status = FormatStatus(outcome, done, failed);
                    _running = false;
                }
            }
        }

        private static string FormatStatus(string outcome, int done, int failed) =>
            $"{outcome} Thành công: {done} · Thất bại: {failed}.";
    }
}
