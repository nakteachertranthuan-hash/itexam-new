// Grade-only pure policy. No controller or worker invokes the dormant primitive.
using System;
using System.Globalization;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Practices
{
    internal sealed class PracticeGradeValue
    {
        internal decimal? Score { get; }
        internal string Feedback { get; }
        internal PracticeGradeValue(decimal? score, string feedback)
        { Score = score; Feedback = feedback; }
        internal bool SameAs(PracticeGradeValue other) =>
            other != null && Score == other.Score && string.Equals(Feedback, other.Feedback, StringComparison.Ordinal);
    }

    internal enum PracticeGradeDecision { Reject, SqlOnly, Queue }

    internal sealed class PracticeGradePlan
    {
        internal PracticeGradeDecision Decision { get; }
        internal string Message { get; }
        internal PracticeGradePlan(PracticeGradeDecision decision, string message = null)
        { Decision = decision; Message = message; }
    }

    // Exact prior grade values and the separate monotonic revision. Existing legacy
    // timestamps are opaque CAS values; do not convert/reinterpret stored history.
    internal sealed class PracticeGradeSnapshot
    {
        internal PracticeClosureSnapshot Closure { get; }
        internal long Revision { get; }
        internal decimal? Score { get; }
        internal string Feedback { get; }
        internal int? GradedByUserId { get; }

        internal PracticeGradeSnapshot(PracticeClosureSnapshot closure, long revision, decimal? score, string feedback, int? gradedBy)
        {
            Closure = closure;
            Revision = revision;
            Score = score;
            Feedback = feedback;
            GradedByUserId = gradedBy;
        }
        internal static PracticeGradeSnapshot From(StudentPractice item, long revision) =>
            new PracticeGradeSnapshot(PracticeClosureSnapshot.From(item),revision,item.Score,item.TeacherFeedback,item.GradedByUserId);

        internal bool SameAs(PracticeGradeSnapshot other)
        {
            if (other == null || Revision != other.Revision || Score != other.Score ||
                !string.Equals(Feedback,other.Feedback,StringComparison.Ordinal) || GradedByUserId != other.GradedByUserId)
                return false;
            var a=Closure;var b=other.Closure;
            return a.PracticeId==b.PracticeId && a.StudentId==b.StudentId && a.SchoolId==b.SchoolId &&
                a.TopicId==b.TopicId && a.SubjectId==b.SubjectId && a.ClassId==b.ClassId && a.AppType==b.AppType &&
                a.StorageVersion==b.StorageVersion && a.OpenGeneration==b.OpenGeneration &&
                string.Equals(a.CloudFileId,b.CloudFileId,StringComparison.Ordinal) &&
                string.Equals(a.DrawingFileId,b.DrawingFileId,StringComparison.Ordinal) &&
                string.Equals(a.PermissionId,b.PermissionId,StringComparison.Ordinal) &&
                a.ExpectedEditExpiresAt==b.ExpectedEditExpiresAt && a.ExpectedClosedAt==b.ExpectedClosedAt &&
                a.ExpectedGradedAt==b.ExpectedGradedAt && a.ExpectedStatus==b.ExpectedStatus && a.ExpectedAccessMode==b.ExpectedAccessMode;
        }

        internal bool Matches(StudentPractice item, long currentRevision) =>
            currentRevision == Revision && Closure.Matches(item) && item.Score == Score &&
            string.Equals(item.TeacherFeedback, Feedback, StringComparison.Ordinal) &&
            item.GradedByUserId == GradedByUserId;
    }

    // This policy intentionally does not decide actor access. Production must use
    // actual current DB teacher+school+subject+class predicate (admins denied), on
    // acceptance, remote publication and final apply. It never calls Drive or SQL.
    internal static class PracticeGradePolicy
    {
        internal const string PendingMessage = "Đang xác minh khóa tệp; chưa lưu điểm và nhận xét.";
        internal const string StaleMessage = "Điểm hoặc phiên làm bài đã thay đổi. Hãy tải lại để chấm.";
        internal const string ScopeMessage = "Không thể xác minh phạm vi chấm bài thực hành.";
        internal const string CorruptFileMessage = "Chưa xác minh được tệp bài thực hành. Hãy đối soát trước khi chấm.";
        internal const string LegacyEditMessage = "Tệp cũ còn mở quyền sửa. Hãy liên hệ quản trị viên để chuyển tệp sang chế độ riêng tư.";

        internal static bool TryNormalize(string scoreRaw, string teacherFeedback,
            out PracticeGradeValue value, out string error)
        {
            value = null;
            error = null;
            decimal? score = null;
            if (!string.IsNullOrWhiteSpace(scoreRaw))
            {
                string normalized = scoreRaw.Trim().Replace(',', '.');
                if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out decimal parsed))
                {
                    error = "Giá trị điểm số không hợp lệ. Vui lòng nhập số từ 0 đến 10.";
                    return false;
                }
                if (parsed < 0m || parsed > 10m)
                {
                    error = "Điểm số phải nằm trong khoảng từ 0 đến 10.";
                    return false;
                }
                score = Math.Round(parsed, 2, MidpointRounding.AwayFromZero);
            }
            string feedback = string.IsNullOrWhiteSpace(teacherFeedback) ? null : teacherFeedback.Trim();
            if (feedback != null && feedback.Length > 1000)
            {
                error = "Lời nhận xét không được vượt quá 1000 ký tự.";
                return false;
            }
            value = new PracticeGradeValue(score, feedback);
            return true;
        }

        // Exact idempotent receipt lookup precedes Evaluate. Unknown writer is not
        // equivalent to ordinary conflicting queued work: a ready exact native file
        // can be fenced for containment-only HOLD, never grade ACK on uncertainty.
        internal static PracticeGradePlan Evaluate(StudentPractice item, bool actorAuthorized, bool gradeRevisionMatches,
            bool activePracticeIntent, bool conflictingDriveWork, bool pendingDrawingUpload, bool unresolvedWriter)
        {
            PracticeGradePlan Reject(string msg) => new PracticeGradePlan(PracticeGradeDecision.Reject,msg);
            if (item == null || !actorAuthorized || item.TopicId == null || item.Topic?.SchoolId.HasValue != true)
                return Reject(ScopeMessage);
            if (!Enum.IsDefined(typeof(WorkspaceAppType),item.AppType)) return Reject(CorruptFileMessage);
            if (!gradeRevisionMatches) return Reject(StaleMessage);
            if (activePracticeIntent) return Reject(PendingMessage);
            if (conflictingDriveWork || pendingDrawingUpload)
                return Reject(PracticeClosurePolicy.ConflictingWorkMessage);

            bool open = item.AccessMode == WorkspaceAccessMode.AnyoneCanEdit;
            bool needsPublication = open || item.Status == PracticeStatus.InProgress;
            bool drawing = item.AppType == WorkspaceAppType.DrawIO;
            bool remote;
            if (drawing)
            {
                remote = needsPublication && !string.IsNullOrWhiteSpace(item.DrawingFileId);
                if (unresolvedWriter) return Reject(CorruptFileMessage); // unexpected native writer on drawing target
            }
            else
            {
                bool file = !string.IsNullOrWhiteSpace(item.CloudFileId);
                if (!file && !item.IsPreparingFile) return Reject(CorruptFileMessage);
                if (open && file && !item.UsesPrivateStorage) return Reject(LegacyEditMessage);
                remote = file && item.UsesPrivateStorage && needsPublication;
                // A closed row with active uncertain writer still needs containment proof;
                // never let legacy SQL-only grading make a false success from missing scope.
                if (unresolvedWriter)
                {
                    if (!file || !item.UsesPrivateStorage) return Reject(CorruptFileMessage);
                    remote = true;
                }
            }

            return new PracticeGradePlan(remote ? PracticeGradeDecision.Queue : PracticeGradeDecision.SqlOnly);
        }

        // SQL-only path is an explicit planning result, never inferred from missing
        // verification. Remote grade is monotonic like submit: closure-only ambiguity
        // may retain sticky evidence and apply after fresh exact proof, unknown writer
        // may not. Current teacher scope, lease and full CAS still required.
        internal static bool CanApply(PracticeGradeDecision decision, bool exactCurrent, bool actorAuthorized,
            bool unresolvedWriter, bool verifiedRemote) =>
            decision != PracticeGradeDecision.Reject && exactCurrent && actorAuthorized && !unresolvedWriter &&
            (decision == PracticeGradeDecision.SqlOnly || verifiedRemote);

        internal static bool TryNextRevision(long revision, out long next)
        {
            next = revision;
            if (revision < 0 || revision == long.MaxValue) return false;
            next = revision + 1; return true;
        }

        // Call only after CanApply in exact SQL CAS. Preserve grade-specific historical
        // close timestamp semantics: original GradePracticeAsync never overwrote a
        // pre-existing ClosedOrSubmittedAt. Do not call generic submit Apply (different).
        internal static void ApplyVerified(StudentPractice item, PracticeGradeValue value, int teacherId, DateTime legacyAppliedAt)
        {
            if (item.AccessMode == WorkspaceAccessMode.AnyoneCanEdit &&
                (item.AppType == WorkspaceAppType.DrawIO || item.IsPreparingFile || item.UsesPrivateStorage))
            {
                item.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
                item.EditExpiresAt = null;
                if (!item.ClosedOrSubmittedAt.HasValue) item.ClosedOrSubmittedAt = legacyAppliedAt;
            }
            item.Score = value.Score;
            item.TeacherFeedback = value.Feedback;
            item.GradedAt = legacyAppliedAt;
            item.GradedByUserId = teacherId;
            item.Status = PracticeStatus.Graded;
        }
    }
}
