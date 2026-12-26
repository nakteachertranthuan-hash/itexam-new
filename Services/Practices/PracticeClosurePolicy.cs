using System;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Practices
{
    internal enum PracticeClosureOperation : byte { Pause = 1, Submit = 2 }
    internal enum PracticeClosureDecision { Reject, Ignore, SqlOnly, Queue }
    internal enum PracticeClosureState : byte { Pending = 0, Applied = 1, Hold = 2, Rejected = 3 }

    internal sealed class PracticeClosurePlan
    {
        internal PracticeClosureDecision Decision { get; set; }
        internal PracticeClosureOperation Operation { get; set; }
        internal string Message { get; set; }
    }

    // A logical request identifies both the actual open generation and the same exact
    // target/file/scope. Do not store grades or feedback here or rewrite historical times.
    internal class PracticeClosureSnapshot
    {
        public int PracticeId { get; set; }
        public int StudentId { get; set; }
        public int SchoolId { get; set; }
        public int TopicId { get; set; }
        public int SubjectId { get; set; }
        public int? ClassId { get; set; }
        public int AppType { get; set; }
        public int StorageVersion { get; set; }
        public Guid? OpenGeneration { get; set; }
        public string CloudFileId { get; set; }
        public string DrawingFileId { get; set; }
        public string PermissionId { get; set; }
        // Copied from existing SQL datetime fields exactly; never reinterpret historical data.
        public DateTime? ExpectedEditExpiresAt { get; set; }
        public DateTime? ExpectedClosedAt { get; set; }
        public DateTime? ExpectedGradedAt { get; set; }
        public int ExpectedStatus { get; set; }
        public int ExpectedAccessMode { get; set; }

        internal static PracticeClosureSnapshot From(StudentPractice item) => new PracticeClosureSnapshot
        {
            PracticeId = item.Id,
            StudentId = item.StudentId,
            SchoolId = item.Topic.SchoolId.Value,
            TopicId = item.TopicId.Value,
            SubjectId = item.Topic.SubjectId,
            ClassId = item.ClassId,
            AppType = (int)item.AppType,
            StorageVersion = item.StorageVersion,
            OpenGeneration = item.WorkspaceOpenId,
            CloudFileId = item.CloudFileId,
            DrawingFileId = item.DrawingFileId,
            PermissionId = item.PermissionId,
            ExpectedEditExpiresAt = item.EditExpiresAt,
            ExpectedClosedAt = item.ClosedOrSubmittedAt,
            ExpectedGradedAt = item.GradedAt,
            ExpectedStatus = (int)item.Status,
            ExpectedAccessMode = (int)item.AccessMode
        };

        internal bool Matches(StudentPractice item) => item != null && item.Id == PracticeId &&
            item.StudentId == StudentId && item.TopicId == TopicId && item.Topic?.SchoolId == SchoolId &&
            item.Topic.SubjectId == SubjectId && item.ClassId == ClassId && (int)item.AppType == AppType &&
            item.StorageVersion == StorageVersion && item.WorkspaceOpenId == OpenGeneration &&
            string.Equals(item.CloudFileId, CloudFileId, StringComparison.Ordinal) &&
            string.Equals(item.DrawingFileId, DrawingFileId, StringComparison.Ordinal) &&
            string.Equals(item.PermissionId, PermissionId, StringComparison.Ordinal) &&
            item.EditExpiresAt == ExpectedEditExpiresAt && item.ClosedOrSubmittedAt == ExpectedClosedAt &&
            item.GradedAt == ExpectedGradedAt && (int)item.Status == ExpectedStatus &&
            (int)item.AccessMode == ExpectedAccessMode;
    }

    internal static class PracticeClosurePolicy
    {
        internal const string PendingMessage = "Đang khóa tệp; chưa xác nhận đóng hoặc nộp bài. Hãy thử lại để xác nhận.";
        internal const string HoldMessage = "Quyền chỉnh sửa chưa xác minh được an toàn. Bài vẫn chờ khóa; chưa xác nhận đóng hoặc nộp.";
        internal const string ConflictingWorkMessage = "Tệp hoặc ảnh đang được xử lý. Hãy thử khóa bài lại sau ít giây.";
        internal const string ScopeMessage = "Không thể xác minh phạm vi của bài thực hành.";
        internal const string StaleOpenMessage = "Phiên làm bài đã thay đổi. Hãy mở lại bài từ danh sách rồi thực hiện thao tác.";

        internal static PracticeClosurePlan Evaluate(StudentPractice practice, UserSessionModel actor,
            bool markSubmitted, Guid? openedToken, bool hasDrawing, bool pendingDrawingUpload,
            bool conflictingDriveWork, bool activeClosure, bool actorAuthorized)
        {
            var operation = markSubmitted || (practice != null && practice.Status != PracticeStatus.InProgress &&
                practice.AppType != WorkspaceAppType.DrawIO) ? PracticeClosureOperation.Submit : PracticeClosureOperation.Pause;
            PracticeClosurePlan Plan(PracticeClosureDecision decision, string message) =>
                new PracticeClosurePlan { Decision = decision, Operation = operation, Message = message };
            if (practice == null || actor == null || !actorAuthorized)
                return Plan(PracticeClosureDecision.Reject, ScopeMessage);
            if (activeClosure)
                return Plan(PracticeClosureDecision.Reject, PendingMessage); // exact replay is handled before Evaluate

            // Student explicit and pagehide actions must identify the current generation.
            // Legacy rows whose generation truly is null may still close; once opened with
            // a nonnull generation, cached old clients cannot silently close the new session.
            if (actor.IsStudent && (practice.WorkspaceOpenId.HasValue || openedToken.HasValue) &&
                practice.WorkspaceOpenId != openedToken)
            {
                return !markSubmitted && openedToken.HasValue
                    ? Plan(PracticeClosureDecision.Ignore, "Phiên làm bài đã được mở lại; lệnh đóng cũ không thay đổi bài.")
                    : Plan(PracticeClosureDecision.Reject, StaleOpenMessage);
            }
            if (conflictingDriveWork || pendingDrawingUpload)
                return Plan(PracticeClosureDecision.Reject, ConflictingWorkMessage);

            if (practice.AppType == WorkspaceAppType.DrawIO)
            {
                if (practice.AccessMode == WorkspaceAccessMode.AnyoneViewOnly)
                {
                    return markSubmitted && practice.Status == PracticeStatus.InProgress
                        ? Plan(PracticeClosureDecision.Reject, "Bài vẽ đã tạm khóa. Hãy mở lại và xác nhận ảnh mới nhất.")
                        : Plan(PracticeClosureDecision.Ignore, "Bài vẽ đã khóa; không thay đổi.");
                }
                if (markSubmitted && practice.Status == PracticeStatus.InProgress && !hasDrawing)
                    return Plan(PracticeClosureDecision.Reject, "Em chưa lưu ảnh sơ đồ nào. Hãy lưu ảnh trước khi nộp bài.");
                if (!markSubmitted || string.IsNullOrWhiteSpace(practice.DrawingFileId))
                    return Plan(PracticeClosureDecision.SqlOnly, null); // no remote operation
            }
            else
            {
                if (practice.IsPreparingFile)
                    return Plan(PracticeClosureDecision.SqlOnly, null); // no file, caller proved no in-flight writer
                if (!practice.UsesPrivateStorage)
                    return Plan(PracticeClosureDecision.Reject, "Tệp cũ chưa được chuyển sang chế độ riêng tư. Hãy liên hệ quản trị viên.");
            }
            if (practice.TopicId == null || practice.Topic?.SchoolId.HasValue != true)
                return Plan(PracticeClosureDecision.Reject, ScopeMessage);
            return Plan(PracticeClosureDecision.Queue, null);
        }

        // A pause may be reopened, so even verified present ACL is not enough to retire an
        // older indeterminate in-flight pause mutation. Submit is monotonic (never reopen),
        // and verified same-direction closure can be ACKed, retaining sticky uncertainty.
        internal static bool CanApply(bool verifiedRemote, bool indeterminateClosure, bool unresolvedWriter,
            PracticeClosureOperation operation) =>
            verifiedRemote && !unresolvedWriter && (!indeterminateClosure || operation == PracticeClosureOperation.Submit);

        internal static bool CanCollect(PracticeClosureState state, bool indeterminate) =>
            !indeterminate && (state == PracticeClosureState.Applied || state == PracticeClosureState.Rejected);

        internal static void Apply(StudentPractice practice, PracticeClosureOperation operation, DateTime legacyAppliedAt)
        {
            bool submitted = operation == PracticeClosureOperation.Submit;
            bool changesSubmission = submitted && practice.Status == PracticeStatus.InProgress;
            bool wasEditable = practice.AccessMode == WorkspaceAccessMode.AnyoneCanEdit;
            practice.AccessMode = WorkspaceAccessMode.AnyoneViewOnly;
            practice.EditExpiresAt = null;
            if (changesSubmission || !practice.ClosedOrSubmittedAt.HasValue ||
                (wasEditable && practice.Status == PracticeStatus.InProgress))
                practice.ClosedOrSubmittedAt = legacyAppliedAt;
            if (changesSubmission) practice.Status = PracticeStatus.Submitted;
            // Never alter Score, TeacherFeedback, GradedAt, GradedByUserId.
        }
    }
}
