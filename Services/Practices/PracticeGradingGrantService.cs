using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;

namespace itexam_v2.Services.Practices
{
    public sealed class PracticeGradingAccessResult
    {
        public string ViewUrl { get; set; }
        public WorkspaceAppType AppType { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
    }

    public sealed class OriginalPracticeAccess
    {
        public StudentPractice Practice { get; set; }
        public bool HasGoogleLink { get; set; }
    }

    public interface IPracticeGradingGrantService
    {
        Task<model_Result<PracticeGradingAccessResult>> GrantExamArtifactAccessAsync(
            int attemptId, int questionId, UserSessionModel currentUser);
        Task<model_Result<(ExamPracticeArtifact Artifact, DateTime Cutoff)>> GetOriginalExamArtifactAsync(
            int attemptId, int questionId, UserSessionModel currentUser);
        Task<model_Result<PracticeGradingAccessResult>> GrantStudentPracticeAccessAsync(
            int practiceId, UserSessionModel currentUser);
        Task<model_Result<OriginalPracticeAccess>> GetOriginalPracticeAsync(int practiceId, UserSessionModel currentUser);
        Task RevokeForTeacherAsync(int teacherUserId, string reason);
        Task RevokeForStudentAsync(int studentId, string reason);
        Task RevokeForStudentsAsync(IEnumerable<int> studentIds, string reason);
        Task RevokeForSchoolAsync(int schoolId, string reason);
        Task RevokeForClassAsync(int classId, string reason);
        Task RevokeExpiredGrantsAsync();
    }

    /// <summary>
    /// Cấp và thu hồi quyền chỉ xem (reader) tạm thời cho đúng giáo viên chấm bài trên tệp Google Drive gốc đã khóa.
    /// Chỉ cấp khi giáo viên đang hoạt động, đúng phạm vi trường/lớp/môn, đã liên kết tài khoản Google,
    /// và bài làm đã nộp, đã khóa quyền sửa, đúng giờ.
    /// </summary>
    public class PracticeGradingGrantService : IPracticeGradingGrantService
    {
        internal const string TeacherOnlyMessage =
            "Chỉ giáo viên phụ trách lớp và môn của bài làm mới được mở tệp gốc để chấm bài.";
        internal const string GoogleLinkRequiredMessage =
            "Hãy liên kết tài khoản Google tại Bàn làm việc Giáo viên để mở tệp bài làm gốc của học sinh.";
        internal const string NotLockedOrNotSubmittedMessage =
            "Bài làm chưa nộp hoặc chưa được khóa quyền chỉnh sửa nên chưa thể mở để chấm.";

        internal static async Task<UserLogin> FindTeacherGoogleLinkAsync(IQueryable<UserLogin> links, UserSessionModel teacher)
        {
            if (teacher?.IsTeacher != true)
                return null;

            var storedLinks = await AccountOrchestratorService.GoogleLinksForUser(links, teacher.UserId).ToListAsync();
            return SelectTeacherGoogleLink(teacher, storedLinks);
        }

        internal static UserLogin SelectTeacherGoogleLink(UserSessionModel teacher, IEnumerable<UserLogin> links)
        {
            if (teacher?.IsTeacher != true)
                return null;

            return links.Where(link => link != null && link.UserId == teacher.UserId &&
                    link.Provider == AuthProviderType.Google && !string.IsNullOrWhiteSpace(link.ProviderKey) &&
                    !string.IsNullOrWhiteSpace(link.ProviderEmail))
                .OrderByDescending(link => string.Equals(link.ProviderKey, teacher.VerifiedGoogleSubject, StringComparison.Ordinal))
                .ThenBy(link => link.Id)
                .FirstOrDefault();
        }

