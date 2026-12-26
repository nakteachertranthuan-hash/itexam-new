using System;
using System.Collections.Generic;
using System.Configuration;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Email;

namespace itexam_v2.Services.Auth
{
    public sealed class LoginDeviceAttempt
    {
        public string IpAddress { get; set; }
        public string UserAgent { get; set; }
        public string Token { get; internal set; }
        internal int[] AlertRecipients { get; set; }
    }

    public class LoginTransferNotice
    {
        public int Id { get; set; }
        public DateTime CreatedAt { get; set; }
        public string IpAddress { get; set; }
        public string UserAgent { get; set; }
    }

    public sealed class LoginTransferState
    {
        public LoginTransferStatus Status { get; set; }
        public bool CanSendCode { get; set; }
        public string MaskedEmail { get; set; }
        public bool CanAskTeacher { get; set; }
        public DateTime? TeacherHelpRequestedAt { get; set; }
        public bool TeacherHelpDeclined { get; set; }
        public bool CanUseSecretCode { get; set; }
    }

    public sealed class TeacherLoginHelpNotice : LoginTransferNotice
    {
        public string Username { get; set; }
        public string FullName { get; set; }
        public string ClassName { get; set; }
    }

    public sealed class LoginAlertState
    {
        internal bool RenewAuthCookie { get; set; }
        public LoginTransferNotice[] Owner { get; set; }
        public TeacherLoginHelpNotice[] Teacher { get; set; }
    }

    public sealed class LoginDeviceGuardService
    {
        public const string BlockedMessage = "Tài khoản đang mở trên máy khác. Em chưa được đăng nhập. Nếu không dùng được máy cũ, hãy chọn cách xác minh.";
        private const string ClosedMessage = "Yêu cầu chuyển thiết bị không còn hiệu lực. Vui lòng đăng nhập lại để tạo yêu cầu mới.";
        private const string CodeUnavailable = "Không thể xác minh qua email Google cho yêu cầu này.";
        private const int TransferMinutes = 10;
        private static readonly TimeSpan PresenceWriteInterval = TimeSpan.FromMinutes(1);
        public const string SecretCodeHashAppSetting = "LoginTransfer:SecretCodeHash";
        private const string SecretCodeUnavailable = "Không thể xác minh bằng mã bí mật cho yêu cầu này.";

        private readonly ItExamDbContext _db;
        private readonly ILoginAlertNotifier _notifier;

        public LoginDeviceGuardService(ItExamDbContext db, ILoginAlertNotifier notifier = null)
        {
            _db = db;
            _notifier = QaIsolation.Enabled
                ? (ILoginAlertNotifier)new QaDisabledLoginAlertNotifier()
                : notifier ?? new SignalRLoginAlertNotifier(db);
        }

        internal static bool HasValidSession(AppUser user, DateTime now) =>
            user != null && HasValidSession(user, now, SessionIdlePolicy.ForRole(user.Role));

        internal static bool HasValidSession(AppUser user, DateTime now, TimeSpan timeout)
        {
            return user != null && user.IsActive && !string.IsNullOrEmpty(user.SecurityStamp) &&
                string.Equals(user.ActiveSessionStamp, user.SecurityStamp, StringComparison.Ordinal) &&
                user.ActiveSessionLastActivityAt.HasValue && user.ActiveSessionLastActivityAt.Value > now - timeout;
        }

        internal static bool MatchesSession(AppUser user, UserSessionModel session, DateTime now, TimeSpan timeout)
        {
            return session != null && HasValidSession(user, now, timeout) && user.Id == session.UserId &&
                user.Role == session.Role && string.Equals(user.SecurityStamp, session.SecurityStamp, StringComparison.Ordinal);
        }

        internal static void StartSession(AppUser user, DateTime now)
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ActiveSessionStamp = user.SecurityStamp;
            user.ActiveSessionLastActivityAt = now;
            user.LastSeenAt = now;
            user.GoogleLinkPromptHandled = true;
            user.UpdatedAt = DateTime.Now;
        }

