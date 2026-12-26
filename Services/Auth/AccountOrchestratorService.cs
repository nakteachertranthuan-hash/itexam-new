using System;
using System.Data.Entity;
using System.Diagnostics;
using System.Threading;
using System.Data.SqlClient;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Security;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Giao diện điều phối toàn bộ nghiệp vụ Đăng nhập Local, Đăng nhập/Tự sinh tài khoản Google,
    /// Liên kết 2 chiều và Hoàn thiện hồ sơ Trường/Lớp.
    /// </summary>
    public interface IAccountOrchestratorService
    {
        Task<model_Result<UserSessionModel>> SignInLocalAsync(LoginViewModel model, LoginDeviceAttempt attempt);
        Task<model_Result<UserSessionModel>> SignInOrProvisionGoogleAsync(string googleIdToken, LoginDeviceAttempt attempt);
        Task<model_Result<UserSessionModel>> CompleteTransferAsync(string token, string verificationCode = null);
        Task<model_Result<bool>> LinkGoogleToCurrentAccountAsync(string googleIdToken, bool verifyExistingOnly = false);
        Task<model_Result<bool>> SetLocalPasswordAsync(SetLocalPasswordViewModel model, UserRole role);
        Task<model_Result<bool>> ChangeLocalPasswordAsync(ChangePasswordViewModel model, UserRole role);
        Task<model_Result<UserSessionModel>> CompleteStudentProfileAsync(CompleteProfileViewModel model);
        Task<model_Result<bool>> ActivateImportedAccountAsync(ActivateAccountViewModel model);
        Task SignOutAsync();
    }

    public class AccountOrchestratorService : IAccountOrchestratorService
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAuthProviderFactory _authProviderFactory;
        private readonly IAuthVerificationService _verificationService;
        private readonly LoginDeviceGuardService _deviceGuard;
        private readonly IPracticeGradingGrantService _gradingGrants;
        private readonly LocalLoginPasswordWorkGate _passwordWorkGate;
        private readonly LocalLoginAdmissionGate _loginAdmissionGate;

        public AccountOrchestratorService(
            ItExamDbContext db,
            ISessionHelper sessionHelper,
            IAuthProviderFactory authProviderFactory,
            IAuthVerificationService verificationService,
            IPracticeGradingGrantService gradingGrants = null)
            : this(db, sessionHelper, authProviderFactory, verificationService, gradingGrants,
                LocalLoginPasswordWorkGate.Shared)
        {
        }

        internal AccountOrchestratorService(
            ItExamDbContext db,
            ISessionHelper sessionHelper,
            IAuthProviderFactory authProviderFactory,
            IAuthVerificationService verificationService,
            IPracticeGradingGrantService gradingGrants,
            LocalLoginPasswordWorkGate passwordWorkGate,
            LocalLoginAdmissionGate loginAdmissionGate=null)
        {
            _loginAdmissionGate=loginAdmissionGate ?? LocalLoginAdmissionGate.Shared;
            _passwordWorkGate = passwordWorkGate ?? throw new ArgumentNullException(nameof(passwordWorkGate));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _sessionHelper = sessionHelper ?? throw new ArgumentNullException(nameof(sessionHelper));
            _authProviderFactory = authProviderFactory ?? throw new ArgumentNullException(nameof(authProviderFactory));
            _verificationService = verificationService ?? throw new ArgumentNullException(nameof(verificationService));
            _deviceGuard = new LoginDeviceGuardService(_db);
            _gradingGrants = gradingGrants ?? new PracticeGradingGrantService(_db);
        }

        // =====================================================================
        // 1. ĐĂNG NHẬP BẰNG TÀI KHOẢN HỆ THỐNG (LOCAL)
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> SignInLocalAsync(LoginViewModel model, LoginDeviceAttempt attempt)
        {
            // No database operation or proof occurs until bounded ingress. An
            // unused outer queue denial has not reserved any SQL quota.
            var cancellation=attempt?.PasswordWorkCancellation ?? CancellationToken.None;
            var overall=Stopwatch.StartNew();
            var queued=Stopwatch.StartNew();
            using (var ingress=await _loginAdmissionGate.TryEnterAsync(cancellation))
            {
                queued.Stop();
                if(attempt!=null)
                {
                    attempt.LoginAdmissionOutcome=ingress.Outcome;
                    attempt.LoginAdmissionQueueMilliseconds=queued.Elapsed.TotalMilliseconds;
                }
                if(!ingress.Acquired || cancellation.IsCancellationRequested)
                {
                    if(attempt!=null && cancellation.IsCancellationRequested)
                        attempt.LoginAdmissionOutcome=LoginAdmissionOutcome.Cancelled;
                    return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                }
                return await SignInAdmittedLocalAsync(model,attempt,overall);
            }
        }

        private async Task<model_Result<UserSessionModel>> SignInAdmittedLocalAsync(LoginViewModel model,LoginDeviceAttempt attempt,Stopwatch overall)
        {
            var provider = _authProviderFactory.GetProvider(AuthProviderType.Local);
            var verifyInput = await provider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                UsernameOrEmail = model?.UsernameOrEmail,
                Password = model?.Password
            });

            if (!verifyInput.IsSuccess)
            {
                return model_Result<UserSessionModel>.Fail(verifyInput.Message);
            }

            string identifier = verifyInput.Data.ProviderKey.ToLowerInvariant();
            var cancellation=attempt?.PasswordWorkCancellation ?? CancellationToken.None;
            var credentialQuery=_db.Users.AsNoTracking()
                .Where(u=>u.Username.ToLower()==identifier || u.Email.ToLower()==identifier)
                .Select(u=>new{u.Id,u.PasswordHash,u.Username,u.Email,u.SecurityStamp});
            var credential=await credentialQuery.FirstOrDefaultAsync();
            int userId=credential?.Id ?? 0;
            // The only retry is a fresh NORMAL distributed reservation after
            // an expired, provably unused first lease. Never repeat any proof.
            for(int cycle=0;cycle<2;cycle++)
            {
                if(cancellation.IsCancellationRequested ||
                    (cycle==1 && overall.Elapsed>=_loginAdmissionGate.WaitLimit))
                    return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                if(cycle==1)
                {
                    // Re-resolve the same requested alias under the normal SQL
                    // collation, without switching identities or stale proof
                    // material. Known/unknown follow the same pre-proof path.
                    var refreshed=credential;
                    try { refreshed=await credentialQuery.FirstOrDefaultAsync(); }
                    catch(Exception ex)
                    { return model_Result<UserSessionModel>.Fail(SafeErrors.PublicMessage(ex,"LocalLoginThrottle.RefreshIdentity",LocalLoginThrottle.RejectedMessage)); }
                    if((credential==null)!=(refreshed==null) ||
                        (credential!=null && (refreshed.Id!=credential.Id ||
                            !string.Equals(refreshed.PasswordHash,credential.PasswordHash,StringComparison.Ordinal) ||
                            !string.Equals(refreshed.Username,credential.Username,StringComparison.Ordinal) ||
                            !string.Equals(refreshed.Email,credential.Email,StringComparison.Ordinal) ||
                            !string.Equals(refreshed.SecurityStamp,credential.SecurityStamp,StringComparison.Ordinal))))
                        return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                    credential=refreshed;
                    if(cancellation.IsCancellationRequested || overall.Elapsed>=_loginAdmissionGate.WaitLimit)
                        return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                    if(attempt!=null) attempt.FreshReservationRetryCount++;
                }

                var throttle=new LocalLoginThrottle(_db);
                var reservationElapsed=Stopwatch.StartNew();
                System.Collections.Generic.List<LocalLoginThrottle.Reservation> reservation;
                try
                {
                    reservation=await throttle.TryReserveAsync(userId,identifier,attempt?.IpAddress);
                }
                catch(Exception ex)
                {
                    return model_Result<UserSessionModel>.Fail(SafeErrors.PublicMessage(ex,"LocalLoginThrottle.Reserve",LocalLoginThrottle.RejectedMessage));
                }
                if(reservation==null) return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);

                bool passwordVerified=false,proofStarted=false,refundAttempted=false;
                try
                {
                    bool freshRetry=false,validProof=false;
                    string upgradedHash=null;
                    var queued=Stopwatch.StartNew();
                    var budget=LocalLoginThrottle.RemainingProofBudget(reservation,reservationElapsed.Elapsed);
                    if(cycle==1)
                    {
                        var outerRemaining=_loginAdmissionGate.WaitLimit-overall.Elapsed;
                        if(outerRemaining<=TimeSpan.Zero)
                            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                        if(outerRemaining<budget) budget=outerRemaining;
                    }
                    using(var permit=await _passwordWorkGate.TryEnterAsync(cancellation,budget))
                    {
                        queued.Stop();
                        if(attempt!=null)
                        {
                            attempt.PasswordWorkQueueMilliseconds+=queued.Elapsed.TotalMilliseconds;
                            attempt.PasswordWorkOutcome=permit.Outcome;
                        }
                        bool expired=LocalLoginThrottle.RemainingProofBudget(reservation,reservationElapsed.Elapsed)<=TimeSpan.Zero;
                        bool deadline=cycle==1 && overall.Elapsed>=_loginAdmissionGate.WaitLimit;
                        if(!permit.Acquired || cancellation.IsCancellationRequested || expired || deadline)
                        {
                            if(attempt!=null)
                            {
                                if(cancellation.IsCancellationRequested) attempt.PasswordWorkOutcome=PasswordWorkAdmission.Cancelled;
                                else if(expired) attempt.PasswordWorkOutcome=PasswordWorkAdmission.ReservationExpired;
                                else if(deadline || (cycle==1 && permit.Outcome==PasswordWorkAdmission.ReservationExpired))
                                    attempt.PasswordWorkOutcome=PasswordWorkAdmission.TimedOut;
                            }
                            // Only genuine expiry of unused first reservation, not
                            // overload, timeout, cancellation or SQL uncertainty.
                            freshRetry=cycle==0 && !cancellation.IsCancellationRequested &&
                                (permit.Outcome==PasswordWorkAdmission.ReservationExpired ||
                                 (permit.Acquired && expired)) &&
                                throttle.LastReservationCleanupSucceeded &&
                                overall.Elapsed<_loginAdmissionGate.WaitLimit;
                            if(!freshRetry)
                                return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                        }
                        else
                        {
                            proofStarted=true;
                            if(attempt!=null) attempt.PasswordProofStarted=true;
                            var derivation=Stopwatch.StartNew();
                            try
                            {
                                validProof=PasswordHasherHelper.VerifyForSignIn(verifyInput.Data.RawPassword,
                                    credential?.PasswordHash,out upgradedHash);
                            }
                            finally
                            {
                                derivation.Stop();
                                if(attempt!=null) attempt.PasswordWorkDerivationMilliseconds=derivation.Elapsed.TotalMilliseconds;
                            }
                        }
                    }
                    if(freshRetry)
                    {
                        // CPU permit disposed, no account transaction started.
                        // Mark attempt before awaiting: neither failure, uncertainty
                        // nor any later return may repeat the original decrement.
                        refundAttempted=true;
                        if(!await throttle.ConfirmUnusedRefundForRolloverAsync(reservation))
                            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                        if(!await throttle.ConfirmExpiredGenerationAsync(reservation,overall,_loginAdmissionGate.WaitLimit,cancellation))
                            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                        if(cancellation.IsCancellationRequested || overall.Elapsed>=_loginAdmissionGate.WaitLimit)
                            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
                        continue;
                    }
                    // Native/managed KDF is synchronous; cancellation after work
                    // starts is not an unused reservation and cannot refund it.
                    if (!validProof || cancellation.IsCancellationRequested ||
                        (cycle==1 && overall.Elapsed>=_loginAdmissionGate.WaitLimit))
                        return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.InvalidCredentials);

                    using (var transaction = _db.Database.BeginTransaction())
                    {
                        var user = await _deviceGuard.LockUserAsync(userId);
                        // Password reset, concurrent upgrade, or alias reassignment
                        // invalidates the projected proof. Only the exact locked
                        // credential and aliases can release this reservation.
                        if (cancellation.IsCancellationRequested ||
                            (cycle==1 && overall.Elapsed>=_loginAdmissionGate.WaitLimit) || user == null ||
                            !string.Equals(user.PasswordHash, credential.PasswordHash, StringComparison.Ordinal) ||
                            !string.Equals(user.Username, credential.Username, StringComparison.Ordinal) ||
                            !string.Equals(user.Email, credential.Email, StringComparison.Ordinal) ||
                            (cycle==1 && !string.Equals(user.SecurityStamp,credential.SecurityStamp,StringComparison.Ordinal)))
                            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.InvalidCredentials);
                        passwordVerified = true;

                        if (!user.IsActive)
                            return model_Result<UserSessionModel>.Fail("Tài khoản của bạn đã bị khóa. Vui lòng liên hệ Giáo viên hoặc Quản trị viên.");

                        if (AccountActivation.RequiresActivation(user))
                            return model_Result<UserSessionModel>.Fail(AccountActivation.NotActivatedMessage);

                        bool isTeacherWithoutPriorLogin = ShouldPromptTeacherGoogleLinkOnFirstLogin(user, hasGoogleLink: false);
                        bool promptTeacherGoogleLink = isTeacherWithoutPriorLogin &&
                            !await GoogleLinksForUser(_db.UserLogins.AsNoTracking(), user.Id).AnyAsync();

                        var allowed = await _deviceGuard.GuardAsync(user, attempt, AuthProviderType.Local);
                        if (allowed && upgradedHash != null) user.PasswordHash = upgradedHash;
                        await _db.SaveChangesAsync();
                        transaction.Commit();

                        if (!allowed)
                        {
                            return model_Result<UserSessionModel>.Fail(LoginDeviceGuardService.BlockedMessage);
                        }

                        var session = BuildAndStoreSession(user, AuthProviderType.Local);
                        if (promptTeacherGoogleLink)
                        {
                            session.ShouldPromptTeacherGoogleLink = true;
                            _sessionHelper.SetSession(session);
                        }

                        return model_Result<UserSessionModel>.Success(session, "Đăng nhập thành công.");
                    }
                }
                finally
                {
                    if(passwordVerified) await throttle.ReleaseVerifiedAsync(reservation);
                    else if(!proofStarted && !refundAttempted) await throttle.ReleaseUnusedReservationAsync(reservation);
                }
            }
            return model_Result<UserSessionModel>.Fail(LocalLoginThrottle.RejectedMessage);
        }

        // =====================================================================
        // 3. ĐĂNG NHẬP BẰNG GOOGLE (TỰ ĐỘNG LIÊN KẾT HOẶC TỰ SINH RECORD MỚI)
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> SignInOrProvisionGoogleAsync(string googleIdToken, LoginDeviceAttempt attempt)
        {
            var googleProvider = _authProviderFactory.GetProvider(AuthProviderType.Google);
            var verifyResult = await googleProvider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                GoogleIdToken = googleIdToken
            });

            if (!verifyResult.IsSuccess)
            {
                return model_Result<UserSessionModel>.Fail(verifyResult.Message);
            }

            AuthIdentityResult googleIdentity = verifyResult.Data;

            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    var userId = await _db.UserLogins.Where(l => l.Provider == AuthProviderType.Google &&
                        l.ProviderKey == googleIdentity.ProviderKey).Select(l => l.UserId).FirstOrDefaultAsync();
                    if (userId == 0)
                    {
                        userId = await _db.Users.Where(u => u.Email.ToLower() == googleIdentity.Email)
                            .Select(u => u.Id).FirstOrDefaultAsync();
                    }

                    var targetUser = await _deviceGuard.LockUserAsync(userId);
                    if (targetUser != null)
                    {
                        if (!targetUser.IsActive)
                            return model_Result<UserSessionModel>.Fail("Tài khoản của bạn đã bị khóa.");
                        if (AccountActivation.RequiresActivation(targetUser))
                            return model_Result<UserSessionModel>.Fail(AccountActivation.NotActivatedMessage);

                        if (!await CanUseGoogleIdentityAsync(targetUser, googleIdentity.ProviderKey, googleIdentity.Email))
                            return model_Result<UserSessionModel>.Fail("Địa chỉ này đã thuộc tài khoản ITExam có liên kết Google khác. Hãy đăng nhập bằng tài khoản đã liên kết.");

                        if (!await _deviceGuard.GuardAsync(targetUser, attempt, AuthProviderType.Google, googleIdentity.ProviderKey, googleIdentity.Email))
                        {
                            await _db.SaveChangesAsync();
                            transaction.Commit();
                            return model_Result<UserSessionModel>.Fail(LoginDeviceGuardService.BlockedMessage);
                        }
                    }
                    else
                    {
                        if (userId != 0)
                            return model_Result<UserSessionModel>.Fail("Tài khoản của bạn đã bị khóa.");
                        targetUser = new AppUser
                        {
                            Username = await GenerateUniqueUsernameFromEmailAsync(googleIdentity.Email),
                            FullName = googleIdentity.FullName,
                            Email = googleIdentity.Email,
                            Role = UserRole.Student,
                            IsActive = true,
                            CreatedAt = DateTime.Now
                        };
                        LoginDeviceGuardService.StartSession(targetUser, DateTime.UtcNow);
                        _db.Users.Add(targetUser);
                        await _db.SaveChangesAsync();
                    }

                    await SaveGoogleSignInLinkAsync(targetUser, googleIdentity.ProviderKey, googleIdentity.Email);
                    await _db.SaveChangesAsync();
                    transaction.Commit();

                    var sessionModel = BuildAndStoreSession(targetUser, AuthProviderType.Google,
                        googleIdentity.ProviderKey, googleIdentity.Email);
                    return model_Result<UserSessionModel>.Success(sessionModel, "Đăng nhập bằng Google thành công.");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    attempt.Token = null;
                    return model_Result<UserSessionModel>.Fail(SafeErrors.PublicMessage(ex, "Account.GoogleSignIn", "Chưa thể đăng nhập bằng Google. Vui lòng thử lại."));
                }
            }
        }

        public async Task<model_Result<UserSessionModel>> CompleteTransferAsync(string token, string verificationCode = null)
        {
            AppUser admittedUser = null;
            LoginTransferRequest admittedRequest = null;
            int[] recipients = null;
            var result = await _deviceGuard.WithBrowserRequestAsync(token, async (request, user) =>
            {
                if (request?.Provider == AuthProviderType.Google &&
                    !await CanUseGoogleIdentityAsync(user, request.GoogleSubject, request.GoogleEmail))
                    return model_Result<bool>.Fail("Liên kết Google đã thay đổi. Vui lòng đăng nhập lại.");

                var now = DateTime.UtcNow;
                if (verificationCode != null)
                {
                    var verification = await _deviceGuard.VerifyCodeAsync(request, user, token, verificationCode, now);
                    if (!verification.IsSuccess) return verification;
                }
                if (!LoginDeviceGuardService.TryConsume(request, user, now))
                    return model_Result<bool>.Fail("Yêu cầu chuyển thiết bị không còn hiệu lực hoặc chưa được xác nhận.");

                if (request.Provider == AuthProviderType.Google)
                    await SaveGoogleSignInLinkAsync(user, request.GoogleSubject, request.GoogleEmail);
                admittedUser = user;
                admittedRequest = request;
                recipients = await _deviceGuard.GetAlertRecipientsAsync(request, user);
                return model_Result<bool>.Success(true);
            });
            if (!result.IsSuccess) return model_Result<UserSessionModel>.Fail(result.Message);
            await new SignalRLoginAlertNotifier(_db).NotifyAsync(recipients);
            return model_Result<UserSessionModel>.Success(BuildAndStoreSession(admittedUser, admittedRequest.Provider,
                admittedRequest.GoogleSubject, admittedRequest.GoogleEmail));
        }

        private async Task<bool> CanUseGoogleIdentityAsync(AppUser user, string subject, string email)
        {
            if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email)) return false;
            var linkUserId = await _db.UserLogins.Where(l => l.Provider == AuthProviderType.Google && l.ProviderKey == subject)
                .Select(l => l.UserId).FirstOrDefaultAsync();
            return linkUserId != 0
                ? linkUserId == user.Id
                : string.Equals(user.Email, email, StringComparison.OrdinalIgnoreCase) &&
                  !await GoogleLinksForUser(_db.UserLogins, user.Id).AnyAsync();
        }

        private async Task SaveGoogleSignInLinkAsync(AppUser user, string subject, string email)
        {
            var link = await GoogleLinksForUser(_db.UserLogins, user.Id).FirstOrDefaultAsync(l => l.ProviderKey == subject);
            bool isLatestLink = link == null || await IsLatestGoogleLinkAsync(link);
            await SyncGoogleEmailAsync(user, email, isLatestLink, requireSync: false,
                normalized => TryWriteGoogleEmailAsync(user.Id, normalized));

            SaveGoogleLink(user.Id, subject, email, link);
        }

        private static string GoogleEmailConflictMessage(string email) =>
            $"Email Google {email} trùng với email hoặc tên đăng nhập của tài khoản ITExam khác. Không thể liên kết.";

        private void SaveGoogleLink(int userId, string subject, string email, UserLogin link)
        {
            if (link == null)
            {
                link = new UserLogin { UserId = userId, Provider = AuthProviderType.Google, ProviderKey = subject, LinkedAt = DateTime.Now };
                _db.UserLogins.Add(link);
            }
            link.ProviderEmail = email;
        }

        private async Task<bool> IsLatestGoogleLinkAsync(UserLogin link)
        {
            return !await NewerGoogleLinks(GoogleLinksForUser(_db.UserLogins, link.UserId), link).AnyAsync();
        }

        internal static IQueryable<UserLogin> NewerGoogleLinks(IQueryable<UserLogin> links, UserLogin link)
        {
            var linkedAt = link.LinkedAt;
            var id = link.Id;
            return links.Where(l => l.LinkedAt > linkedAt || (l.LinkedAt == linkedAt && l.Id > id));
        }

        internal static async Task<bool> SyncGoogleEmailAsync(AppUser user, string email, bool isLatestLink,
            bool requireSync, Func<string, Task<bool>> tryWriteEmail)
        {
            if (!isLatestLink) return true;

            string normalized = email.Trim().ToLowerInvariant();
            if (string.Equals(user.Email?.Trim(), normalized, StringComparison.OrdinalIgnoreCase)) return true;
            if (!await tryWriteEmail(normalized)) return !requireSync;

            user.Email = normalized;
            return true;
        }

        internal const string WriteGoogleEmailSql =
            "UPDATE dbo.Users SET Email = @p0 WHERE Id = @p1 AND NOT EXISTS " +
            "(SELECT 1 FROM dbo.Users WHERE Id <> @p1 AND (LOWER(Username) = @p0 OR LOWER(Email) = @p0))";

        private async Task<bool> TryWriteGoogleEmailAsync(int userId, string email)
        {
            try
            {
                return await _db.Database.ExecuteSqlCommandAsync(WriteGoogleEmailSql, email, userId) == 1;
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                return false;
            }
        }

        // =====================================================================
        // 4. LIÊN KẾT TÀI KHOẢN GOOGLE CHO NGƯỜI DÙNG ĐANG ĐĂNG NHẬP LOCAL
        // =====================================================================
        public async Task<model_Result<bool>> LinkGoogleToCurrentAccountAsync(string googleIdToken, bool verifyExistingOnly = false)
        {
            // Kiểm tra lại phiên đăng nhập hiện tại với Database trước khi ghi
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            var googleProvider = _authProviderFactory.GetProvider(AuthProviderType.Google);
            var verifyResult = await googleProvider.VerifyTokenOrInputAsync(new AuthCredentialRequest
            {
                GoogleIdToken = googleIdToken
            });

            if (!verifyResult.IsSuccess)
            {
                return model_Result<bool>.Fail(verifyResult.Message);
            }

            AuthIdentityResult googleIdentity = verifyResult.Data;
            int currentUserId = sessionCheck.Data.UserId;
            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await _deviceGuard.LockCurrentUserAsync(sessionCheck.Data);
                if (user == null)
                    return model_Result<bool>.Fail("Phiên đăng nhập không còn hiệu lực.");

                // Kiểm tra xem tài khoản Google này đã gắn với một User khác chưa
                var existingGoogleLink = await _db.UserLogins
                    .FirstOrDefaultAsync(l => l.Provider == AuthProviderType.Google && l.ProviderKey == googleIdentity.ProviderKey);

                string linkError;
                if (!CanLinkOrVerifyGoogleIdentity(currentUserId, existingGoogleLink, verifyExistingOnly, out linkError))
                {
                    return model_Result<bool>.Fail(linkError);
                }

                bool isLatestLink = existingGoogleLink == null || await IsLatestGoogleLinkAsync(existingGoogleLink);
                if (!await SyncGoogleEmailAsync(user, googleIdentity.Email, isLatestLink, requireSync: true,
                    normalized => TryWriteGoogleEmailAsync(user.Id, normalized)))
                {
                    return model_Result<bool>.Fail(GoogleEmailConflictMessage(googleIdentity.Email));
                }

                SaveGoogleLink(currentUserId, googleIdentity.ProviderKey, googleIdentity.Email, existingGoogleLink);
                await _db.SaveChangesAsync();
                transaction.Commit();
                sessionCheck.Data.Email = user.Email;
                BindVerifiedGoogleSession(sessionCheck.Data, googleIdentity.ProviderKey, googleIdentity.Email);
                _sessionHelper.SetSession(sessionCheck.Data);

                return model_Result<bool>.Success(true, existingGoogleLink != null
                    ? "Tài khoản Google này đã được liên kết và xác minh cho phiên hiện tại."
                    : "Liên kết tài khoản Google thành công! Email đăng nhập ITExam đã được đồng bộ.");
            }
        }

        internal static bool CanLinkOrVerifyGoogleIdentity(
            int currentUserId,
            UserLogin existingGoogleLink,
            bool verifyExistingOnly,
            out string errorMessage)
        {
            if (existingGoogleLink != null && existingGoogleLink.UserId != currentUserId)
            {
                errorMessage = "Tài khoản Google này đã được liên kết với một tài khoản khác trong hệ thống.";
                return false;
            }

            if (verifyExistingOnly && existingGoogleLink == null)
            {
                errorMessage = "Tài khoản Google vừa chọn không khớp với tài khoản Google đã liên kết của bạn. Hãy chọn đúng tài khoản Google đã liên kết.";
                return false;
            }

            errorMessage = null;
            return true;
        }

        internal static bool ShouldPromptTeacherGoogleLinkOnFirstLogin(AppUser user, bool hasGoogleLink)
        {
            return user != null &&
                   user.Role == UserRole.Teacher &&
                   !hasGoogleLink &&
                   !user.GoogleLinkPromptHandled;
        }

        internal static void BindVerifiedGoogleSession(UserSessionModel session, string subject, string email)
        {
            if (session == null || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(email))
            {
                return;
            }

            session.VerifiedGoogleSubject = subject.Trim();
            session.VerifiedGoogleEmail = email.Trim();
            session.ShouldPromptTeacherGoogleLink = false;
        }

        // =====================================================================
        // 5. ĐẶT MẬT KHẨU LOCAL CHO TÀI KHOẢN TẠO TỪ GOOGLE
        // =====================================================================
        public async Task<model_Result<bool>> ActivateImportedAccountAsync(ActivateAccountViewModel model)
        {
            const string invalid = "Tên đăng nhập hoặc mã kích hoạt không đúng, hoặc tài khoản đã được kích hoạt.";
            string username = (model?.Username ?? string.Empty).Trim().ToLower();
            if (username.Length == 0)
            {
                return model_Result<bool>.Fail(invalid);
            }

            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Username.ToLower() == username);
            string pendingCodeHash = user?.ActivationCodeHash;
            if (!AccountActivation.TryActivate(user, model.ActivationCode, model.NewPassword))
            {
                return model_Result<bool>.Fail(invalid);
            }

            // Chỉ request đầu tiên khớp mã còn hiệu lực được ghi; request đồng thời dùng lại mã sẽ cập nhật 0 dòng.
            int changed = await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Users SET PasswordHash = @p0, ActivationCodeHash = NULL, SecurityStamp = @p1, UpdatedAt = @p2 " +
                "WHERE Id = @p3 AND ActivationCodeHash = @p4 AND IsActive = 1",
                user.PasswordHash, user.SecurityStamp, user.UpdatedAt, user.Id, pendingCodeHash);
            if (changed != 1)
            {
                return model_Result<bool>.Fail(invalid);
            }
            return model_Result<bool>.Success(true, "Kích hoạt thành công! Hãy đăng nhập bằng tên đăng nhập và mật khẩu mới.");
        }

        public async Task<model_Result<bool>> SetLocalPasswordAsync(SetLocalPasswordViewModel model, UserRole role)
        {
            if (model == null || string.IsNullOrWhiteSpace(model.NewPassword) || model.NewPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(model.NewPassword, model.ConfirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await _deviceGuard.LockCurrentUserAsync(sessionCheck.Data);
                if (!AccountProfileRules.CanOwnProfile(user, sessionCheck.Data, role))
                {
                    return model_Result<bool>.Fail("Phiên đăng nhập không còn hiệu lực.");
                }

                if (!string.IsNullOrWhiteSpace(user.PasswordHash))
                {
                    return model_Result<bool>.Fail("Tài khoản đã có mật khẩu ITExam. Vui lòng dùng mục Đổi mật khẩu.");
                }

                user.PasswordHash = PasswordHasherHelper.HashPassword(model.NewPassword);
                user.SecurityStamp = Guid.NewGuid().ToString("N");
                user.ActiveSessionStamp = user.SecurityStamp;
                user.UpdatedAt = DateTime.Now;

                await _db.SaveChangesAsync();
                transaction.Commit();

                // Cập nhật lại SecurityStamp mới vào Session hiện tại để không làm văng người dùng
                var updatedSession = sessionCheck.Data;
                updatedSession.SecurityStamp = user.SecurityStamp;
                _sessionHelper.SetSession(updatedSession);

                return model_Result<bool>.Success(true, "Thiết lập mật khẩu thành công! Bạn có thể đăng nhập bằng Tên đăng nhập/Email và mật khẩu này.");
            }
        }

        public async Task<model_Result<bool>> ChangeLocalPasswordAsync(ChangePasswordViewModel model, UserRole role)
        {
            if (model == null || string.IsNullOrWhiteSpace(model.CurrentPassword))
            {
                return model_Result<bool>.Fail("Vui lòng nhập mật khẩu hiện tại.");
            }

            if (string.IsNullOrWhiteSpace(model.NewPassword) || model.NewPassword.Length < 6)
            {
                return model_Result<bool>.Fail("Mật khẩu mới phải có ít nhất 6 ký tự.");
            }

            if (!string.Equals(model.NewPassword, model.ConfirmPassword, StringComparison.Ordinal))
            {
                return model_Result<bool>.Fail("Mật khẩu xác nhận không khớp.");
            }

            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<bool>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            using (var transaction = _db.Database.BeginTransaction())
            {
                var user = await _deviceGuard.LockCurrentUserAsync(sessionCheck.Data);
                if (!AccountProfileRules.CanChangeOwnPassword(user, sessionCheck.Data, role))
                {
                    return model_Result<bool>.Fail("Phiên đăng nhập không còn hiệu lực.");
                }

                var ruleResult = AccountProfileRules.ApplyLocalPasswordChange(user, model.CurrentPassword, model.NewPassword, model.ConfirmPassword);
                if (!ruleResult.IsSuccess)
                {
                    return ruleResult;
                }

                user.ActiveSessionStamp = user.SecurityStamp;
                await _db.SaveChangesAsync();
                transaction.Commit();

                var updatedSession = sessionCheck.Data;
                updatedSession.SecurityStamp = user.SecurityStamp;
                _sessionHelper.SetSession(updatedSession);

                return model_Result<bool>.Success(true, "Đổi mật khẩu thành công.");
            }
        }

        internal static IQueryable<SchoolClass> ProfileEnrollmentClasses(IQueryable<SchoolClass> classes, int schoolId)
        {
            var schoolYear = SchoolClass.GetSchoolYear(DateTime.Now);
            return classes.Where(c => c.SchoolId == schoolId && c.IsActive && c.School.IsActive && c.SchoolYear == schoolYear);
        }

        // =====================================================================
        // 6. CẬP NHẬT TRƯỜNG & LỚP CHO HỌC SINH ĐĂNG NHẬP GOOGLE LẦN ĐẦU
        // =====================================================================
        public async Task<model_Result<UserSessionModel>> CompleteStudentProfileAsync(CompleteProfileViewModel model)
        {
            var sessionCheck = await _verificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!sessionCheck.IsSuccess)
            {
                return model_Result<UserSessionModel>.SessionFail(sessionCheck.VerifyStatus, sessionCheck.Message);
            }

            using (var transaction = _db.Database.BeginTransaction())
            {
                var lockedClassId = await _db.Database.SqlQuery<int?>(
                    "SELECT Id FROM dbo.Classes WITH (UPDLOCK, HOLDLOCK) WHERE Id = @p0 AND SchoolId = @p1",
                    model.ClassId, model.SchoolId).SingleOrDefaultAsync();
                var targetClass = lockedClassId.HasValue
                    ? await ProfileEnrollmentClasses(_db.Classes, model.SchoolId).Include(c => c.School).AsNoTracking()
                        .SingleOrDefaultAsync(c => c.Id == lockedClassId.Value)
                    : null;
                if (targetClass == null)
                {
                    return model_Result<UserSessionModel>.Fail("Trường hoặc lớp đã chọn không mở đăng ký trong năm học hiện tại.");
                }

                var user = await _deviceGuard.LockCurrentUserAsync(sessionCheck.Data);
                if (user == null)
                {
                    return model_Result<UserSessionModel>.Fail("Không tìm thấy tài khoản.");
                }

                if (user.ClassId != targetClass.Id)
                {
                    int studentCount = await _db.Users.CountAsync(u =>
                        u.ClassId == targetClass.Id && u.Role == UserRole.Student && u.IsActive);
                    if (studentCount >= targetClass.MaxStudents)
                    {
                        return model_Result<UserSessionModel>.Fail(
                            $"Lớp {targetClass.ClassName} đã đủ sĩ số ({studentCount}/{targetClass.MaxStudents}). Vui lòng liên hệ giáo viên chủ nhiệm.");
                    }
                }

                user.FullName = model.FullName.Trim();
                user.SchoolId = targetClass.SchoolId;
                user.ClassId = targetClass.Id;
                user.UpdatedAt = DateTime.Now;

                await _db.SaveChangesAsync();
                transaction.Commit();

                user.School = targetClass.School;
                user.SchoolClass = targetClass;

                var updatedSession = BuildAndStoreSession(user, sessionCheck.Data.AuthProvider,
                    sessionCheck.Data.VerifiedGoogleSubject, sessionCheck.Data.VerifiedGoogleEmail);
                return model_Result<UserSessionModel>.Success(updatedSession, "Hoàn tất thông tin Trường và Lớp học thành công.");
            }
        }

        public async Task SignOutAsync()
        {
            var currentSession = _sessionHelper.GetCurrentSession();
            if (currentSession != null && currentSession.IsTeacher)
            {
                await _gradingGrants.RevokeForTeacherAsync(currentSession.UserId, "teacher_signout");
            }
            await _deviceGuard.EndAsync(currentSession);
            _sessionHelper.ClearSession();
        }

        #region --- Các hàm phụ trợ nội bộ ---
        internal static IQueryable<UserLogin> GoogleLinksForUser(IQueryable<UserLogin> links, int userId)
        {
            return links.Where(l => l.UserId == userId && l.Provider == AuthProviderType.Google);
        }

        private UserSessionModel BuildAndStoreSession(AppUser user, AuthProviderType authProvider,
            string verifiedGoogleSubject = null, string verifiedGoogleEmail = null)
        {
            bool profileCompleted = (user.Role != UserRole.Student) ||
                                    (user.SchoolId.HasValue && user.ClassId.HasValue && user.SchoolClass != null);

            var sessionModel = new UserSessionModel
            {
                UserId = user.Id,
                Username = user.Username,
                FullName = user.FullName,
                Email = user.Email,
                Role = user.Role,
                SchoolId = user.SchoolId,
                SchoolName = user.School?.SchoolName,
                ClassId = user.ClassId,
                ClassName = user.SchoolClass?.ClassName,
                Grade = user.SchoolClass?.Grade,
                AuthProvider = authProvider,
                VerifiedGoogleSubject = verifiedGoogleSubject,
                VerifiedGoogleEmail = verifiedGoogleEmail,
                SecurityStamp = user.SecurityStamp,
                AvatarKey = user.AvatarKey,
                IsProfileCompleted = profileCompleted,
                LastVerifiedAt = DateTime.Now
            };

            _sessionHelper.SetSession(sessionModel);
            return sessionModel;
        }

        private async Task<string> GenerateUniqueUsernameFromEmailAsync(string email)
        {
            string prefix = email.Split('@')[0].ToLowerInvariant();
            string candidate = prefix;
            int suffix = 1;

            while (await _db.Users.AnyAsync(u => u.Username.ToLower() == candidate))
            {
                candidate = $"{prefix}_{suffix}";
                suffix++;
            }

            return candidate;
        }
        #endregion
    }
}