        internal static bool IsSameGoogleLink(UserLogin granted, UserLogin selected)
        {
            return granted.Id == selected.Id &&
                string.Equals(granted.ProviderKey, selected.ProviderKey, StringComparison.Ordinal) &&
                string.Equals(granted.ProviderEmail.Trim(), selected.ProviderEmail.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        private readonly ItExamDbContext _db;
        private readonly IPracticeFileStorage _storage;
        private readonly IAccessScopeService _accessScope;
        private readonly Func<DateTime> _utcNow;

        public PracticeGradingGrantService(
            ItExamDbContext db,
            IPracticeFileStorage storage = null,
            IAccessScopeService accessScope = null,
            Func<DateTime> utcNow = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _storage = storage ?? new GoogleDriveStorageProvider();
            _accessScope = accessScope ?? new AccessScopeService(_db);
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public async Task<model_Result<PracticeGradingAccessResult>> GrantExamArtifactAccessAsync(
            int attemptId, int questionId, UserSessionModel currentUser)
        {
            await RevokeExpiredGrantsAsync();

            var teacherCheck = await VerifyActiveTeacherGoogleAsync(currentUser);
            if (!teacherCheck.IsSuccess)
            {
                return model_Result<PracticeGradingAccessResult>.Fail(teacherCheck.Message);
            }

            var teacher = teacherCheck.Data;
            var access = await FindAuthorizedExamArtifactAsync(attemptId, questionId, teacher);
            if (!access.IsSuccess)
                return model_Result<PracticeGradingAccessResult>.Fail(access.Message);
            var (attempt, artifact) = access.Data;

            DateTime nowUtc = _utcNow();
            DateTime expiresAtUtc = nowUtc.Add(PracticeStorageSettings.GradingGrantLifetime);
            DateTime cutoff = GetExamArtifactCutoff(attempt, artifact);
            string drivePermissionId;
            try
            {
                drivePermissionId = await _storage.GrantPracticeViewerAsync(
                    artifact.CloudFileId,
                    artifact.PermissionId,
                    teacher.GoogleEmail,
                    cutoff,
                    expiresAtUtc);
            }
            catch (Exception ex)
            {
                return model_Result<PracticeGradingAccessResult>.Fail(DriveBusyException.IsBusy(ex) ? DriveBusyException.UserMessage : SafeErrors.PublicMessage(ex, "Practice.GrantViewer", "Chưa thể cấp quyền chấm bài. Vui lòng thử lại."));
            }

            PracticeGradingGrant savedGrant = null;
            if (!string.IsNullOrWhiteSpace(drivePermissionId))
            {
                savedGrant = await UpsertGrantAsync(new PracticeGradingGrant
                {
                    TeacherUserId = teacher.UserId,
                    TeacherGoogleEmail = teacher.GoogleEmail,
                    CloudFileId = artifact.CloudFileId,
                    DrivePermissionId = drivePermissionId,
                    ExamAttemptId = attempt.Id,
                    ExamQuestionId = questionId,
                    SchoolId = teacher.SchoolId,
                    StudentId = attempt.StudentId,
                    ClassId = attempt.ClassId ?? attempt.Student?.ClassId,
                    SubjectId = attempt.Exam.SubjectId,
                    GrantedAtUtc = nowUtc,
                    ExpiresAtUtc = expiresAtUtc
                });
            }

            var postCheck = await VerifyActiveTeacherGoogleAsync(currentUser);
            if (!postCheck.IsSuccess || !IsSameGoogleLink(teacher.GoogleLink, postCheck.Data.GoogleLink) ||
                await FindAuthorizedExamAttemptAsync(attemptId, postCheck.Data) == null)
            {
                if (savedGrant != null)
                {
                    await ExecuteRevocationAsync(new List<PracticeGradingGrant> { savedGrant }, "authorization_changed_in_flight");
                }
                else if (!string.IsNullOrWhiteSpace(drivePermissionId))
                {
                    try { await _storage.RevokePracticeViewerAsync(artifact.CloudFileId, drivePermissionId); } catch { }
                }

                return model_Result<PracticeGradingAccessResult>.Fail(
                    "Phân quyền hoặc phạm vi lớp/trường đã thay đổi nên quyền xem tệp đã được thu hồi.");
            }

            return model_Result<PracticeGradingAccessResult>.Success(new PracticeGradingAccessResult
            {
                ViewUrl = BuildViewOnlyUrl(artifact.AppType, artifact.CloudFileId),
                AppType = artifact.AppType,
                ExpiresAtUtc = expiresAtUtc
            });
        }

        public async Task<model_Result<(ExamPracticeArtifact Artifact, DateTime Cutoff)>> GetOriginalExamArtifactAsync(
            int attemptId, int questionId, UserSessionModel currentUser)
        {
            var teacher = await VerifyActiveTeacherGoogleAsync(currentUser, requireGoogleLink: false);
            if (!teacher.IsSuccess)
                return model_Result<(ExamPracticeArtifact, DateTime)>.Fail(teacher.Message);

            var access = await FindAuthorizedExamArtifactAsync(attemptId, questionId, teacher.Data);
            if (!access.IsSuccess)
                return model_Result<(ExamPracticeArtifact, DateTime)>.Fail(access.Message);
            if (teacher.Data.GoogleLink == null)
                return model_Result<(ExamPracticeArtifact, DateTime)>.Fail(GoogleLinkRequiredMessage);
            var (attempt, artifact) = access.Data;
            return model_Result<(ExamPracticeArtifact, DateTime)>.Success((artifact, GetExamArtifactCutoff(attempt, artifact)));
        }

        private static DateTime GetExamArtifactCutoff(ExamAttempt attempt, ExamPracticeArtifact artifact) =>
            ExamPracticeRules.SubmissionCutoff(attempt.SubmitTime, attempt.ExpiresAt,
                artifact.DriveLockedAt, recordedCutoff: artifact.DriveVerificationCutoff);

        private async Task<model_Result<(ExamAttempt, ExamPracticeArtifact)>> FindAuthorizedExamArtifactAsync(
            int attemptId, int questionId, VerifiedTeacherContext teacher)
        {
            var attempt = await FindAuthorizedExamAttemptAsync(attemptId, teacher);
            if (attempt == null)
                return model_Result<(ExamAttempt, ExamPracticeArtifact)>.Fail(
                    "Không tìm thấy lượt thi đã nộp thuộc phạm vi phụ trách của bạn.");

            var artifact = await _db.ExamPracticeArtifacts.AsNoTracking()
                .FirstOrDefaultAsync(f =>
                    f.AttemptId == attempt.Id &&
                    f.QuestionId == questionId &&
                    f.SchoolId == attempt.Exam.SchoolId &&
                    f.StudentId == attempt.StudentId);

            if (artifact == null || artifact.AppType == WorkspaceAppType.DrawIO ||
                !IsPrivatePermission(artifact.PermissionId) ||
                string.IsNullOrWhiteSpace(artifact.CloudFileId))
                return model_Result<(ExamAttempt, ExamPracticeArtifact)>.Fail(
                    "Không tìm thấy tệp Google Drive gốc riêng tư của câu thực hành này.");

            if (!artifact.DriveVerifiedAtUtc.HasValue || !string.IsNullOrWhiteSpace(artifact.CaptureError))
                return model_Result<(ExamAttempt, ExamPracticeArtifact)>.Fail(ExamPracticeRules.NoVerifiedCopyMessage);

            return model_Result<(ExamAttempt, ExamPracticeArtifact)>.Success((attempt, artifact));
        }

        public async Task<model_Result<PracticeGradingAccessResult>> GrantStudentPracticeAccessAsync(
            int practiceId, UserSessionModel currentUser)
        {
            await RevokeExpiredGrantsAsync();

            var teacherCheck = await VerifyActiveTeacherGoogleAsync(currentUser);
            if (!teacherCheck.IsSuccess)
            {
                return model_Result<PracticeGradingAccessResult>.Fail(teacherCheck.Message);
            }

            var teacher = teacherCheck.Data;
            var practiceLookup = await FindAuthorizedStudentPracticeAsync(practiceId, teacher);
            if (!practiceLookup.IsSuccess)
            {
                return model_Result<PracticeGradingAccessResult>.Fail(practiceLookup.Message);
            }

            var practice = practiceLookup.Data;
            DateTime nowUtc = _utcNow();
            DateTime expiresAtUtc = nowUtc.Add(PracticeStorageSettings.GradingGrantLifetime);
            string drivePermissionId;
            try
            {
                drivePermissionId = await _storage.GrantPracticeViewerAsync(
                    practice.CloudFileId,
                    practice.PermissionId,
                    teacher.GoogleEmail,
                    cutoffLocal: null,
                    expiresAtUtc: expiresAtUtc);
            }
            catch (Exception ex)
            {
                return model_Result<PracticeGradingAccessResult>.Fail(DriveBusyException.IsBusy(ex) ? DriveBusyException.UserMessage : SafeErrors.PublicMessage(ex, "Practice.GrantViewer", "Chưa thể cấp quyền chấm bài. Vui lòng thử lại."));
            }

            PracticeGradingGrant savedGrant = null;
            if (!string.IsNullOrWhiteSpace(drivePermissionId))
            {
                savedGrant = await UpsertGrantAsync(new PracticeGradingGrant
                {
                    TeacherUserId = teacher.UserId,
                    TeacherGoogleEmail = teacher.GoogleEmail,
                    CloudFileId = practice.CloudFileId,
                    DrivePermissionId = drivePermissionId,
                    StudentPracticeId = practice.Id,
                    SchoolId = teacher.SchoolId,
                    StudentId = practice.StudentId,
                    ClassId = practice.ClassId ?? practice.Student?.ClassId,
                    SubjectId = practice.Topic.SubjectId,
                    GrantedAtUtc = nowUtc,
                    ExpiresAtUtc = expiresAtUtc
                });
            }

            var postCheck = await VerifyActiveTeacherGoogleAsync(currentUser);
            if (!postCheck.IsSuccess || !IsSameGoogleLink(teacher.GoogleLink, postCheck.Data.GoogleLink) ||
                !(await FindAuthorizedStudentPracticeAsync(practiceId, postCheck.Data)).IsSuccess)
            {
                if (savedGrant != null)
                {
                    await ExecuteRevocationAsync(new List<PracticeGradingGrant> { savedGrant }, "authorization_changed_in_flight");
                }
                else if (!string.IsNullOrWhiteSpace(drivePermissionId))
                {
                    try { await _storage.RevokePracticeViewerAsync(practice.CloudFileId, drivePermissionId); } catch { }
                }

                return model_Result<PracticeGradingAccessResult>.Fail(
                    "Phân quyền hoặc phạm vi lớp/trường đã thay đổi nên quyền xem tệp đã được thu hồi.");
            }

            return model_Result<PracticeGradingAccessResult>.Success(new PracticeGradingAccessResult
            {
                ViewUrl = BuildViewOnlyUrl(practice.AppType, practice.CloudFileId),
                AppType = practice.AppType,
                ExpiresAtUtc = expiresAtUtc
            });
        }

        public async Task<model_Result<OriginalPracticeAccess>> GetOriginalPracticeAsync(int practiceId, UserSessionModel currentUser)
        {
            var teacher = await VerifyActiveTeacherGoogleAsync(currentUser, requireGoogleLink: false);
            if (!teacher.IsSuccess)
            {
                return model_Result<OriginalPracticeAccess>.Fail(teacher.Message);
            }

            var practice = await FindAuthorizedStudentPracticeAsync(practiceId, teacher.Data);
            return practice.IsSuccess
                ? model_Result<OriginalPracticeAccess>.Success(new OriginalPracticeAccess
                {
                    Practice = practice.Data,
                    HasGoogleLink = teacher.Data.GoogleLink != null
                })
                : model_Result<OriginalPracticeAccess>.Fail(practice.Message);
        }

        public async Task RevokeForTeacherAsync(int teacherUserId, string reason)
        {
            var grants = await _db.PracticeGradingGrants
                .Where(g => g.TeacherUserId == teacherUserId && g.RevokedAtUtc == null)
                .ToListAsync();
            await ExecuteRevocationAsync(grants, reason);
        }

        public async Task RevokeForStudentAsync(int studentId, string reason)
        {
            var grants = await _db.PracticeGradingGrants
                .Where(g => g.StudentId == studentId && g.RevokedAtUtc == null)
                .ToListAsync();
            await ExecuteRevocationAsync(grants, reason);
        }

        public async Task RevokeForStudentsAsync(IEnumerable<int> studentIds, string reason)
        {
            var ids = (studentIds ?? Enumerable.Empty<int>()).Distinct().ToList();
            if (ids.Count == 0)
            {
                return;
            }

            var grants = await _db.PracticeGradingGrants
                .Where(g => ids.Contains(g.StudentId) && g.RevokedAtUtc == null)
                .ToListAsync();
            await ExecuteRevocationAsync(grants, reason);
        }

        public async Task RevokeForSchoolAsync(int schoolId, string reason)
        {
            var grants = await _db.PracticeGradingGrants
                .Where(g => g.SchoolId == schoolId && g.RevokedAtUtc == null)
                .ToListAsync();
            await ExecuteRevocationAsync(grants, reason);
        }

        public async Task RevokeForClassAsync(int classId, string reason)
        {
            var grants = await _db.PracticeGradingGrants
                .Where(g => g.ClassId == classId && g.RevokedAtUtc == null)
                .ToListAsync();
            await ExecuteRevocationAsync(grants, reason);
        }

        public async Task RevokeExpiredGrantsAsync()
        {
            DateTime nowUtc = _utcNow();
            var grants = await _db.PracticeGradingGrants
                .Where(g => g.RevokedAtUtc == null && (g.ExpiresAtUtc <= nowUtc || g.RevocationRequestedAtUtc != null))
                .ToListAsync();
            if (grants.Count == 0)
            {
                return;
            }

            await ExecuteRevocationAsync(grants, "expired");
        }

        internal static bool IsPrivatePermission(string permissionId)
        {
            return permissionId != null &&
                permissionId.StartsWith(StudentPractice.PrivatePermissionPrefix, StringComparison.Ordinal) &&
                permissionId.Length > StudentPractice.PrivatePermissionPrefix.Length;
        }

        internal static bool IsSubmittedAndLockedPractice(StudentPractice practice)
        {
            return practice != null &&
                (practice.Status == PracticeStatus.Submitted || practice.Status == PracticeStatus.Graded) &&
                practice.AccessMode == WorkspaceAccessMode.AnyoneViewOnly &&
                practice.ClosedOrSubmittedAt.HasValue;
        }

        internal static string BuildViewOnlyUrl(WorkspaceAppType appType, string cloudFileId)
        {
            if (string.IsNullOrWhiteSpace(cloudFileId))
            {
                throw new ArgumentException("Thiếu mã tệp Google Drive.", nameof(cloudFileId));
            }

            string encodedId = Uri.EscapeDataString(cloudFileId.Trim());
            switch (appType)
            {
                case WorkspaceAppType.GoogleDocs:
                    return $"https://docs.google.com/document/d/{encodedId}/view";
                case WorkspaceAppType.GoogleSheets:
                    return $"https://docs.google.com/spreadsheets/d/{encodedId}/view";
                case WorkspaceAppType.GoogleSlides:
                    return $"https://docs.google.com/presentation/d/{encodedId}/view";
                default:
                    throw new NotSupportedException($"Không hỗ trợ mở tệp Drive gốc cho loại ứng dụng: {appType}.");
            }
        }

        internal static async Task<int> RevokeGrantsAsync(
            IPracticeFileStorage storage,
            IList<PracticeGradingGrant> grants,
            string reason,
            DateTime nowUtc)
        {
            if (storage == null || grants == null || grants.Count == 0)
            {
                return 0;
            }

            int revoked = 0;
            foreach (var grant in grants)
            {
                if (grant.RevokedAtUtc.HasValue)
                {
                    continue;
                }

                if (!grant.RevocationRequestedAtUtc.HasValue)
                {
                    grant.RevocationRequestedAtUtc = nowUtc;
                }

                if (string.IsNullOrWhiteSpace(grant.RevocationReason) && !string.IsNullOrWhiteSpace(reason))
                {
                    grant.RevocationReason = ExamPracticeRules.Truncate(reason, 200);
                }

                try
                {
                    await storage.RevokePracticeViewerAsync(grant.CloudFileId, grant.DrivePermissionId);
                    grant.RevokedAtUtc = nowUtc;
                    revoked++;
                }
                catch
                {
                    // Giữ RevocationRequestedAtUtc để tự động thu hồi lại khi Drive sẵn sàng, không chặn thao tác quản trị.
                }
            }

            return revoked;
        }

        private async Task ExecuteRevocationAsync(List<PracticeGradingGrant> grants, string reason)
        {
            if (grants.Count == 0)
            {
                return;
            }

            DateTime nowUtc = _utcNow();
            foreach (var grant in grants)
            {
                if (!grant.RevocationRequestedAtUtc.HasValue)
                {
                    grant.RevocationRequestedAtUtc = nowUtc;
                }

                if (string.IsNullOrWhiteSpace(grant.RevocationReason) && !string.IsNullOrWhiteSpace(reason))
                {
                    grant.RevocationReason = ExamPracticeRules.Truncate(reason, 200);
                }
            }

            await _db.SaveChangesAsync();
            await RevokeGrantsAsync(_storage, grants, reason, nowUtc);
            await _db.SaveChangesAsync();
        }

        private async Task<ExamAttempt> FindAuthorizedExamAttemptAsync(int attemptId, VerifiedTeacherContext teacher)
        {
            var assignments = AccessScopeService.TeachingAssignments(_db.TeacherClassAssignments.AsNoTracking(),
                teacher.Session, _accessScope.GetEffectiveTeacherSubjectId(teacher.Session), includeArchivedClasses: true);
            return await ExamWorkflowService.TeacherReviewableAttempts(_db.ExamAttempts.AsNoTracking(),
                    _db.StudentClassHistories, teacher.SchoolId, assignments)
                .Include(a => a.Exam)
                .Include(a => a.Student)
                .Where(a => a.Id == attemptId &&
                    (a.Status == ExamAttemptStatus.Submitted || a.Status == ExamAttemptStatus.TimeoutSubmitted))
                .FirstOrDefaultAsync();
        }

        private async Task<model_Result<StudentPractice>> FindAuthorizedStudentPracticeAsync(int practiceId, VerifiedTeacherContext teacher)
        {
            var practice = await _db.StudentPractices.AsNoTracking()
                .Include(p => p.Topic)
                .Include(p => p.Student)
                .FirstOrDefaultAsync(p => p.Id == practiceId);

            if (practice == null || practice.Topic == null)
            {
                return model_Result<StudentPractice>.Fail("Không tìm thấy bài thực hành.");
            }

            if (practice.AppType == WorkspaceAppType.DrawIO || !practice.UsesPrivateStorage ||
                string.IsNullOrWhiteSpace(practice.CloudFileId))
            {
                return model_Result<StudentPractice>.Fail(
                    "Bài thực hành này không dùng tệp Google Drive riêng tư.");
            }

            if (!IsSubmittedAndLockedPractice(practice))
            {
                return model_Result<StudentPractice>.Fail(NotLockedOrNotSubmittedMessage);
            }

            if (practice.Student == null || practice.Student.Role != UserRole.Student ||
                practice.Student.SchoolId != teacher.SchoolId ||
                practice.Topic.SchoolId != teacher.SchoolId ||
                !_accessScope.CanAccessTeachingMaterial(teacher.Session, practice.Topic.SchoolId, practice.Topic.SubjectId))
            {
                return model_Result<StudentPractice>.Fail(
                    "Bạn không có quyền xem hoặc chấm bài thực hành ngoài trường hoặc môn phụ trách.");
            }

            bool canAccessClass = await AccessScopeService.CanAccessPracticeClassAsync(
                _accessScope, teacher.Session, practice, includeArchivedClasses: true, subjectId: practice.Topic.SubjectId);
            if (!canAccessClass)
            {
                return model_Result<StudentPractice>.Fail(
                    "Bạn không phụ trách lớp của học sinh này.");
            }

            if (await PracticeClosureIntent.HasActiveAsync(_db, practice.Id))
                return model_Result<StudentPractice>.Fail(PracticeClosurePolicy.PendingMessage);

            return model_Result<StudentPractice>.Success(practice);
        }

        private async Task<PracticeGradingGrant> UpsertGrantAsync(PracticeGradingGrant candidate)
        {
            var existing = await _db.PracticeGradingGrants
                .FirstOrDefaultAsync(g =>
                    g.TeacherUserId == candidate.TeacherUserId &&
                    g.CloudFileId == candidate.CloudFileId &&
                    g.DrivePermissionId == candidate.DrivePermissionId &&
                    g.RevokedAtUtc == null);

            if (existing != null)
            {
                existing.TeacherGoogleEmail = candidate.TeacherGoogleEmail;
                existing.GrantedAtUtc = candidate.GrantedAtUtc;
                existing.ExpiresAtUtc = candidate.ExpiresAtUtc;
                existing.RevocationRequestedAtUtc = null;
                existing.RevocationReason = null;
                await _db.SaveChangesAsync();
                return existing;
            }

            _db.PracticeGradingGrants.Add(candidate);
            await _db.SaveChangesAsync();
            return candidate;
        }

        private sealed class VerifiedTeacherContext
        {
            public int UserId { get; set; }
            public int SchoolId { get; set; }
            public UserLogin GoogleLink { get; set; }
            public string GoogleEmail => GoogleLink.ProviderEmail.Trim();
            public UserSessionModel Session { get; set; }
        }

        private async Task<model_Result<VerifiedTeacherContext>> VerifyActiveTeacherGoogleAsync(
            UserSessionModel currentUser, bool requireGoogleLink = true)
        {
            if (!ExamWorkflowService.CanGradePractice(currentUser))
            {
                return model_Result<VerifiedTeacherContext>.Fail(TeacherOnlyMessage);
            }

            var dbUser = await _db.Users.AsNoTracking()
                .Where(u => u.Id == currentUser.UserId)
                .Select(u => new { u.Id, u.Role, u.IsActive, u.SchoolId, u.SubjectId })
                .FirstOrDefaultAsync();

            if (dbUser == null || !dbUser.IsActive || dbUser.Role != UserRole.Teacher ||
                !dbUser.SchoolId.HasValue || dbUser.SchoolId != currentUser.SchoolId)
            {
                if (requireGoogleLink)
                {
                    await RevokeForTeacherAsync(currentUser.UserId, "teacher_unauthorized");
                }
                return model_Result<VerifiedTeacherContext>.Fail(
                    "Tài khoản giáo viên đã thay đổi phân quyền hoặc không còn hoạt động.");
            }

            var googleLink = await FindTeacherGoogleLinkAsync(_db.UserLogins.AsNoTracking(), currentUser);
            if (requireGoogleLink && googleLink == null)
            {
                return model_Result<VerifiedTeacherContext>.Fail(GoogleLinkRequiredMessage);
            }

            int subjectId = dbUser.SubjectId ?? _accessScope.GetEffectiveTeacherSubjectId(currentUser);
            return model_Result<VerifiedTeacherContext>.Success(new VerifiedTeacherContext
            {
                UserId = dbUser.Id,
                SchoolId = dbUser.SchoolId.Value,
                GoogleLink = googleLink,
                Session = new UserSessionModel
                {
                    UserId = dbUser.Id,
                    Role = UserRole.Teacher,
                    SchoolId = dbUser.SchoolId,
                    SubjectId = subjectId
                }
            });
        }
    }
}
