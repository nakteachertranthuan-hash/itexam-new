using System;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Practices;
using Microsoft.AspNet.SignalR;
using Microsoft.Owin;
using Owin;

[assembly: OwinStartup(typeof(itexam_v2.Startup))]

namespace itexam_v2
{
    public sealed class Startup
    {
        public void Configuration(IAppBuilder app)
        {
            GlobalHost.HubPipeline.AddModule(new RevalidateLoginAlertGroups());
            app.MapSignalR(new HubConfiguration { EnableJavaScriptProxies = false });
            HostingEnvironment.QueueBackgroundWorkItem(ExpirePracticeLinksAsync);
        }

        private static async Task ExpirePracticeLinksAsync(CancellationToken stopping)
        {
            var drive = new GoogleDriveStorageProvider();
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    using (var db = new ItExamDbContext())
                    {
                        DateTime now = DateTime.Now;
                        var practiceIds = await db.StudentPractices
                            .Where(p => p.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && p.EditExpiresAt <= now &&
                                p.PermissionId.StartsWith(StudentPractice.LinkPermissionPrefix))
                            .OrderBy(p => p.Id).Select(p => p.Id).ToListAsync(stopping);
                        var examAttempts = await db.ExamPracticeArtifacts
                            .Where(a => a.EditUrl != null && a.PermissionId.StartsWith(StudentPractice.LinkPermissionPrefix) &&
                                (a.Attempt.Status != ExamAttemptStatus.Doing || a.Attempt.ExpiresAt <= now))
                            .Select(a => new { a.AttemptId, a.StudentId }).Distinct().ToListAsync(stopping);

                        foreach (int id in practiceIds)
                        {
                            stopping.ThrowIfCancellationRequested();
                            await TryExpirePracticeLinkAsync(() => ExpireStandalonePracticeAsync(drive, id));
                        }
                        foreach (var attempt in examAttempts)
                        {
                            stopping.ThrowIfCancellationRequested();
                            await TryExpirePracticeLinkAsync(() => ExpireExamPracticeAsync(drive, attempt.AttemptId, attempt.StudentId));
                        }
                    }
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Trace.TraceWarning("Practice link expiry query failed: {0}", ex.GetType().Name);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), stopping);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        private static async Task TryExpirePracticeLinkAsync(Func<Task> expire)
        {
            try
            {
                await expire();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Practice link revocation will be retried: {0}", ex.GetType().Name);
            }
        }

        private static async Task ExpireStandalonePracticeAsync(IPracticeFileStorage drive, int id)
        {
            using (var db = new ItExamDbContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                await PracticeWorkspaceService.LockPracticeForUpdateAsync(db, id);
                var practice = await db.StudentPractices.FindAsync(id);
                DateTime now = DateTime.Now;
                if (practice?.PermissionId?.StartsWith(StudentPractice.LinkPermissionPrefix, StringComparison.Ordinal) == true &&
                    practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit && practice.EditExpiresAt <= now)
                {
                    await drive.SetPracticeFileEditableAsync(practice.CloudFileId, practice.PermissionId, editable: false);
                    PracticeWorkspaceService.MarkPracticeClosed(practice, now, submitted: true);
                    await db.SaveChangesAsync();
                }
                transaction.Commit();
            }
        }

        private static async Task ExpireExamPracticeAsync(IPracticeFileStorage drive, int attemptId, int studentId)
        {
            using (var db = new ItExamDbContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                if (!(await ExamWorkflowService.LockStudentAttemptIdAsync(db, attemptId, studentId)).HasValue)
                    return;

                DateTime now = DateTime.Now;
                var artifacts = await db.ExamPracticeArtifacts.Where(a => a.AttemptId == attemptId &&
                    a.EditUrl != null && a.PermissionId.StartsWith(StudentPractice.LinkPermissionPrefix) &&
                    (a.Attempt.Status != ExamAttemptStatus.Doing || a.Attempt.ExpiresAt <= now)).ToListAsync();
                foreach (var artifact in artifacts)
                {
                    await TryExpirePracticeLinkAsync(async () =>
                    {
                        await drive.SetPracticeFileEditableAsync(artifact.CloudFileId, artifact.PermissionId, editable: false);
                        artifact.EditUrl = null;
                    });
                }
                await db.SaveChangesAsync();
                transaction.Commit();
            }
        }
    }
}
