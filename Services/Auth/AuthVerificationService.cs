using System;
using System.Data.Entity;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;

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
            if (QaIsolation.Enabled && (session == null || session.AuthProvider != AuthProviderType.Local ||
                !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role)))
                return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
            if (QaIsolation.Enabled && !QaIsolation.VerifyDatabaseMarker(_db.Database.Connection, null))
                return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
            bool reloadProfile = ShouldReloadProfile(session, forceDbCheck || QaIsolation.Enabled);
            var result = await VerifyCoreAsync(session, reloadProfile, requireCompletedProfile);
            if (!QaIsolation.Enabled || result.IsSuccess) ApplyResult(session, reloadProfile, result);
            return result;
        }

        internal model_Result<UserSessionModel> VerifyActiveSession(bool forceDbCheck, bool requireCompletedProfile)
        {
            var session = _sessionHelper.GetCurrentSession();
            if (QaIsolation.Enabled && (session == null || session.AuthProvider != AuthProviderType.Local ||
                !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role)))
                return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
            if (QaIsolation.Enabled && !QaIsolation.VerifyDatabaseMarker(_db.Database.Connection, null))
                return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
            bool reloadProfile = ShouldReloadProfile(session, forceDbCheck || QaIsolation.Enabled);
            var result = VerifyCoreAsync(session, reloadProfile, requireCompletedProfile).GetAwaiter().GetResult();
            if (!QaIsolation.Enabled || result.IsSuccess) ApplyResult(session, reloadProfile, result);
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

        private async Task<model_Result<UserSessionModel>> VerifyCoreAsync(
            UserSessionModel currentSession, bool reloadProfile, bool requireCompletedProfile)
        {
            if (currentSession == null || currentSession.UserId <= 0)
            {
                LoginDeviceGuardService.LogRejection("AuthVerification", "MissingAspNetSession", currentSession);
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.SessionExpired,
                    "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
            }

            if (!reloadProfile)
            {
                if (!await new LoginDeviceGuardService(_db).TouchAsync(currentSession, DateTime.UtcNow).ConfigureAwait(false))
                    return await ExpireSessionAsync(currentSession).ConfigureAwait(false);
                if (requireCompletedProfile && currentSession.IsStudent && !currentSession.IsProfileCompleted)
                {
                    return model_Result<UserSessionModel>.SessionFail(
                        SessionVerifyStatus.ProfileIncomplete,
                        "Vui lòng cập nhật thông tin Trường và Lớp trước khi tiếp tục.");
                }
                return model_Result<UserSessionModel>.Success(currentSession);
            }

            var dbUser = await _db.Users
                .Include(u => u.School)
                .Include(u => u.SchoolClass)
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == currentSession.UserId)
                .ConfigureAwait(false);

            if (QaIsolation.Enabled && (dbUser == null || !QaIsolation.IsConfiguredSyntheticStudent(dbUser.Id, dbUser.Username, dbUser.Email, dbUser.Role)))
                return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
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

            if (!await new LoginDeviceGuardService(_db).TouchAsync(currentSession, DateTime.UtcNow).ConfigureAwait(false))
                return await ExpireSessionAsync(currentSession).ConfigureAwait(false);

            // Đồng bộ lại thông tin Trường/Lớp/Khối/Môn học mới nhất từ Database vào Session
            currentSession.FullName = dbUser.FullName;
            currentSession.Email = dbUser.Email;
            currentSession.SchoolId = dbUser.SchoolId;
            currentSession.SchoolName = dbUser.School?.SchoolName;
            currentSession.ClassId = dbUser.ClassId;
            currentSession.ClassName = dbUser.SchoolClass?.ClassName;
            currentSession.Grade = dbUser.SchoolClass?.Grade;
            currentSession.SubjectId = dbUser.SubjectId;
            currentSession.AvatarKey = dbUser.AvatarKey;
            currentSession.IsProfileCompleted = (dbUser.Role != UserRole.Student) ||
                                                (dbUser.SchoolId.HasValue && dbUser.ClassId.HasValue && dbUser.SchoolClass != null);
            currentSession.LastVerifiedAt = DateTime.Now;

            if (requireCompletedProfile && currentSession.IsStudent && !currentSession.IsProfileCompleted)
            {
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.ProfileIncomplete,
                    "Vui lòng cập nhật thông tin Trường và Lớp học của bạn để tiếp tục.");
            }

            return model_Result<UserSessionModel>.Success(currentSession);
        }

        private async Task<model_Result<UserSessionModel>> ExpireSessionAsync(UserSessionModel session)
        {
            if (QaIsolation.Enabled) return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired, QaIsolation.BlockedMessage);
            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId).ConfigureAwait(false);
            var reason = LoginDeviceGuardService.GetRejectionReason(user, session, DateTime.UtcNow, SessionIdlePolicy.ForRole(session.Role));
            LoginDeviceGuardService.LogRejection("AuthVerification", reason ?? "SessionChanged", session);
            return model_Result<UserSessionModel>.SessionFail(SessionVerifyStatus.SessionExpired,
                "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
        }
    }
}