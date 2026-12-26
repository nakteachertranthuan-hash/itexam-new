using System;
using System.Data;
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
        internal static Func<ItExamDbContext> OpenDb = () => new ItExamDbContext();
        internal const string ScopeHoldMessage = "Phạm vi hoặc phiên bản bài thực hành chưa được xác minh. Chưa công bố tệp.";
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
            using (var db = OpenDb())
            using (var claimTransaction = db.Database.BeginTransaction(IsolationLevel.ReadCommitted))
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
                claimTransaction.Commit();
            }
            if (claim == null) return false;
            using (var db = OpenDb())
            {
                artifact = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts.AsNoTracking())
                    .SingleOrDefaultAsync(a => a.Id == claim.ArtifactId, stopping);
            }
            if (artifact == null)
                return true;

            bool scopeDenied = !ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact) ||
                ((claim.CaptureRequested || ExamPracticeCaptureOutbox.IsSubmitted(artifact.Attempt.Status) ||
                  !artifact.Attempt.Exam.SchoolId.HasValue) && !ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact));
            string error = scopeDenied ? ScopeHoldMessage : CaptureFailure;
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
                        error = await ProcessScopedDriveAsync(storage, artifact, capture,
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

            await CompleteAsync(claim, token, artifact, error, scopeDenied || error == ScopeHoldMessage, stopping);
            return true;
        }

        internal static async Task<bool> ScopeStillCurrentAsync(ExamPracticeArtifact original, CancellationToken stopping)
        {
            using (var db = OpenDb())
            {
                var current = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts.AsNoTracking())
                    .SingleOrDefaultAsync(a => a.Id == original.Id, stopping);
                return SameArtifactVersion(original, current) && ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(current);
            }
        }

        private static bool SameArtifactVersion(ExamPracticeArtifact original, ExamPracticeArtifact current) =>
            current != null && original.StudentId == current.StudentId && original.SchoolId == current.SchoolId &&
            original.AttemptId == current.AttemptId && original.AppType == current.AppType &&
            string.Equals(original.CloudFileId, current.CloudFileId, StringComparison.Ordinal) &&
            string.Equals(original.DrawingFileId, current.DrawingFileId, StringComparison.Ordinal) &&
            string.Equals(original.PermissionId, current.PermissionId, StringComparison.Ordinal) &&
            original.DriveVerificationCutoff == current.DriveVerificationCutoff;

        internal static async Task<string> ProcessScopedDriveAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact,
            bool capture, bool archivePdf, CancellationToken stopping, bool submitted = false, bool publicationOnly = false)
        {
            // Mismatched artifact identity is not a known file; do not mutate it at all.
            if (!ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact)) return ScopeHoldMessage;
            if ((capture || submitted) && !ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact))
            {
                // School-less/history-unresolved known native file still requires containment.
                await ProcessDriveAsync(storage, artifact, false, false, stopping);
                return ScopeHoldMessage;
            }
            return await ProcessDriveAsync(storage, artifact, capture, archivePdf, stopping, submitted, publicationOnly,
                ct => ScopeStillCurrentAsync(artifact, ct));
        }

        internal static async Task<string> ProcessDriveAsync(IPracticeFileStorage storage, ExamPracticeArtifact artifact,
            bool capture, bool archivePdf, CancellationToken stopping, bool submitted = false, bool publicationOnly = false,
            Func<CancellationToken, Task<bool>> verifyScope = null)
        {
            await DriveSlots.WaitAsync(stopping);
            try
            {
                if (artifact.AppType == WorkspaceAppType.DrawIO)
                {
                    if (submitted || capture)
                    {
                        if (verifyScope != null && !await verifyScope(stopping)) return ScopeHoldMessage;
                        await ExamPracticeService.TryPublishSubmittedArtifactAsync(storage, artifact);
                        if (verifyScope != null && !await verifyScope(stopping)) return ScopeHoldMessage;
                    }
                    return null;
                }
                bool wasLocked = artifact.DriveLockedAt.HasValue;
                if (!wasLocked)
                    await ExamPracticeService.LockDriveArtifactAsync(storage, artifact);
                if (!capture)
                    return null;
                if (verifyScope != null && !await verifyScope(stopping)) return ScopeHoldMessage;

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
                if (verifyScope != null && !await verifyScope(stopping)) return ScopeHoldMessage;
                await ExamPracticeService.TryPublishSubmittedArtifactAsync(storage, artifact);
                if (verifyScope != null && !await verifyScope(stopping)) return ScopeHoldMessage;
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
            using (var db = OpenDb())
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

        private static async Task CompleteAsync(Claim claim, Guid token, ExamPracticeArtifact result, string error, bool scopeDenied, CancellationToken stopping)
        {
            bool failed = false;
            using (var db = OpenDb())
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
                var artifact = await ExamPracticeCaptureOutbox.IncludeScope(db.ExamPracticeArtifacts)
                    .SingleOrDefaultAsync(a => a.Id == claim.ArtifactId, stopping);
                if (artifact == null) return;
                bool sameVersion = SameArtifactVersion(result, artifact);
                bool known = ExamPracticeCaptureOutbox.CanContainKnownArtifact(artifact);
                if (scopeDenied || !known || (claim.CaptureRequested && !ExamPracticeCaptureOutbox.CanCaptureScopedArtifact(artifact)))
                {
                    // Preserve every existing capture/answer/grade/revision/receipt. Only a
                    // matching known containment result can mark the old edit route closed.
                    if (known && sameVersion && result.DriveLockedAt.HasValue)
                    {
                        artifact.DriveLockedAt = result.DriveLockedAt;
                        artifact.EditUrl = null;
                    }
                    artifact.SubmittedViewerError = ScopeHoldMessage;
                    job.LeaseToken = null;
                    job.LeaseUntilUtc = null;
                    job.FailedAtUtc = job.FailedAtUtc ?? DateTime.UtcNow;
                    job.AvailableAtUtc = known && artifact.AppType != WorkspaceAppType.DrawIO && !artifact.DriveLockedAt.HasValue
                        ? DateTime.UtcNow.Add(LockRetryDelay) : (DateTime?)null;
                    await db.SaveChangesAsync(stopping);
                    transaction.Commit();
                    return;
                }
                if (!sameVersion)
                {
                    // A changed file/cutoff is not the result we verified. Leave current evidence
                    // untouched and let the current target get a new lease/check.
                    job.LeaseToken = null;
                    job.LeaseUntilUtc = null;
                    job.AvailableAtUtc = DateTime.UtcNow;
                    job.Attempts = 0;
                    job.PublicationOnly = false;
                    await db.SaveChangesAsync(stopping);
                    transaction.Commit();
                    return;
                }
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
                    if (claim.CaptureRequested)
                    {
                        artifact.CaptureError = null;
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