        internal async Task<bool> TouchAsync(UserSessionModel session, DateTime now)
        {
            if (session == null || string.IsNullOrEmpty(session.SecurityStamp)) return false;
            if (QaIsolation.Enabled)
            {
                if (session.AuthProvider != AuthProviderType.Local ||
                    !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role)) return false;
                using (var transaction = _db.Database.BeginTransaction())
                {
                    var user = await LockUserAsync(session.UserId);
                    if (user == null || !QaIsolation.IsConfiguredSyntheticStudent(user.Id, user.Username, user.Email, user.Role) ||
                        !MatchesSession(user, session, now, SessionIdlePolicy.ForRole(session.Role))) return false;
                    if (!QaIsolation.VerifyDatabaseMarker(_db.Database.Connection, transaction.UnderlyingTransaction)) return false;
                    if (user.ActiveSessionLastActivityAt < now) user.ActiveSessionLastActivityAt = now;
                    if (!QaIsolation.FunctionalEnabled) return false;
                    await _db.SaveChangesAsync();
                    transaction.Commit();
                    return true;
                }
            }
            return await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Users SET ActiveSessionLastActivityAt = CASE WHEN ActiveSessionLastActivityAt < @p0 THEN @p0 ELSE ActiveSessionLastActivityAt END " +
                "WHERE Id = @p1 AND SecurityStamp = @p2 AND ActiveSessionStamp = SecurityStamp " +
                "AND Role = @p3 AND IsActive = 1 AND ActiveSessionLastActivityAt > @p4",
                now, session.UserId, session.SecurityStamp, (int)session.Role, now - SessionIdlePolicy.ForRole(session.Role)).ConfigureAwait(false) == 1;
        }

        internal async Task EndAsync(UserSessionModel session)
        {
            if (session == null) return;
            if (QaIsolation.Enabled && (session.AuthProvider != AuthProviderType.Local ||
                !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role)))
                throw new InvalidOperationException(QaIsolation.BlockedMessage);
            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await LockUserAsync(session.UserId);
                if (QaIsolation.Enabled && (user == null || !QaIsolation.IsConfiguredSyntheticStudent(user.Id, user.Username, user.Email, user.Role)))
                    throw new InvalidOperationException(QaIsolation.BlockedMessage);
                if (!MatchesSession(user, session, DateTime.UtcNow, SessionIdlePolicy.ForRole(session.Role))) return;
                if (QaIsolation.Enabled && !QaIsolation.VerifyDatabaseMarker(_db.Database.Connection, transaction.UnderlyingTransaction))
                    throw new InvalidOperationException(QaIsolation.BlockedMessage);
                EndSession(user);
                if (QaIsolation.Enabled && !QaIsolation.FunctionalEnabled) throw new InvalidOperationException(QaIsolation.BlockedMessage);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
        }

        // All transfer writers lock the same user row inside their transaction, before reading transfer state.
        internal async Task<AppUser> LockUserAsync(int userId)
        {
            if (userId <= 0) return null;
            if (_db.Database.CurrentTransaction == null) throw new InvalidOperationException("User lock requires a transaction.");
            var id = await _db.Database.SqlQuery<int>(
                "SELECT Id FROM dbo.Users WITH (UPDLOCK, ROWLOCK) WHERE Id = @p0", userId).SingleOrDefaultAsync();
            if (id == 0) return null;
            var user = await _db.Users.Include(u => u.School).Include(u => u.SchoolClass).SingleAsync(u => u.Id == id);
            if (QaIsolation.Enabled) await _db.Entry(user).ReloadAsync();
            return user;
        }

        internal async Task<AppUser> LockCurrentUserAsync(UserSessionModel session)
        {
            var user = await LockUserAsync(session.UserId);
            return MatchesSession(user, session, DateTime.UtcNow, SessionIdlePolicy.ForRole(session.Role)) ? user : null;
        }

        internal async Task<bool> GuardAsync(AppUser user, LoginDeviceAttempt attempt, AuthProviderType provider,
            string googleSubject = null, string googleEmail = null)
        {
            var now = DateTime.UtcNow;
            if (QaIsolation.Enabled) return false;
            if (TryStartUnclaimedSession(user, now))
                return true;

            var openRequests = await _db.LoginTransferRequests.Where(r => r.UserId == user.Id &&
                (r.Status == LoginTransferStatus.Pending || r.Status == LoginTransferStatus.Approved)).ToListAsync();
            bool approved = HasReservedTransfer(openRequests, user, now);
            if (!approved)
            {
                foreach (var request in openRequests) Supersede(request, now);
                var teacherRecipients = openRequests.Any(r => r.TeacherHelpRequestedAt.HasValue && !r.TeacherHelpDeniedAt.HasValue)
                    ? await GetAssignedTeacherIdsAsync(user)
                    : Array.Empty<int>();
                attempt.AlertRecipients = teacherRecipients.Append(user.Id).ToArray();
            }
            else
            {
                attempt.AlertRecipients = Array.Empty<int>();
            }
            attempt.Token = PasswordResetRules.GenerateResetSessionToken();
            _db.LoginTransferRequests.Add(new LoginTransferRequest
            {
                UserId = user.Id,
                ExpectedStamp = user.SecurityStamp,
                TokenHash = PasswordResetRules.ComputeSha256Hex(attempt.Token),
                Provider = provider,
                GoogleSubject = googleSubject,
                GoogleEmail = googleEmail,
                CreatedAt = now,
                ExpiresAt = now.AddMinutes(TransferMinutes),
                Status = approved ? LoginTransferStatus.Denied : LoginTransferStatus.Pending,
                DecidedAt = approved ? (DateTime?)now : null,
                IpAddress = Limit(attempt.IpAddress, 64),
                UserAgent = Limit(attempt.UserAgent, 512)
            });
            return false;
        }

        internal static bool TryStartUnclaimedSession(AppUser user, DateTime now)
        {
            if (HasValidSession(user, now)) return false;
            StartSession(user, now);
            return true;
        }

        internal static void Supersede(LoginTransferRequest request, DateTime now)
        {
            if (request.Status == LoginTransferStatus.Pending || request.Status == LoginTransferStatus.Approved)
            {
                request.Status = LoginTransferStatus.Expired;
                request.DecidedAt = request.DecidedAt ?? now;
            }
        }

        internal static bool HasReservedTransfer(IEnumerable<LoginTransferRequest> requests, AppUser user, DateTime now) =>
            requests.Any(r => IsCurrent(r, user, now, LoginTransferStatus.Approved));

        internal static bool IsCurrent(LoginTransferRequest request, AppUser user, DateTime now, LoginTransferStatus status)
        {
            return request != null && user != null && user.IsActive && !AccountActivation.RequiresActivation(user) &&
                request.UserId == user.Id && request.Status == status && request.ExpiresAt > now &&
                string.Equals(request.ExpectedStamp, user.SecurityStamp, StringComparison.Ordinal);
        }

        public async Task<LoginAlertState> PingAsync(UserSessionModel session, bool userActivity = false, int? examAttemptId = null)
        {
            if (session == null || session.UserId <= 0)
            {
                LogRejection("LoginAlerts", "MissingAspNetSession");
                return null;
            }
            using (LoadMetrics.MeasureTransaction())
            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await _db.Users.SqlQuery(
                    "SELECT * FROM dbo.Users WITH (UPDLOCK, ROWLOCK) WHERE Id = @p0", session.UserId).SingleOrDefaultAsync();
                var now = DateTime.UtcNow;
                var timeout = SessionIdlePolicy.ForRole(session.Role);
                var rejection = GetRejectionReason(user, session, now, timeout);
                if (rejection != null)
                {
                    LogRejection("LoginAlerts", rejection, session);
                    return null;
                }

                bool renew = examAttemptId.HasValue
                    ? await LiveExamAttempts(_db.ExamAttempts, user, examAttemptId.Value, now.ToLocalTime()).AnyAsync()
                    : userActivity;
                RecordPresence(user, session, now, timeout, renew);
                var requests = await Pending(user, now).ToListAsync();
                foreach (var request in requests)
                {
                    request.NotifiedAt = request.NotifiedAt ?? now;
                }
                var teacherNotices = user.Role == UserRole.Teacher && user.SchoolId.HasValue
                    ? await ListTeacherHelpAsync(ToScopeSession(user), now)
                    : Array.Empty<TeacherLoginHelpNotice>();
                await _db.SaveChangesAsync();
                transaction.Commit();
                return new LoginAlertState
                {
                    RenewAuthCookie = renew,
                    Teacher = teacherNotices,
                    Owner = requests.Select(r => new LoginTransferNotice
                    {
                        Id = r.Id, CreatedAt = r.CreatedAt, IpAddress = r.IpAddress, UserAgent = r.UserAgent
                    }).ToArray()
                };
            }
        }

        internal static IQueryable<ExamAttempt> LiveExamAttempts(
            IQueryable<ExamAttempt> attempts, AppUser user, int attemptId, DateTime now)
        {
            if (user.Role != UserRole.Student || !user.SchoolId.HasValue) return attempts.Where(a => false);
            return attempts.Where(a => a.Id == attemptId && a.StudentId == user.Id &&
                a.Exam.SchoolId == user.SchoolId && a.Status == ExamAttemptStatus.Doing && a.ExpiresAt > now);
        }

        internal static string GetRejectionReason(AppUser user, UserSessionModel session, DateTime now, TimeSpan timeout)
        {
            if (session == null || session.UserId <= 0) return "MissingAspNetSession";
            if (user == null || !user.IsActive || user.Id != session.UserId) return "AccountUnavailable";
            if (user.Role != session.Role) return "RoleChanged";
            if (string.IsNullOrEmpty(user.SecurityStamp) || user.SecurityStamp != session.SecurityStamp ||
                user.ActiveSessionStamp != user.SecurityStamp) return "StampRevoked";
            return HasValidSession(user, now, timeout) ? null : "IdleExpired";
        }

        internal static void LogRejection(string source, string reason, UserSessionModel session = null)
        {
            Trace.TraceWarning("Session rejected: source={0}; reason={1}; userId={2}; role={3}",
                source, reason, session?.UserId, session?.Role);
        }

        internal static bool RecordPresence(AppUser user, UserSessionModel session, DateTime now, TimeSpan timeout,
            bool renewActivity = false)
        {
            if (!MatchesSession(user, session, now, timeout)) return false;
            if (!user.LastSeenAt.HasValue || user.LastSeenAt.Value <= now - PresenceWriteInterval)
                user.LastSeenAt = now;
            if (renewActivity && user.ActiveSessionLastActivityAt.Value < now)
                user.ActiveSessionLastActivityAt = now;
            return true;
        }

        public async Task<model_Result<bool>> DecideAsync(int requestId, UserSessionModel actor, bool approve)
        {
            if (actor == null || requestId <= 0) return model_Result<bool>.Fail(ClosedMessage);
            var userId = await _db.LoginTransferRequests.Where(r => r.Id == requestId)
                .Select(r => r.UserId).SingleOrDefaultAsync();
            int[] recipients;

            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await LockUserAsync(userId);
                var now = DateTime.UtcNow;
                if (!MatchesSession(user, actor, now, SessionIdlePolicy.ForRole(actor.Role)))
                {
                    return model_Result<bool>.Fail("Bạn không có quyền xác nhận yêu cầu này.");
                }
                var request = await _db.LoginTransferRequests.SingleOrDefaultAsync(r => r.Id == requestId);
                if (!TryDecide(request, user, now, approve, actor.UserId)) return model_Result<bool>.Fail(ClosedMessage);
                recipients = await GetAlertRecipientsAsync(request, user);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
            await _notifier.NotifyAsync(recipients);
            return model_Result<bool>.Success(true);
        }

        internal static bool CanTeacherEndSession(AppUser user, UserSessionModel actor, bool assigned)
        {
            return assigned && actor != null && actor.IsTeacher && actor.SchoolId.HasValue &&
                user != null && user.Role == UserRole.Student && user.ClassId.HasValue && user.SchoolId == actor.SchoolId;
        }

        private async Task<TeacherLoginHelpNotice[]> ListTeacherHelpAsync(UserSessionModel teacher, DateTime now)
        {
            var classIds = await new AccessScopeService(_db).GetStudentAccountClassIdsAsync(teacher);
            if (classIds.Count == 0) return Array.Empty<TeacherLoginHelpNotice>();
            var cutoff = now - SessionIdlePolicy.ForRole(UserRole.Student);
            return await _db.LoginTransferRequests.AsNoTracking().Where(r => r.TeacherHelpRequestedAt.HasValue &&
                    !r.TeacherHelpDeniedAt.HasValue && r.Status == LoginTransferStatus.Pending && r.ExpiresAt > now &&
                    r.ExpectedStamp == r.User.SecurityStamp && r.User.Role == UserRole.Student && r.User.IsActive &&
                    r.User.ActiveSessionLastActivityAt > cutoff && r.User.SchoolId == teacher.SchoolId &&
                    r.User.ClassId.HasValue && classIds.Contains(r.User.ClassId.Value))
                .OrderByDescending(r => r.TeacherHelpRequestedAt)
                .Select(r => new TeacherLoginHelpNotice
                {
                    Id = r.Id, Username = r.User.Username, FullName = r.User.FullName,
                    ClassName = r.User.SchoolClass.ClassName, CreatedAt = r.TeacherHelpRequestedAt.Value,
                    IpAddress = r.IpAddress, UserAgent = r.UserAgent
                }).ToArrayAsync();
        }

        public async Task<model_Result<bool>> DecideTeacherHelpAsync(int requestId, UserSessionModel teacher, bool endSession)
        {
            if (teacher == null || !teacher.IsTeacher) return model_Result<bool>.Fail(ClosedMessage);
            var studentId = await _db.LoginTransferRequests.Where(r => r.Id == requestId && r.User.Role == UserRole.Student)
                .Select(r => r.UserId).SingleOrDefaultAsync();
            int[] recipients;
            using (var transaction = _db.Database.BeginTransaction())
            {
                var teacherUser = await LockCurrentUserAsync(teacher);
                if (teacherUser == null) return model_Result<bool>.Fail(ClosedMessage);
                var scope = ToScopeSession(teacherUser);
                var user = await LockUserAsync(studentId);
                if (user == null || !user.ClassId.HasValue ||
                    !CanTeacherEndSession(user, scope, await new AccessScopeService(_db)
                        .CanManageStudentAccountsInClassAsync(scope, user.ClassId.Value)))
                    return model_Result<bool>.Fail("Bạn không có quyền kết thúc phiên đăng nhập của tài khoản này.");

                var now = DateTime.UtcNow;
                if (!HasValidSession(user, now))
                    return model_Result<bool>.Fail("Tài khoản này không còn phiên đăng nhập đang hoạt động.");
                var request = await _db.LoginTransferRequests.SingleOrDefaultAsync(r => r.Id == requestId);
                if (!IsOpenTeacherHelp(request, user, now)) return model_Result<bool>.Fail(ClosedMessage);
                if (endSession)
                {
                    var requests = await _db.LoginTransferRequests.Where(r => r.UserId == user.Id &&
                        (r.Status == LoginTransferStatus.Pending || r.Status == LoginTransferStatus.Approved)).ToListAsync();
                    EndStudentSession(user, requests, now, teacher.UserId);
                }
                else
                {
                    DenyTeacherHelp(request, now, teacher.UserId);
                }
                recipients = await GetAlertRecipientsAsync(request, user, includeTeachers: true);
                await _db.SaveChangesAsync();
                transaction.Commit();
            }
            await _notifier.NotifyAsync(recipients);
            return model_Result<bool>.Success(true, endSession
                ? "Đã kết thúc phiên cũ. Học sinh cần đăng nhập lại trên thiết bị của mình."
                : "Đã từ chối yêu cầu hỗ trợ. Phiên đăng nhập cũ vẫn giữ nguyên.");
        }

        internal static bool IsOpenTeacherHelp(LoginTransferRequest request, AppUser user, DateTime now)
        {
            return IsCurrent(request, user, now, LoginTransferStatus.Pending) &&
                request.TeacherHelpRequestedAt.HasValue && !request.TeacherHelpDeniedAt.HasValue;
        }

        internal static void DenyTeacherHelp(LoginTransferRequest request, DateTime now, int teacherId)
        {
            request.TeacherHelpDeniedAt = now;
            request.TeacherHelpDeniedByUserId = teacherId;
        }

        internal static void EndStudentSession(AppUser user, IEnumerable<LoginTransferRequest> requests,
            DateTime now, int teacherId)
        {
            EndSession(user);
            foreach (var request in requests.Where(r => r.Status == LoginTransferStatus.Pending || r.Status == LoginTransferStatus.Approved))
            {
                request.Status = LoginTransferStatus.SessionEnded;
                request.DecidedAt = now;
                request.DecidedByUserId = teacherId;
            }
        }

        internal static void EndSession(AppUser user)
        {
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            user.ActiveSessionStamp = null;
            user.ActiveSessionLastActivityAt = null;
            user.LastSeenAt = null;
        }

        private Task<int[]> GetAssignedTeacherIdsAsync(AppUser student)
        {
            if (student.Role != UserRole.Student || !student.ClassId.HasValue || !student.SchoolId.HasValue)
                return Task.FromResult(Array.Empty<int>());

            return AssignedTeacherIds(_db.TeacherClassAssignments.AsNoTracking(), student.SchoolId.Value, student.ClassId.Value)
                .ToArrayAsync();
        }

        internal static IQueryable<int> AssignedTeacherIds(IQueryable<TeacherClassAssignment> assignments, int schoolId, int classId)
        {
            return AccessScopeService.ClassAssignmentsInSchool(assignments, schoolId, includeArchivedClasses: false)
                .Where(a => a.ClassId == classId &&
                    a.Teacher.IsActive && a.Teacher.Role == UserRole.Teacher && a.Teacher.SchoolId == schoolId)
                .Select(a => a.TeacherId).Distinct();
        }

        internal async Task<int[]> GetAlertRecipientsAsync(LoginTransferRequest request, AppUser user, bool includeTeachers = false)
        {
            var teachers = includeTeachers || (request.TeacherHelpRequestedAt.HasValue && !request.TeacherHelpDeniedAt.HasValue)
                ? await GetAssignedTeacherIdsAsync(user) : Array.Empty<int>();
            return teachers.Append(user.Id).ToArray();
        }

        private static UserSessionModel ToScopeSession(AppUser user) =>
            new UserSessionModel { UserId = user.Id, Role = user.Role, SubjectId = user.SubjectId, SchoolId = user.SchoolId };

        internal static bool TryDecide(LoginTransferRequest request, AppUser user, DateTime now, bool approve, int? actorId)
        {
            if (!IsCurrent(request, user, now, LoginTransferStatus.Pending)) return false;
            request.Status = approve ? LoginTransferStatus.Approved : LoginTransferStatus.Denied;
            request.DecidedAt = now;
            request.DecidedByUserId = actorId;
            return true;
        }

        internal static bool TryConsume(LoginTransferRequest request, AppUser user, DateTime now)
        {
            if (!IsCurrent(request, user, now, LoginTransferStatus.Approved)) return false;
            request.Status = LoginTransferStatus.Consumed;
            StartSession(user, now);
            return true;
        }

        public async Task<LoginTransferState> GetStateAsync(string token, bool includeRecoveryOptions = true)
        {
            if (string.IsNullOrEmpty(token)) return new LoginTransferState { Status = LoginTransferStatus.Expired };
            var hash = PasswordResetRules.ComputeSha256Hex(token);
            var request = await _db.LoginTransferRequests.AsNoTracking().Include(r => r.User)
                .SingleOrDefaultAsync(r => r.TokenHash == hash);
            var state = GetBrowserState(request, DateTime.UtcNow);
            if (!includeRecoveryOptions || state.Status != LoginTransferStatus.Pending) return state;

            var email = await VerifiedEmailAsync(request.UserId);
            state.CanSendCode = email != null;
            state.MaskedEmail = MaskEmail(email);
            state.CanAskTeacher = (await GetAssignedTeacherIdsAsync(request.User)).Length > 0;
            state.CanUseSecretCode = CanUseSecretCode(request.User.Role, ConfiguredSecretCodeHash);
            return state;
        }

        internal static LoginTransferState GetBrowserState(LoginTransferRequest request, DateTime now)
        {
            if (request?.Status == LoginTransferStatus.Denied || request?.Status == LoginTransferStatus.SessionEnded)
                return new LoginTransferState { Status = request.Status };
            if (request == null || !IsCurrent(request, request.User, now, request.Status))
                return new LoginTransferState { Status = LoginTransferStatus.Expired };
            return new LoginTransferState
            {
                Status = request.Status,
                TeacherHelpRequestedAt = request.TeacherHelpRequestedAt,
                TeacherHelpDeclined = request.TeacherHelpDeniedAt.HasValue
            };
        }

        internal static string MaskEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            int at = email.LastIndexOf('@');
            return at > 0 && at < email.Length - 1 ? email.Substring(0, 1) + "***" + email.Substring(at) : "***";
        }

        public async Task<model_Result<DateTime>> RequestTeacherHelpAsync(string token)
        {
            int[] recipients = null;
            var result = await WithBrowserRequestAsync(token, async (request, user) =>
            {
                var now = DateTime.UtcNow;
                if (!IsCurrent(request, user, now, LoginTransferStatus.Pending) || request.TeacherHelpDeniedAt.HasValue ||
                    !HasValidSession(user, now))
                    return model_Result<DateTime>.Fail(ClosedMessage);
                if (request.TeacherHelpRequestedAt.HasValue)
                    return model_Result<DateTime>.Success(request.TeacherHelpRequestedAt.Value);
                recipients = await GetAssignedTeacherIdsAsync(user);
                if (recipients.Length == 0)
                    return model_Result<DateTime>.Fail("Không có giáo viên được phân công phụ trách tài khoản này.");
                RequestTeacherHelp(request, now);
                return model_Result<DateTime>.Success(now);
            });
            if (result.IsSuccess && recipients != null) await _notifier.NotifyAsync(recipients);
            return result;
        }

        internal static void RequestTeacherHelp(LoginTransferRequest request, DateTime now)
        {
            request.TeacherHelpRequestedAt = request.TeacherHelpRequestedAt ?? now;
        }

        public async Task<model_Result<bool>> SendCodeAsync(string token, IEmailSenderService emailSender, Func<string, string> renderEmail)
        {
            string destination = null, plainCode = null, codeHash = null;
            var result = await WithBrowserRequestAsync(token, async (request, user) =>
            {
                var now = DateTime.UtcNow;
                if (!IsCurrent(request, user, now, LoginTransferStatus.Pending)) return model_Result<bool>.Fail(ClosedMessage);
                destination = await VerifiedEmailAsync(user.Id);
                var recent = await RecentCodeRequests(_db.LoginTransferRequests, user.Id, now).ToListAsync();
                if (destination == null || recent.Sum(r => r.CodeFailedAttempts) >= PasswordResetRules.MaxFailedAttempts)
                    return model_Result<bool>.Fail(CodeUnavailable);
                if (PasswordResetRules.IsWithinResendCooldown(recent.Select(r => r.CodeSentAt).Max(), now, out int wait))
                    return model_Result<bool>.Fail($"Vui lòng chờ {wait} giây trước khi yêu cầu mã mới.");
                do
                {
                    plainCode = PasswordResetRules.GenerateVerificationCode();
                    codeHash = HashCode(token, plainCode);
                } while (PasswordResetRules.FixedTimeEquals(request.CodeHash, codeHash));
                request.CodeHash = codeHash;
                request.CodeEmail = destination;
                request.CodeSentAt = now;
                request.ExpiresAt = now.AddMinutes(PasswordResetRules.CodeExpiryMinutes);
                return model_Result<bool>.Success(true, "Đã gửi mã đến email Google đã liên kết.");
            });
            if (!result.IsSuccess) return result;
            var delivery = await DeliverTransferCodeAsync(destination, plainCode, emailSender, renderEmail);
            if (delivery.IsSuccess) return result;
            await WithBrowserRequestAsync(token, (request, user) =>
            {
                if (request?.CodeHash == codeHash)
                {
                    request.CodeHash = null;
                    request.CodeEmail = null;
                }
                return Task.FromResult(model_Result<bool>.Success(true));
            });
            return delivery;
        }

        internal static async Task<model_Result<bool>> DeliverTransferCodeAsync(string destination, string plainCode,
            IEmailSenderService emailSender, Func<string, string> renderEmail)
        {
            string htmlBody;
            try
            {
                htmlBody = renderEmail(plainCode);
            }
            catch (Exception ex)
            {
                return ReportCodeDeliveryFailure(destination,
                    new EmailDeliveryException(EmailDeliveryStage.Render, "OTP email template rendering failed", ex));
            }

            try
            {
                await emailSender.SendHtmlEmailAsync(destination, "[ITExam] Mã xác nhận chuyển thiết bị", htmlBody);
                return model_Result<bool>.Success(true);
            }
            catch (Exception ex)
            {
                return ReportCodeDeliveryFailure(destination, ex as EmailDeliveryException ??
                    new EmailDeliveryException(EmailDeliveryStage.GmailApi, "Email sender failed", ex));
            }
        }

        private static model_Result<bool> ReportCodeDeliveryFailure(string destination, EmailDeliveryException failure)
        {
            Trace.TraceError("Device transfer OTP failed: stage={0}; recipient={1}; reason={2}; exception={3}",
                failure.Stage, MaskEmail(destination), failure.Message,
                (failure.InnerException ?? failure).GetType().Name);

            switch (failure.Stage)
            {
                case EmailDeliveryStage.Render:
                    return model_Result<bool>.Fail("Không thể tạo email chứa mã OTP. Vui lòng thử lại hoặc liên hệ quản trị viên trường.");
                case EmailDeliveryStage.CredentialKeyLoad:
                    return model_Result<bool>.Fail("Dịch vụ email OTP chưa sẵn sàng. Vui lòng liên hệ quản trị viên trường.");
                case EmailDeliveryStage.TokenDelegation:
                    return model_Result<bool>.Fail("Không thể xác thực dịch vụ gửi email OTP. Vui lòng thử lại sau hoặc liên hệ quản trị viên trường.");
                default:
                    return model_Result<bool>.Fail("Không thể gửi email chứa mã OTP. Vui lòng thử lại sau hoặc liên hệ quản trị viên trường.");
            }
        }

        private static string ConfiguredSecretCodeHash => ConfigurationManager.AppSettings[SecretCodeHashAppSetting];

        internal static bool CanUseSecretCode(UserRole role, string storedHash) =>
            (role == UserRole.Admin || role == UserRole.Teacher) && TryParseSecretCodeHash(storedHash, out _, out _, out _);

        // Format: pbkdf2-sha256$<iterations>$<base64 salt>$<base64 hash>
        internal static bool TryParseSecretCodeHash(string stored, out int iterations, out byte[] salt, out byte[] hash)
        {
            iterations = 0;
            salt = hash = null;
            var parts = stored?.Trim().Split('$');
            if (parts == null || parts.Length != 4 || parts[0] != "pbkdf2-sha256" ||
                !int.TryParse(parts[1], out iterations) || iterations < 100000) return false;
            try
            {
                salt = Convert.FromBase64String(parts[2]);
                hash = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }
            return salt.Length >= 16 && hash.Length >= 32;
        }

        internal static bool SecretCodeMatches(string storedHash, string input)
        {
            if (string.IsNullOrEmpty(input) || input.Length > 128 ||
                !TryParseSecretCodeHash(storedHash, out int iterations, out byte[] salt, out byte[] expected)) return false;
            byte[] actual;
            using (var kdf = new Rfc2898DeriveBytes(input, salt, iterations, HashAlgorithmName.SHA256))
                actual = kdf.GetBytes(expected.Length);
            int diff = 0;
            for (int i = 0; i < expected.Length; i++) diff |= expected[i] ^ actual[i];
            return diff == 0;
        }

        // Fallback for staff while OTP email cannot be delivered: only when no verified email exists
        // or this request's OTP send already failed.
        internal static bool EmailCodeUnavailable(LoginTransferRequest request, bool hasVerifiedEmail) =>
            !hasVerifiedEmail || (request.CodeSentAt.HasValue && request.CodeHash == null);

        public async Task<model_Result<bool>> VerifySecretCodeAsync(string token, string code, string ipAddress)
        {
            return await WithBrowserRequestAsync(token, async (request, user) =>
            {
                var now = DateTime.UtcNow;
                if (!IsCurrent(request, user, now, LoginTransferStatus.Pending)) return model_Result<bool>.Fail(ClosedMessage);
                var storedHash = ConfiguredSecretCodeHash;
                if (!CanUseSecretCode(user.Role, storedHash)) return model_Result<bool>.Fail(SecretCodeUnavailable);
                if (!EmailCodeUnavailable(request, await VerifiedEmailAsync(user.Id) != null))
                    return model_Result<bool>.Fail("Chỉ dùng mã bí mật khi không gửi được email OTP.");
                var cutoff = now.AddMinutes(-PasswordResetRules.CodeExpiryMinutes);
                int failures = await _db.LoginTransferRequests
                    .Where(r => r.UserId == user.Id && (r.CreatedAt > cutoff || r.CodeSentAt > cutoff))
                    .SumAsync(r => (int?)r.CodeFailedAttempts) ?? 0;
                if (failures >= PasswordResetRules.MaxFailedAttempts)
                    return model_Result<bool>.Fail("Bạn đã nhập sai mã quá số lần quy định. Vui lòng thử lại sau.");
                if (!SecretCodeMatches(storedHash, code?.Trim()))
                {
                    request.CodeFailedAttempts++;
                    Trace.TraceWarning("Device transfer secret code rejected: userId={0}; ip={1}", user.Id, Limit(ipAddress, 64));
                    return model_Result<bool>.Fail(failures + 1 >= PasswordResetRules.MaxFailedAttempts
                        ? "Bạn đã nhập sai mã quá số lần quy định. Vui lòng thử lại sau."
                        : "Mã bí mật không đúng.");
                }
                if (!TryDecide(request, user, now, true, user.Id)) return model_Result<bool>.Fail(ClosedMessage);
                Trace.TraceInformation("Device transfer approved by secret code: userId={0}; role={1}; ip={2}",
                    user.Id, user.Role, Limit(ipAddress, 64));
                return model_Result<bool>.Success(true);
            });
        }

        internal async Task<model_Result<bool>> VerifyCodeAsync(LoginTransferRequest request, AppUser user,
            string token, string code, DateTime now)
        {
            if (!IsCurrent(request, user, now, LoginTransferStatus.Pending)) return model_Result<bool>.Fail(ClosedMessage);
            if (request.CodeEmail == null || request.CodeEmail != await VerifiedEmailAsync(user.Id))
                return model_Result<bool>.Fail(CodeUnavailable);
            var recent = await RecentCodeRequests(_db.LoginTransferRequests, user.Id, now).ToListAsync();
            return EvaluateCode(request, user, token, code, now, recent.Sum(r => r.CodeFailedAttempts));
        }

        internal static IQueryable<LoginTransferRequest> RecentCodeRequests(IQueryable<LoginTransferRequest> requests,
            int userId, DateTime now)
        {
            var cutoff = now.AddMinutes(-PasswordResetRules.CodeExpiryMinutes);
            return requests.Where(r => r.UserId == userId && r.CodeSentAt > cutoff);
        }

        internal static string HashCode(string token, string code) => PasswordResetRules.ComputeSha256Hex(token + "|" + code);

        internal static model_Result<bool> EvaluateCode(LoginTransferRequest request, AppUser user, string token, string input,
            DateTime now, int recentFailures)
        {
            if (!IsCurrent(request, user, now, LoginTransferStatus.Pending) || request.CodeHash == null ||
                !request.CodeSentAt.HasValue || request.CodeSentAt.Value.AddMinutes(PasswordResetRules.CodeExpiryMinutes) <= now ||
                recentFailures >= PasswordResetRules.MaxFailedAttempts)
                return model_Result<bool>.Fail(CodeUnavailable);
            var code = PasswordResetRules.NormalizeCode(input);
            if (!PasswordResetRules.FixedTimeEquals(request.CodeHash, HashCode(token, code)))
            {
                request.CodeFailedAttempts++;
                return model_Result<bool>.Fail(recentFailures + 1 >= PasswordResetRules.MaxFailedAttempts
                    ? "Bạn đã nhập sai mã quá số lần quy định."
                    : "Mã xác nhận không đúng.");
            }
            return model_Result<bool>.Success(TryDecide(request, user, now, true, user.Id));
        }

        internal async Task<model_Result<T>> WithBrowserRequestAsync<T>(string token,
            Func<LoginTransferRequest, AppUser, Task<model_Result<T>>> action)
        {
            if (string.IsNullOrEmpty(token)) return model_Result<T>.Fail(ClosedMessage);
            var hash = PasswordResetRules.ComputeSha256Hex(token);
            var userId = await _db.LoginTransferRequests.Where(r => r.TokenHash == hash)
                .Select(r => r.UserId).SingleOrDefaultAsync();
            if (userId == 0) return model_Result<T>.Fail(ClosedMessage);
            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await LockUserAsync(userId);
                if (user == null) return model_Result<T>.Fail(ClosedMessage);
                var request = await _db.LoginTransferRequests.SingleOrDefaultAsync(r => r.TokenHash == hash);
                var result = await action(request, user);
                await _db.SaveChangesAsync();
                transaction.Commit();
                return result;
            }
        }

        private IQueryable<LoginTransferRequest> Pending(AppUser user, DateTime now)
        {
            return _db.LoginTransferRequests.Where(r => r.UserId == user.Id && r.ExpectedStamp == user.SecurityStamp &&
                r.Status == LoginTransferStatus.Pending && r.ExpiresAt > now);
        }

        private Task<string> VerifiedEmailAsync(int userId)
        {
            return AccountOrchestratorService.GoogleLinksForUser(_db.UserLogins, userId)
                .Where(l => l.ProviderEmail != null && l.ProviderEmail != "")
                .OrderBy(l => l.Id).Select(l => l.ProviderEmail).FirstOrDefaultAsync();
        }

        private static string Limit(string value, int length)
        {
            return value != null && value.Length > length ? value.Substring(0, length) : value;
        }
    }
}
