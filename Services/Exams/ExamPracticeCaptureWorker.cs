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
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Exams
{
    internal sealed class ExamPracticeCaptureWorker : IRegisteredObject
    {
        internal const int MaxAttempts = 5;
        private const int DriveConcurrency = 6;
        private const int LeaseSeconds = 120;
        private static readonly TimeSpan LockRetryDelay = TimeSpan.FromMinutes(5);
        private const string CaptureFailure = "Chưa thể khóa hoặc xác minh bài làm trên Google Drive. Vui lòng thử lại.";
        private static readonly SemaphoreSlim DriveSlots = new SemaphoreSlim(DriveConcurrency, DriveConcurrency);
        private static int _running;
        private static int _started;
        private static DateTime _nextSweepUtc;
        private readonly Timer _timer;

        private ExamPracticeCaptureWorker()
        {
            _timer = new Timer(_ => Wake(), null, Timeout.Infinite, Timeout.Infinite);
            HostingEnvironment.RegisterObject(this);
            _timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(5));
        }

        internal static void Start()
        {
            if (QaIsolation.Enabled) return;
            if (HostingEnvironment.IsHosted && Interlocked.Exchange(ref _started, 1) == 0)
                _ = new ExamPracticeCaptureWorker();
        }

        public void Stop(bool immediate)
        {
            _timer.Dispose();
            HostingEnvironment.UnregisterObject(this);
        }

        internal static void Wake()
        {
            if (QaIsolation.Enabled) return;
            if (!HostingEnvironment.IsHosted || Interlocked.Exchange(ref _running, 1) != 0)
                return;
            try
            {
                HostingEnvironment.QueueBackgroundWorkItem(RunAsync);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _running, 0);
                Trace.TraceWarning("Exam Drive outbox wake failed: {0}", ex.GetType().Name);
            }
        }

        private static async Task RunAsync(CancellationToken stopping)
        {
            try
            {
                if (QaIsolation.Enabled) return;
                if (DateTime.UtcNow >= _nextSweepUtc)
                {
                    await ExamPracticeCaptureOutbox.SweepAsync(stopping);
                    _nextSweepUtc = DateTime.UtcNow.AddSeconds(15);
                }
                var storage = new GoogleDriveStorageProvider();
                await Task.WhenAll(Enumerable.Range(0, DriveConcurrency).Select(async _ =>
                {
                    for (int i = 0; i < 10 && !stopping.IsCancellationRequested; i++)
                    {
                        if (!await ProcessNextAsync(storage, stopping))
                            break;
                    }
                }));
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                Trace.TraceError("Exam Drive outbox worker failed: {0}", ex.GetType().Name);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        }

        private sealed class Claim
        {
            public int ArtifactId { get; set; }
            public int Attempts { get; set; }
            public bool CaptureRequested { get; set; }
            public bool PublicationOnly { get; set; }
        }

        internal static async Task<bool> ProcessNextAsync(IPracticeFileStorage storage, CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return false;
            Guid token = Guid.NewGuid();
            Claim claim;
            ExamPracticeArtifact artifact;
            using (var db = new ItExamDbContext())
            {
                claim = await db.Database.SqlQuery<Claim>(@"
;WITH next_job AS (
    SELECT TOP (1) j.* FROM dbo.ExamPracticeCaptureJobs j WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
    WHERE j.AvailableAtUtc <= SYSUTCDATETIME() AND (j.LeaseUntilUtc IS NULL OR j.LeaseUntilUtc <= SYSUTCDATETIME())
      AND NOT EXISTS (SELECT 1 FROM dbo.PracticeDriveJobs opening
          WHERE opening.Kind = 5 AND opening.TargetId = j.ArtifactId
            AND (opening.AvailableAtUtc IS NOT NULL OR opening.LeaseToken IS NOT NULL))
    ORDER BY j.AvailableAtUtc, j.ArtifactId
)
UPDATE next_job SET Attempts=CASE WHEN Attempts < @p2 THEN Attempts+1 ELSE @p2 END,
    LeaseToken=@p0, LeaseUntilUtc=DATEADD(second, @p1, SYSUTCDATETIME())
OUTPUT inserted.ArtifactId, inserted.Attempts, inserted.CaptureRequested, inserted.PublicationOnly;", token, LeaseSeconds, MaxAttempts + 1)
                    .SingleOrDefaultAsync(stopping);
                if (claim == null)
                    return false;
                artifact = await db.ExamPracticeArtifacts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == claim.ArtifactId, stopping);
            }
            if (artifact == null)
                return true;

            string error = CaptureFailure;
            bool capture = claim.CaptureRequested && claim.Attempts <= MaxAttempts;
            if (claim.Attempts <= MaxAttempts || !artifact.DriveLockedAt.HasValue)
            {
                using (var operation = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                using (var renewing = CancellationTokenSource.CreateLinkedTokenSource(stopping))
                using (var fence = new DriveMutationLease(ct => RenewLeaseOnceAsync(claim.ArtifactId, token, ct), operation.Token))
                {
                    Task heartbeat = RenewLeaseAsync(claim.ArtifactId, token, renewing.Token, operation);
                    try
                    {
                        await DriveMutationLease.CheckAsync(true, operation.Token);
                        error = await ProcessDriveAsync(storage, artifact, capture,
                            PracticeStorageSettings.AutoCapturePracticePdf, operation.Token, submitted: claim.CaptureRequested,
                            publicationOnly: claim.PublicationOnly && claim.CaptureRequested);
                        await DriveMutationLease.CheckAsync(true, operation.Token);
                    }
                    catch (DriveMutationLeaseLostException)
                    {
                        return true;
                    }
                    catch (OperationCanceledException) when (operation.IsCancellationRequested && !stopping.IsCancellationRequested)
                    {
                        return true;
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException && stopping.IsCancellationRequested))
                    {
                        if (DriveBusyException.IsBusy(ex)) error = DriveBusyException.UserMessage;
                        Trace.TraceWarning("Exam Drive operation failed: artifactId={0}; try={1}; exception={2}",
                            claim.ArtifactId, claim.Attempts, ex.GetType().Name);
                    }
                    finally
                    {
                        renewing.Cancel();
                        await heartbeat;
                    }
                }
            }

            await CompleteAsync(claim, token, artifact, error, stopping);
            return true;
        }

        internal static async Task<string> ProcessDriveAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact,
            bool capture, bool archivePdf, CancellationToken stopping, bool submitted = false, bool publicationOnly = false)
        {
            await DriveSlots.WaitAsync(stopping);
            try
            {
                if (artifact.AppType == WorkspaceAppType.DrawIO)
                {
                    if (submitted || capture)
                        await ExamPracticeService.TryPublishSubmittedArtifactAsync(storage, artifact);
                    return null;
                }
                bool wasLocked = artifact.DriveLockedAt.HasValue;
                if (!wasLocked)
                    await ExamPracticeService.LockDriveArtifactAsync(storage, artifact);
                if (!capture)
                    return null;

                // After capture was committed, retries for reader publication must not discard or
                // overwrite the capture timestamp/revision. Only first capture (or explicit recheck)
                // verifies/stores the evidence. Publication will still re-read the remote ACL.
                if (publicationOnly && wasLocked && artifact.DriveVerificationCutoff.HasValue && HasCaptureEvidence(artifact))
                {
                    // Independently verify the *same* revision/modified timestamp against the persisted
                    // cutoff, but never replace verified capture evidence just to publish a reader.
                    try
                    {
                        var current = await storage.VerifyPracticeFileAsync(artifact.CloudFileId, artifact.DriveVerificationCutoff.Value);
                        if (current.Error != null || !current.ModifiedUtc.HasValue ||
                            current.ModifiedUtc != artifact.DriveVerifiedModifiedUtc ||
                            !string.Equals(current.RevisionId, artifact.DriveVerifiedRevisionId, StringComparison.Ordinal))
                        {
                            artifact.SubmittedViewerVerifiedAtUtc = null;
                            artifact.SubmittedViewerError = "Tệp Google Drive không còn khớp với phiên bản bài đã xác minh.";
                            return null;
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        artifact.SubmittedViewerVerifiedAtUtc = null;
                        artifact.SubmittedViewerError = DriveBusyException.IsBusy(ex) ?
                            DriveBusyException.UserMessage : "Chưa thể xác minh lại phiên bản để cấp quyền chỉ xem.";
                        return null;
                    }
                }
                else
                {
                    var verification = await storage.VerifyPracticeFileAsync(artifact.CloudFileId, artifact.DriveVerificationCutoff.Value);
                    ExamPracticeService.StoreDriveVerification(artifact, verification);
                    if (artifact.CaptureError != null)
                        return artifact.CaptureError;
                    artifact.CapturedAt = artifact.CapturedAt ?? DateTime.Now;
                }
                await ExamPracticeService.TryPublishSubmittedArtifactAsync(storage, artifact);
                if (archivePdf && !(artifact.Content?.Length > 0 &&
                    string.Equals(artifact.ContentType, "application/pdf", StringComparison.OrdinalIgnoreCase)))
                    await ExamPracticeService.CapturePdfArchiveAsync(storage, artifact);
                return null;
            }
            finally
            {
                DriveSlots.Release();
            }
        }

        private static async Task<bool> RenewLeaseOnceAsync(int artifactId, Guid token, CancellationToken stopping)
        {
            using (var db = new ItExamDbContext())
            {
                return await db.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.ExamPracticeCaptureJobs SET LeaseUntilUtc=DATEADD(second, @p2, SYSUTCDATETIME())
WHERE ArtifactId=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc > SYSUTCDATETIME();", stopping, artifactId, token, LeaseSeconds) == 1;
            }
        }

        private static async Task RenewLeaseAsync(int artifactId, Guid token, CancellationToken stopping, CancellationTokenSource operation)
        {
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(LeaseSeconds / 4), stopping);
                    if (!await RenewLeaseOnceAsync(artifactId, token, stopping))
                    {
                        operation.Cancel();
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                operation.Cancel();
                Trace.TraceWarning("Exam Drive lease renewal failed: artifactId={0}; exception={1}", artifactId, ex.GetType().Name);
            }
        }

        private static async Task CompleteAsync(Claim claim, Guid token, ExamPracticeArtifact result, string error, CancellationToken stopping)
        {
            bool failed = false;
            using (var db = new ItExamDbContext())
            using (var transaction = db.Database.BeginTransaction())
            {
                await ExamPracticeCaptureOutbox.LockAttemptAsync(db, result.AttemptId, stopping);
                int? owned = await db.Database.SqlQuery<int?>(@"
SELECT ArtifactId FROM dbo.ExamPracticeCaptureJobs WITH (UPDLOCK)
WHERE ArtifactId=@p0 AND LeaseToken=@p1 AND LeaseUntilUtc > SYSUTCDATETIME();", claim.ArtifactId, token)
                    .SingleOrDefaultAsync(stopping);
                if (!owned.HasValue)
                    return;
                var job = await db.ExamPracticeCaptureJobs.FindAsync(stopping, claim.ArtifactId);
                var artifact = await db.ExamPracticeArtifacts.FindAsync(stopping, claim.ArtifactId);
                if (result.DriveLockedAt.HasValue)
                {
                    artifact.DriveLockedAt = result.DriveLockedAt;
                    artifact.EditUrl = null;
                    var reopen = await PracticeDriveQueue.FindForUpdateAsync(db, PracticeDriveJobKind.ReopenExamFile, artifact.Id);
                    if (reopen != null && !PracticeDriveQueue.IsReopenPending(reopen))
                        db.PracticeDriveJobs.Remove(reopen);
                }
                artifact.UpdatedAt = DateTime.Now;
                DateTime now = DateTime.UtcNow;
                job.LeaseToken = null;
                job.LeaseUntilUtc = null;

                if (claim.CaptureRequested != job.CaptureRequested ||
                    (error == null && claim.CaptureRequested && claim.Attempts > MaxAttempts))
                {
                    job.Attempts = 0;
                    job.PublicationAttempts = 0;
                    job.PublicationOnly = false;
                    job.AvailableAtUtc = now;
                    if (artifact.DriveLockedAt.HasValue)
                        job.FailedAtUtc = null;
                }
                else if (error == null)
                {
                    job.AvailableAtUtc = null;
                    job.FailedAtUtc = null;
                    artifact.CaptureError = null;
                    if (claim.CaptureRequested)
                    {
                        artifact.CapturedAt = result.CapturedAt;
                        artifact.DriveVerifiedAtUtc = result.DriveVerifiedAtUtc;
                        artifact.DriveVerifiedModifiedUtc = result.DriveVerifiedModifiedUtc;
                        artifact.DriveVerifiedRevisionId = result.DriveVerifiedRevisionId;
                        artifact.Content = result.Content;
                        artifact.ContentType = result.ContentType;
                        artifact.SubmittedViewerVerifiedAtUtc = result.SubmittedViewerVerifiedAtUtc;
                        artifact.SubmittedViewerError = result.SubmittedViewerError;
                        if (result.SubmittedViewerError != null)
                            failed = SchedulePublicationFailure(job, now);
                        else
                        {
                            job.PublicationAttempts = 0;
                            job.PublicationOnly = false;
                        }
                    }
                }
                else
                {
                    failed = ScheduleFailure(job, artifact, claim.Attempts, now, error);
                }

                await db.SaveChangesAsync(stopping);
                transaction.Commit();
            }
            if (failed)
                Trace.TraceError("Exam Drive {0} exhausted retries: attemptId={1}; artifactId={2}",
                    result.SubmittedViewerError != null && error == null ? "publication" : "capture",
                    result.AttemptId, claim.ArtifactId);
        }

        internal static bool HasCaptureEvidence(ExamPracticeArtifact artifact) =>
            artifact.DriveLockedAt.HasValue && artifact.CapturedAt.HasValue && artifact.DriveVerifiedAtUtc.HasValue &&
            string.IsNullOrWhiteSpace(artifact.CaptureError);

        internal static bool SchedulePublicationFailure(ExamPracticeCaptureJob job, DateTime now)
        {
            // Reset capture budget for the independently retried publication, preserving verified
            // content. A failed publication has its own bounded attempts and never sets CaptureError.
            job.Attempts = 0;
            job.PublicationOnly = true;
            if (job.PublicationAttempts < MaxAttempts)
                job.PublicationAttempts++;
            if (job.PublicationAttempts < MaxAttempts)
            {
                job.AvailableAtUtc = now.Add(RetryDelay(job.PublicationAttempts));
                job.FailedAtUtc = null;
                return false;
            }
            bool firstFailure = !job.FailedAtUtc.HasValue;
            job.AvailableAtUtc = null;
            job.FailedAtUtc = job.FailedAtUtc ?? now;
            return firstFailure;
        }

        internal static bool ScheduleFailure(ExamPracticeCaptureJob job, ExamPracticeArtifact artifact,
            int attempts, DateTime now, string error)
        {
            if (attempts < MaxAttempts)
            {
                job.AvailableAtUtc = now.Add(RetryDelay(attempts));
                return false;
            }

            bool firstFailure = !job.FailedAtUtc.HasValue;
            job.AvailableAtUtc = artifact.DriveLockedAt.HasValue ? (DateTime?)null : now.Add(LockRetryDelay);
            job.FailedAtUtc = job.FailedAtUtc ?? now;
            artifact.CaptureError = error;
            artifact.DriveVerifiedAtUtc = null;
            artifact.DriveVerifiedModifiedUtc = null;
            artifact.DriveVerifiedRevisionId = null;
            artifact.SubmittedViewerVerifiedAtUtc = null;
            return firstFailure;
        }

        internal static TimeSpan RetryDelay(int attempt)
        {
            return TimeSpan.FromSeconds(5 * Math.Pow(2, attempt - 1));
        }
    }
}
