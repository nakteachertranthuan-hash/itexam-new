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
            var currentSession = _sessionHelper.GetCurrentSession();
            if (currentSession == null || currentSession.UserId <= 0)
            {
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.SessionExpired,
                    "Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại.");
            }

            if (!forceDbCheck && (DateTime.Now - currentSession.LastVerifiedAt).TotalMinutes < 2)
            {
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

            if (dbUser == null || !dbUser.IsActive)
            {
                _sessionHelper.ClearSession();
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.AccountLocked,
                    "Tài khoản của bạn đã bị khóa hoặc không còn tồn tại trong hệ thống.");
            }

            if (!string.Equals(dbUser.SecurityStamp, currentSession.SecurityStamp, StringComparison.Ordinal))
            {
                _sessionHelper.ClearSession();
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.SecurityStampMismatch,
                    "Phiên làm việc không còn hiệu lực do tài khoản vừa đăng nhập ở thiết bị khác hoặc thay đổi thông tin bảo mật.");
            }

            if (dbUser.Role != currentSession.Role)
            {
                _sessionHelper.ClearSession();
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.RoleOrGradeChanged,
                    "Quyền hạn tài khoản của bạn vừa thay đổi. Vui lòng đăng nhập lại.");
            }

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

            _sessionHelper.SetSession(currentSession);

            if (requireCompletedProfile && currentSession.IsStudent && !currentSession.IsProfileCompleted)
            {
                return model_Result<UserSessionModel>.SessionFail(
                    SessionVerifyStatus.ProfileIncomplete,
                    "Vui lòng cập nhật thông tin Trường và Lớp học của bạn để tiếp tục.");
            }

            return model_Result<UserSessionModel>.Success(currentSession);
        }
    }
}