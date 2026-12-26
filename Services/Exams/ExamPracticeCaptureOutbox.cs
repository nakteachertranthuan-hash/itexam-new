using System;
using System.Data.Entity;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Data;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Exams
{
    internal static class ExamPracticeCaptureOutbox
    {
        internal static IQueryable<ExamPracticeArtifact> DriveArtifacts(ItExamDbContext db, int attemptId)
        {
            return db.ExamPracticeArtifacts.Where(a => a.AttemptId == attemptId &&
                a.AppType != WorkspaceAppType.DrawIO && a.CloudFileId != null);
        }

        internal static bool IsSubmitted(ExamAttemptStatus status)
        {
            return status == ExamAttemptStatus.Submitted || status == ExamAttemptStatus.TimeoutSubmitted;
        }

        internal static DateTime Cutoff(DateTime? submitTime, DateTime expiresAt)
        {
            return submitTime.HasValue && submitTime.Value < expiresAt ? submitTime.Value : expiresAt;
        }

        internal static DateTime CaptureCutoff(ExamPracticeArtifact artifact, DateTime? submitTime, DateTime expiresAt,
            bool useLegacyCutoff)
        {
            return artifact.DriveVerificationCutoff ?? (useLegacyCutoff
                ? ExamPracticeRules.SubmissionCutoff(submitTime, expiresAt, artifact.DriveLockedAt, artifact.CapturedAt)
                : Cutoff(submitTime, expiresAt));
        }

        internal static async Task<bool> EnqueueAsync(ItExamDbContext db, ExamPracticeArtifact artifact,
            DateTime? submitTime, DateTime expiresAt, bool capture, bool retryFailed = false, bool useLegacyCutoff = false)
        {
            QaIsolation.ThrowIfEnabled();
            await db.Database.SqlQuery<int>("SELECT ArtifactId FROM dbo.ExamPracticeCaptureJobs WITH (UPDLOCK) WHERE ArtifactId = @p0", artifact.Id)
                .ToListAsync();
            var job = await db.ExamPracticeCaptureJobs.FindAsync(artifact.Id);
            bool publicationRetry = capture && retryFailed &&
                ((artifact.DriveVerificationCutoff.HasValue && ExamPracticeCaptureWorker.HasCaptureEvidence(artifact)) ||
                 (artifact.AppType == WorkspaceAppType.DrawIO && artifact.CapturedAt.HasValue &&
                  !string.IsNullOrWhiteSpace(artifact.DrawingFileId))) && !artifact.SubmittedViewerVerifiedAtUtc.HasValue;
            if (job != null && ((!capture || job.CaptureRequested) &&
                (!retryFailed || (!job.FailedAtUtc.HasValue && !(publicationRetry && !job.AvailableAtUtc.HasValue && !job.LeaseToken.HasValue)))))
                return false;

            if (job == null)
            {
                job = new ExamPracticeCaptureJob { ArtifactId = artifact.Id, Artifact = artifact };
                db.ExamPracticeCaptureJobs.Add(job);
            }

            if (capture && artifact.AppType != WorkspaceAppType.DrawIO)
            {
                artifact.DriveVerificationCutoff = CaptureCutoff(artifact, submitTime, expiresAt, useLegacyCutoff);
                if (!publicationRetry)
                {
                    artifact.DriveVerifiedAtUtc = null;
                    artifact.DriveVerifiedModifiedUtc = null;
                    artifact.DriveVerifiedRevisionId = null;
                }
            }
            if (capture)
            {
                artifact.SubmittedViewerVerifiedAtUtc = null;
                artifact.SubmittedViewerError = null;
            }

            job.CaptureRequested = capture;
            if (!job.LeaseToken.HasValue || job.LeaseUntilUtc <= DateTime.UtcNow)
            {
                job.Attempts = 0;
                job.PublicationAttempts = 0;
                job.PublicationOnly = publicationRetry;
                job.AvailableAtUtc = DateTime.UtcNow;
                job.LeaseToken = null;
                job.LeaseUntilUtc = null;
            }
            job.FailedAtUtc = null;
            return true;
        }

        internal static async Task RearmAfterStaleGrantAsync(ItExamDbContext db, ExamPracticeArtifact artifact,
            bool capture, CancellationToken stopping)
        {
            QaIsolation.ThrowIfEnabled();
            await db.Database.SqlQuery<int>("SELECT ArtifactId FROM dbo.ExamPracticeCaptureJobs WITH (UPDLOCK, HOLDLOCK) WHERE ArtifactId=@p0",
                artifact.Id).ToListAsync(stopping);
            var job = await db.ExamPracticeCaptureJobs.FindAsync(stopping, artifact.Id);
            if (job == null)
            {
                job = new ExamPracticeCaptureJob { ArtifactId = artifact.Id, Artifact = artifact };
                db.ExamPracticeCaptureJobs.Add(job);
            }
            job.CaptureRequested = capture;
            job.Attempts = 0;
            job.PublicationAttempts = 0;
            job.PublicationOnly = false;
            job.AvailableAtUtc = DateTime.UtcNow;
            job.FailedAtUtc = null;
            // Fence any completion whose readback predated the possible stale grant.
            job.LeaseToken = null;
            job.LeaseUntilUtc = null;
            if (capture)
                artifact.DriveVerificationCutoff = CaptureCutoff(artifact, artifact.Attempt.SubmitTime, artifact.Attempt.ExpiresAt, useLegacyCutoff: true);
        }

        internal static async Task SweepAsync(CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return;
            using (var db = new ItExamDbContext())
            {
                DateTime now = DateTime.Now;
                var candidates = await db.ExamPracticeArtifacts.AsNoTracking()
                    .Where(a => a.AppType != WorkspaceAppType.DrawIO && a.CloudFileId != null &&
                        ((a.Attempt.Status == ExamAttemptStatus.Doing && a.Attempt.ExpiresAt <= now && a.DriveLockedAt == null) ||
                         ((a.Attempt.Status == ExamAttemptStatus.Submitted || a.Attempt.Status == ExamAttemptStatus.TimeoutSubmitted) &&
                          a.Attempt.VoidedAtUtc == null && a.CapturedAt == null && a.CaptureError == null)) &&
                        !db.ExamPracticeCaptureJobs.Any(j => j.ArtifactId == a.Id))
                    .OrderBy(a => a.Id).Take(60).Select(a => new { a.Id, a.AttemptId }).ToListAsync(stopping);

                foreach (var candidate in candidates)
                {
                    stopping.ThrowIfCancellationRequested();
                    using (var work = new ItExamDbContext())
                    using (var transaction = work.Database.BeginTransaction())
                    {
                        await LockAttemptAsync(work, candidate.AttemptId, stopping);
                        var artifact = await DriveArtifacts(work, candidate.AttemptId).Include(a => a.Attempt)
                            .SingleOrDefaultAsync(a => a.Id == candidate.Id, stopping);
                        if (artifact == null)
                            continue;
                        var attempt = artifact.Attempt;
                        bool capture = IsSubmitted(attempt.Status) && !attempt.VoidedAtUtc.HasValue &&
                            artifact.CapturedAt == null && artifact.CaptureError == null;
                        bool expiryLock = attempt.Status == ExamAttemptStatus.Doing && attempt.ExpiresAt <= DateTime.Now &&
                            artifact.DriveLockedAt == null;
                        if ((capture || expiryLock) && await EnqueueAsync(work, artifact, attempt.SubmitTime, attempt.ExpiresAt,
                            capture, useLegacyCutoff: capture))
                            await work.SaveChangesAsync(stopping);
                        transaction.Commit();
                    }
                }
            }
        }

        internal static Task<System.Collections.Generic.List<int>> LockAttemptAsync(ItExamDbContext db, int attemptId, CancellationToken stopping)
        {
            return db.Database.SqlQuery<int>("SELECT Id FROM dbo.ExamAttempts WITH (UPDLOCK) WHERE Id = @p0", attemptId)
                .ToListAsync(stopping);
        }
    }
}
