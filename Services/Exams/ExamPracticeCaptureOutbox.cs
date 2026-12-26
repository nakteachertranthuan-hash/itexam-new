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

        // Capture/publication requires the canonical school/student/attempt relationship.
        // The historical class snapshot is authoritative across a later student transfer.
        internal static bool CanContainKnownArtifact(ExamPracticeArtifact artifact, ExamAttempt attempt = null)
        {
            attempt = attempt ?? artifact?.Attempt;
            return artifact != null && attempt?.Exam != null && attempt.Id == artifact.AttemptId &&
                attempt.StudentId == artifact.StudentId &&
                (!attempt.Exam.SchoolId.HasValue || attempt.Exam.SchoolId.Value == artifact.SchoolId);
        }

        internal static bool CanCaptureScopedArtifact(ExamPracticeArtifact artifact, ExamAttempt attempt = null)
        {
            attempt = attempt ?? artifact?.Attempt;
            return CanContainKnownArtifact(artifact, attempt) && attempt.Exam.SchoolId == artifact.SchoolId &&
                ExamWorkflowService.HasResolvedExpirySchool(attempt) && IsSubmitted(attempt.Status) && !attempt.VoidedAtUtc.HasValue;
        }

        private static Task<ExamAttempt> LoadAttemptScopeAsync(ItExamDbContext db, ExamPracticeArtifact artifact,
            CancellationToken stopping = default) =>
            db.ExamAttempts.Include(a => a.Exam).Include(a => a.Student).Include(a => a.SchoolClass)
                .SingleOrDefaultAsync(a => a.Id == artifact.AttemptId, stopping);

        internal static IQueryable<ExamPracticeArtifact> IncludeScope(IQueryable<ExamPracticeArtifact> artifacts) =>
            artifacts.Include(a => a.Attempt.Exam).Include(a => a.Attempt.Student).Include(a => a.Attempt.SchoolClass);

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
            if (capture)
            {
                // The tracked attempt may have just transitioned to Submitted in this same
                // transaction; use its canonical scope without reinterpreting old history.
                var attempt = await LoadAttemptScopeAsync(db, artifact);
                if (!CanCaptureScopedArtifact(artifact, attempt))
                {
                    artifact.SubmittedViewerError = ExamPracticeCaptureWorker.ScopeHoldMessage;
                    if (!CanContainKnownArtifact(artifact, attempt) || artifact.AppType == WorkspaceAppType.DrawIO)
                        return false;
                    capture = false; // known native containment only; preserve prior evidence
                }
            }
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
            var attempt = await LoadAttemptScopeAsync(db, artifact, stopping);
            if (!CanContainKnownArtifact(artifact, attempt))
            {
                artifact.SubmittedViewerError = ExamPracticeCaptureWorker.ScopeHoldMessage;
                return;
            }
            if (capture && !CanCaptureScopedArtifact(artifact, attempt))
            {
                artifact.SubmittedViewerError = ExamPracticeCaptureWorker.ScopeHoldMessage;
                capture = false;
            }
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
                artifact.DriveVerificationCutoff = CaptureCutoff(artifact, attempt.SubmitTime, attempt.ExpiresAt, useLegacyCutoff: true);
        }

        internal static async Task SweepAsync(CancellationToken stopping)
        {
            if (QaIsolation.Enabled) return;
            using (var db = ExamPracticeCaptureWorker.OpenDb())
            {
                DateTime now = DateTime.Now;
                var candidates = await db.ExamPracticeArtifacts.AsNoTracking()
                    .Where(a => a.AppType != WorkspaceAppType.DrawIO && a.CloudFileId != null &&
                        a.Attempt.StudentId == a.StudentId &&
                        (!a.Attempt.Exam.SchoolId.HasValue || a.Attempt.Exam.SchoolId.Value == a.SchoolId) &&
                        ((a.Attempt.Status == ExamAttemptStatus.Doing && a.Attempt.ExpiresAt <= now && a.DriveLockedAt == null) ||
                         ((a.Attempt.Status == ExamAttemptStatus.Submitted || a.Attempt.Status == ExamAttemptStatus.TimeoutSubmitted) &&
                          a.Attempt.VoidedAtUtc == null && (a.DriveLockedAt == null ||
                           (a.CapturedAt == null && a.CaptureError == null && a.Attempt.Exam.SchoolId == a.SchoolId &&
                            a.Attempt.Student.Id == a.StudentId && (a.Attempt.ClassId.HasValue
                              ? a.Attempt.SchoolClass.Id == a.Attempt.ClassId.Value && a.Attempt.SchoolClass.SchoolId == a.SchoolId
                              : a.Attempt.Student.SchoolId == a.SchoolId))))) &&
                        !db.ExamPracticeCaptureJobs.Any(j => j.ArtifactId == a.Id))
                    .OrderBy(a => a.Id).Take(60).Select(a => new { a.Id, a.AttemptId }).ToListAsync(stopping);

                foreach (var candidate in candidates)
                {
                    stopping.ThrowIfCancellationRequested();
                    using (var work = ExamPracticeCaptureWorker.OpenDb())
                    using (var transaction = work.Database.BeginTransaction())
                    {
                        await LockAttemptAsync(work, candidate.AttemptId, stopping);
                        var artifact = await IncludeScope(DriveArtifacts(work, candidate.AttemptId))
                            .SingleOrDefaultAsync(a => a.Id == candidate.Id, stopping);
                        if (!CanContainKnownArtifact(artifact))
                            continue;
                        var attempt = artifact.Attempt;
                        bool capture = CanCaptureScopedArtifact(artifact) && artifact.CapturedAt == null && artifact.CaptureError == null;
                        bool expiryLock = artifact.DriveLockedAt == null &&
                            ((attempt.Status == ExamAttemptStatus.Doing && attempt.ExpiresAt <= DateTime.Now) ||
                             (IsSubmitted(attempt.Status) && !attempt.VoidedAtUtc.HasValue));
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
