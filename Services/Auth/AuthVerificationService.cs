using System;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Dịch vụ đối chiếu lại thông tin phiên đăng nhập hiện tại với Database trước khi thực hiện thao tác thêm/sửa/xóa.
    /// </summary>
    public interface IAuthVerificationService
    {
        Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(bool forceDbCheck = true, bool requireCompletedProfile = true);
    }

    public class AuthVerificationService : IAuthVerificationService
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;

        public AuthVerificationService(ItExamDbContext db, ISessionHelper sessionHelper)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _sessionHelper = sessionHelper ?? throw new ArgumentNullException(nameof(sessionHelper));
        }

        public async Task<model_Result<UserSessionModel>> VerifyActiveSessionAsync(
            bool forceDbCheck = true,
            bool requireCompletedProfile = true)
        {
            var session = _sessionHelper.GetCurrentSession();
            bool reloadProfile = ShouldReloadProfile(session, forceDbCheck);
            var result = await VerifyCoreAsync(session, reloadProfile, requireCompletedProfile);
            ApplyResult(session, reloadProfile, result);
            return result;
        }

        internal model_Result<UserSessionModel> VerifyActiveSession(bool forceDbCheck, bool requireCompletedProfile)
        {
            var session = _sessionHelper.GetCurrentSession();
            bool reloadProfile = ShouldReloadProfile(session, forceDbCheck);
            var result = VerifyCore(session, reloadProfile, requireCompletedProfile);
            ApplyResult(session, reloadProfile, result);
            return result;
        }

        private static bool ShouldReloadProfile(UserSessionModel session, bool forceDbCheck) =>
            forceDbCheck || session == null || (DateTime.Now - session.LastVerifiedAt).TotalMinutes >= 2;

        private void ApplyResult(UserSessionModel session, bool reloadProfile, model_Result<UserSessionModel> result)
        {
            if (session == null) return;
            if (!result.IsSuccess && result.VerifyStatus != SessionVerifyStatus.ProfileIncomplete)
            {
                _sessionHelper.ClearSession();
                return;
            }
            if (reloadProfile)
            {
                _sessionHelper.SetSession(session);
            }
            _sessionHelper.RenewAuthCookie(session.Username, SessionIdlePolicy.ForRole(session.Role));
        }

        // MVC5 authorization filters are synchronous. Use synchronous database
        // calls there rather than synchronously blocking an asynchronous EF Task;
        // asynchronous service callers retain the async path. Both share every
        // authorization predicate, profile mutation and rejection rule below.
        private model_Result<UserSessionModel> VerifyCore(
            UserSessionModel currentSession, bool reloadProfile, bool requireCompletedProfile)
        {
            var rejected = RejectMissingSession(currentSession);
            if (rejected != null) return rejected;

            VerifiedUserProfile dbUser = null;
            if (reloadProfile)
            {
                dbUser = ProfileUsers(currentSession.UserId).FirstOrDefault();
                rejected = ValidateLoadedUser(currentSession, dbUser);
                if (rejected != null) return rejected;
            }

            if (!new LoginDeviceGuardService(_db).Touch(currentSession, DateTime.UtcNow))
            {
                var user = RejectionUsers(currentSession.UserId).FirstOrDefault();
                return ExpireSession(currentSession, user);
            }
            return CompleteVerification(currentSession, dbUser, requireCompletedProfile);
        }

        private async Task<model_Result<UserSessionModel>> VerifyCoreAsync(
            UserSessionModel currentSession, bool reloadProfile, bool requireCompletedProfile)
        {
            var rejected = RejectMissingSession(currentSession);
            if (rejected != null) return rejected;

            VerifiedUserProfile dbUser = null;
            if (reloadProfile)
            {
                dbUser = await ProfileUsers(currentSession.UserId).FirstOrDefaultAsync().ConfigureAwait(false);
                rejected = ValidateLoadedUser(currentSession, dbUser);
                if (rejected != null) return rejected;
            }

            if (!await new LoginDeviceGuardService(_db).TouchAsync(currentSession, DateTime.UtcNow).ConfigureAwait(false))
            {
                var user = await RejectionUsers(currentSession.UserId).FirstOrDefaultAsync().ConfigureAwait(false);
                return ExpireSession(currentSession, user);
            }
            return CompleteVerification(currentSession, dbUser, requireCompletedProfile);
        }

        // Only fields used by session/authorization are projected. Avoid
        // materializing passwords, activation codes and unrelated entity fields
        // on each force-verified request; keep the same single SQL lookup.
        private IQueryable<VerifiedUserProfile> ProfileUsers(int userId) => _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new VerifiedUserProfile
            {
                IsActive = u.IsActive,
                SecurityStamp = u.SecurityStamp,
                Role = u.Role,
                FullName = u.FullName,
                Email = u.Email,
                SchoolId = u.SchoolId,
                SchoolName = u.School.SchoolName,
                ClassId = u.ClassId,
                ClassName = u.SchoolClass.ClassName,
                Grade = (GradeLevel?)u.SchoolClass.Grade,
                HasClass = u.SchoolClass != null,
                SubjectId = u.SubjectId,
                AvatarKey = u.AvatarKey
            });

        private sealed class VerifiedUserProfile
        {
            public bool IsActive { get; set; }
            public string SecurityStamp { get; set; }
            public UserRole Role { get; set; }
            public string FullName { get; set; }
            public string Email { get; set; }
            public int? SchoolId { get; set; }
            public string SchoolName { get; set; }
            public int? ClassId { get; set; }
            public string ClassName { get; set; }
            public GradeLevel? Grade { get; set; }
            public bool HasClass { get; set; }
            public int? SubjectId { get; set; }
            public string AvatarKey { get; set; }
        }

        // Failed Touch needs only the existing rejection rule's session state.
        // Project a detached snapshot, not the AppUser credential columns, and
        // reuse the same canonical rule rather than duplicate its predicates.
        private IQueryable<SessionRejectionState> RejectionUsers(int userId) => _db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new SessionRejectionState
            {
                Id = u.Id,
                IsActive = u.IsActive,
                Role = u.Role,
                SecurityStamp = u.SecurityStamp,
                ActiveSessionStamp = u.ActiveSessionStamp,
                ActiveSessionLastActivityAt = u.ActiveSessionLastActivityAt
            });

        private sealed class SessionRejectionState
        {
            public int Id { get; set; }
            public bool IsActive { get; set; }
            public UserRole Role { get; set; }
            public string SecurityStamp { get; set; }
            public string ActiveSessionStamp { get; set; }
            public DateTime? ActiveSessionLastActivityAt { get; set; }

            public AppUser ToDetachedUserState() => new AppUser
            {
                Id = Id,
                IsActive = IsActive,
                Role = Role,
                SecurityStamp = SecurityStamp,
                ActiveSessionStamp = ActiveSessionStamp,
                ActiveSessionLastActivityAt = ActiveSessionLastActivityAt
            };
        }

        private static model_Result<UserSessionModel> RejectMissingSession(UserSessionModel currentSession)
        {
            if (currentSession != null && currentSession.UserId > 0) return null;
            LoginDeviceGuardService.LogRejection("AuthVerification", "MissingAspNetSession", currentSession);
            return model_Result<UserSessionModel>.SessionFail(
                SessionVerifyStatus.SessionExpired,
                "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        }

        private static model_Result<UserSessionModel> ValidateLoadedUser(UserSessionModel currentSession, VerifiedUserProfile dbUser)
        {
            if (dbUser == null || !dbUser.IsActive)
            {
                LoginDeviceGuardService.LogRejection("AuthVerification", "AccountUnavailable", currentSession);
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.AccountLocked,
                    "Tài khoản của bạn đã bị khóa hoặc không còn tồn tại trong hệ thống.");
            }

            if (!string.Equals(dbUser.SecurityStamp, currentSession.SecurityStamp, StringComparison.Ordinal))
            {
                LoginDeviceGuardService.LogRejection("AuthVerification", "StampRevoked", currentSession);
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.SecurityStampMismatch,
                    "Phiên làm việc không còn hiệu lực do tài khoản vừa đăng nhập ở thiết bị khác hoặc thay đổi thông tin bảo mật.");
            }

            if (dbUser.Role != currentSession.Role)
            {
                LoginDeviceGuardService.LogRejection("AuthVerification", "RoleChanged", currentSession);
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.RoleOrGradeChanged,
                    "Quyền hạn tài khoản của bạn vừa thay đổi. Vui lòng đăng nhập lại.");
            }
            return null;
        }

        private static model_Result<UserSessionModel> CompleteVerification(
            UserSessionModel currentSession, VerifiedUserProfile dbUser, bool requireCompletedProfile)
        {
            // Null means the profile was not scheduled for reload; Touch still
            // verified the current user, role, stamp and idle cutoff in SQL.
            if (dbUser != null)
            {
                currentSession.FullName = dbUser.FullName;
                currentSession.Email = dbUser.Email;
                currentSession.SchoolId = dbUser.SchoolId;
                currentSession.SchoolName = dbUser.SchoolName;
                currentSession.ClassId = dbUser.ClassId;
                currentSession.ClassName = dbUser.ClassName;
                currentSession.Grade = dbUser.Grade;
                currentSession.SubjectId = dbUser.SubjectId;
                currentSession.AvatarKey = dbUser.AvatarKey;
                currentSession.IsProfileCompleted = (dbUser.Role != UserRole.Student) ||
                    (dbUser.SchoolId.HasValue && dbUser.ClassId.HasValue && dbUser.HasClass);
                currentSession.LastVerifiedAt = DateTime.Now;
            }

            if (requireCompletedProfile && currentSession.IsStudent && !currentSession.IsProfileCompleted)
            {
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.ProfileIncomplete,
                    dbUser == null ? "Vui lòng cập nhật thông tin Trường và Lớp trước khi tiếp tục." :
                    "Vui lòng cập nhật thông tin Trường và Lớp học của bạn để tiếp tục.");
            }
            return model_Result<UserSessionModel>.Success(currentSession);
        }

        private static model_Result<UserSessionModel> ExpireSession(UserSessionModel session, SessionRejectionState user)
        {
            var reason = LoginDeviceGuardService.GetRejectionReason(user?.ToDetachedUserState(), session, DateTime.UtcNow, SessionIdlePolicy.ForRole(session.Role));
            LoginDeviceGuardService.LogRejection("AuthVerification", reason ?? "SessionChanged", session);
            return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired,
                "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        }
    }
}
