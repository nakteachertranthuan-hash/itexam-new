using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Security;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Email;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Auth;
using itexam_v2.Services;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Email;

namespace itexam_v2.Controllers
{
    /// <summary>
    /// Controller quản lý Đăng nhập, Đăng ký, Liên kết Google và Hoàn thiện hồ sơ theo kiến trúc Thin Controller.
    /// </summary>
    public class AccountController : Controller
    {
        private const string PasswordResetSessionKey = "ITExam_VerifiedPasswordResetToken";
        private const string PasswordResetEmailViewPath = "~/Views/Emails/PasswordResetCode.cshtml";
        private const string TransferTokenKey = "ITExam_LoginTransferToken";
        private const string TransferReturnUrlKey = "ITExam_LoginTransferReturnUrl";

        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAccountOrchestratorService _accountService;
        private readonly IAccountProfileService _profileService;
        private readonly IPasswordResetService _passwordResetService;
        private readonly LoginDeviceGuardService _deviceGuard;
        private readonly IEmailSenderService _emailSender;

        private bool FunctionalRequestAuthorized => QaIsolation.FunctionalEnabled &&
            ControllerContext?.HttpContext?.Items[QaIsolation.FunctionalRequestKey] is bool admitted && admitted;

        public AccountController()
        {
            // Smoke/invalid functional configuration never constructs a DbContext.
            if (QaIsolation.Enabled && !QaIsolation.FunctionalEnabled) return;
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            var providerFactory = new AuthProviderFactory();
            var verificationService = new AuthVerificationService(_db, _sessionHelper);
            _accountService = new AccountOrchestratorService(_db, _sessionHelper, providerFactory, verificationService);
            // Functional QA only uses real local auth and SQL session; no email/profile/reset services.
            if (QaIsolation.Enabled) return;
            _profileService = new AccountProfileService(_db, _sessionHelper, verificationService);
            _emailSender = new GoogleWorkspaceEmailService();
            _passwordResetService = new PasswordResetService(_db, _emailSender);
            _deviceGuard = new LoginDeviceGuardService(_db);
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<ActionResult> Login(string returnUrl)
        {
            if (QaIsolation.Enabled)
            {
                if (!QaIsolation.FunctionalRequested) return View("QaLoginSmoke");
                if (!FunctionalRequestAuthorized) return new HttpStatusCodeResult(503);
                var qaSession = _sessionHelper.GetCurrentSession();
                if (qaSession != null)
                {
                    if (!QaIsolation.IsConfiguredSyntheticStudent(qaSession.UserId, qaSession.Username, qaSession.Email, qaSession.Role) ||
                        qaSession.AuthProvider != AuthProviderType.Local)
                        return new HttpStatusCodeResult(503);
                    return Redirect(QaIsolation.FunctionalProofPath);
                }
                return View("QaLoginFunctional");
            }
            if (_sessionHelper.GetCurrentSession() != null)
            {
                if ((await new AuthVerificationService(_db, _sessionHelper).VerifyActiveSessionAsync(requireCompletedProfile: false)).IsSuccess)
                    return RedirectToDefaultDashboard();
            }
            else if (User?.Identity is FormsIdentity)
            {
                _sessionHelper.ClearSession();
            }

            return View(new LoginViewModel { ReturnUrl = returnUrl });
        }

        /// <summary>
        /// Xử lý đăng nhập bằng tài khoản nội bộ (Local).
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> Login(LoginViewModel model)
        {
            bool functional = QaIsolation.FunctionalRequested;
            if (QaIsolation.Enabled && (!FunctionalRequestAuthorized || model == null ||
                !QaIsolation.IsConfiguredSyntheticUsername(model.UsernameOrEmail) ||
                model.ReturnUrl != QaIsolation.FunctionalProofPath))
                return new HttpStatusCodeResult(503);

            if (!ModelState.IsValid)
            {
                if (functional) return new HttpStatusCodeResult(401);
                return View(model);
            }

            var attempt = GetDeviceAttempt();
            var result = await _accountService.SignInLocalAsync(model, attempt);
            if (!result.IsSuccess)
            {
                if (functional) return new HttpStatusCodeResult(401);
                if (attempt.Token != null)
                    return Redirect(await BeginTransferAsync(attempt, model.ReturnUrl));
                ModelState.AddModelError(string.Empty, result.Message);
                return View(model);
            }
            // ==============================================================
            // Cấp Cookie sau khi Service báo đăng nhập thành công
            // ==============================================================
            _sessionHelper.SetAuthCookie(result.Data);
            ClearTransfer();

            // Use the normal cookie/session and local auth path, but never expose a real dashboard.
            if (functional) return Redirect(QaIsolation.FunctionalProofPath);

            if (result.Data.IsStudent && !result.Data.IsProfileCompleted)
            {
                return RedirectToAction("CompleteProfile");
            }

            if (!string.IsNullOrWhiteSpace(model.ReturnUrl) && Url.IsLocalUrl(model.ReturnUrl))
            {
                return Redirect(model.ReturnUrl);
            }

            return RedirectToDefaultDashboard();
        }

        // This action is not available in ordinary production or anonymous QA smoke.
        // It proves the existing SQL-backed session and local account verification, returning no user data.
        [HttpGet]
        [AllowAnonymous]
        public async Task<ActionResult> QaSessionProof()
        {
            if (!FunctionalRequestAuthorized) return HttpNotFound();
            var session = _sessionHelper.GetCurrentSession();
            if (session == null || !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role) ||
                session.AuthProvider != AuthProviderType.Local)
                return new HttpStatusCodeResult(401);
            var result = await new AuthVerificationService(_db, _sessionHelper)
                .VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!result.IsSuccess || result.Data == null ||
                !QaIsolation.IsConfiguredSyntheticStudent(result.Data.UserId, result.Data.Username, result.Data.Email, result.Data.Role) ||
                result.Data.AuthProvider != AuthProviderType.Local)
                return new HttpStatusCodeResult(401);
            return View("QaFunctionalSession");
        }

        [HttpGet]
        [AllowAnonymous]
        public ActionResult Activate()
        {
            if (_sessionHelper.GetCurrentSession() != null)
            {
                return RedirectToDefaultDashboard();
            }

            return View(new ActivateAccountViewModel());
        }

        /// <summary>
        /// Kích hoạt tài khoản nhập từ Excel bằng mã dùng một lần do giáo viên phát và đặt mật khẩu riêng.
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> Activate(ActivateAccountViewModel model)
        {
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var result = await _accountService.ActivateImportedAccountAsync(model);
            if (!result.IsSuccess)
            {
                ModelState.AddModelError(string.Empty, result.Message);
                return View(new ActivateAccountViewModel { Username = model.Username });
            }

            ViewBag.Activated = true;
            ViewBag.Message = result.Message;
            return View(new ActivateAccountViewModel());
        }

        [AcceptVerbs(HttpVerbs.Get | HttpVerbs.Post)]
        [AllowAnonymous]
        public ActionResult Register()
        {
            TempData["RegistrationNotice"] = "Học sinh đăng ký tài khoản bằng Google. Vui lòng chọn Đăng nhập bằng Google.";
            return RedirectToAction("Login");
        }

        /// <summary>
        /// Xử lý đăng nhập hoặc tự động tạo mới tài khoản thông qua Google ID Token (gọi qua AJAX).
        /// </summary>
        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> GoogleLogin(string idToken, string returnUrl)
        {
            var attempt = GetDeviceAttempt();
            var result = await _accountService.SignInOrProvisionGoogleAsync(idToken, attempt);
            if (!result.IsSuccess)
            {
                if (attempt.Token != null)
                    return Json(model_Result<object>.Success(new { redirectUrl = await BeginTransferAsync(attempt, returnUrl) }, result.Message));
                return Json(model_Result<object>.Fail(result.Message));
            }

            // ==============================================================
            // Cấp Cookie cho user đăng nhập bằng Google
            // ==============================================================
            _sessionHelper.SetAuthCookie(result.Data);
            ClearTransfer();

            string redirectUrl = (result.Data.IsStudent && !result.Data.IsProfileCompleted)
                ? Url.Action("CompleteProfile", "Account")
                : (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl)
                    ? returnUrl
                    : GetDashboardUrlByRole(result.Data.Role));

            return Json(model_Result<object>.Success(new { redirectUrl }, result.Message));
        }

        [HttpGet]
        [AllowAnonymous]
        [OutputCache(NoStore = true, Duration = 0, VaryByParam = "None")]
        public async Task<ActionResult> LoginTransfer()
        {
            if (TransferToken == null) return RedirectToAction("Login");
            return View(await _deviceGuard.GetStateAsync(TransferToken));
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> LoginTransferStatus()
        {
            var state = await _deviceGuard.GetStateAsync(TransferToken, includeRecoveryOptions: false);
            return Json(new { status = state.Status.ToString(), teacherHelpDeclined = state.TeacherHelpDeclined });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SendLoginTransferCode()
        {
            return Json(await _deviceGuard.SendCodeAsync(TransferToken, _emailSender,
                code => RazorViewRenderer.RenderViewToString(ControllerContext, "~/Views/Emails/LoginTransferCode.cshtml", code)));
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> VerifyLoginTransferCode(string code)
        {
            return await FinishTransferAsync(code ?? string.Empty);
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> VerifyLoginTransferSecretCode(string code)
        {
            var verification = await _deviceGuard.VerifySecretCodeAsync(TransferToken, code, Request.UserHostAddress);
            if (!verification.IsSuccess) return Json(model_Result<object>.Fail(verification.Message));
            return await FinishTransferAsync();
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> RequestLoginTransferHelp()
        {
            var result = await _deviceGuard.RequestTeacherHelpAsync(TransferToken);
            return Json(new
            {
                result.IsSuccess,
                result.Message,
                sentAt = result.IsSuccess ? result.Data.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") : null
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> CompleteLoginTransfer() => FinishTransferAsync();

        private async Task<JsonResult> FinishTransferAsync(string code = null)
        {
            var result = await _accountService.CompleteTransferAsync(TransferToken, code);
            if (!result.IsSuccess) return Json(model_Result<object>.Fail(result.Message));

            string returnUrl = Session?[TransferReturnUrlKey] as string;
            ClearTransfer();
            _sessionHelper.SetAuthCookie(result.Data);
            string redirectUrl = await GetTransferDestinationAsync(result.Data, returnUrl);
            return Json(model_Result<object>.Success(new { redirectUrl }));
        }

        private async Task<string> GetTransferDestinationAsync(UserSessionModel user, string returnUrl)
        {
            if (user.IsStudent && !user.IsProfileCompleted) return Url.Action("CompleteProfile");
            if (Url.IsLocalUrl(returnUrl)) return returnUrl;

            if (user.IsStudent)
            {
                var now = System.DateTime.Now;
                var scopedExams = AccessScopeService.ExamsInScope(_db.Exams.AsNoTracking(), user);
                int examId = await _db.ExamAttempts.AsNoTracking().Where(a => a.StudentId == user.UserId &&
                        a.Status == ExamAttemptStatus.Doing && a.ExpiresAt > now &&
                        scopedExams.Any(e => e.Id == a.ExamId && e.IsPublished && e.Grade == user.Grade))
                    .OrderBy(a => a.ExpiresAt).ThenBy(a => a.Id).Select(a => a.ExamId).FirstOrDefaultAsync();
                if (examId != 0) return Url.Action("TakeExam", "Exam", new { id = examId, resumeOnly = true });
            }
            return GetDashboardUrlByRole(user.Role);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DecideLoginTransfer(int id, bool approve)
        {
            return Json(await _deviceGuard.DecideAsync(id, _sessionHelper.GetCurrentSession(), approve));
        }

        private string TransferToken => Session?[TransferTokenKey] as string;

        private LoginDeviceAttempt GetDeviceAttempt()
        {
            return new LoginDeviceAttempt { IpAddress = Request.UserHostAddress, UserAgent = Request.UserAgent };
        }

        private async Task<string> BeginTransferAsync(LoginDeviceAttempt attempt, string returnUrl)
        {
            Session[TransferTokenKey] = attempt.Token;
            Session[TransferReturnUrlKey] = Url.IsLocalUrl(returnUrl) ? returnUrl : null;
            await new SignalRLoginAlertNotifier(_db).NotifyAsync(attempt.AlertRecipients);
            return Url.Action("LoginTransfer");
        }

        private void ClearTransfer()
        {
            Session?.Remove(TransferTokenKey);
            Session?.Remove(TransferReturnUrlKey);
        }

        /// <summary>
        /// Liên kết tài khoản Google vào tài khoản Local đang đăng nhập.
        /// </summary>
        [HttpPost]
        [CustomAuth(UserRole.Admin, UserRole.Teacher, UserRole.Student, RequireCompletedProfile = false)]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> LinkGoogleAccount(string idToken, bool verifyExistingOnly = false)
        {
            var result = await _accountService.LinkGoogleToCurrentAccountAsync(idToken, verifyExistingOnly);
            return Json(result);
        }

        /// <summary>
        /// Trang cập nhật Trường và Lớp cho học sinh mới đăng nhập lần đầu qua Google.
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, RequireCompletedProfile = false)]
        public async Task<ActionResult> CompleteProfile()
        {
            var session = _sessionHelper.GetCurrentSession();
            if (session.IsProfileCompleted)
            {
                return RedirectToDefaultDashboard();
            }

            ViewBag.Schools = await _db.Schools
                .AsNoTracking()
                .Where(s => s.IsActive)
                .OrderBy(s => s.SchoolName)
                .ToListAsync();

            return View(new CompleteProfileViewModel { FullName = session.FullName });
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, RequireCompletedProfile = false)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> CompleteProfile(CompleteProfileViewModel model)
        {
            if (!ModelState.IsValid)
            {
                ViewBag.Schools = await _db.Schools.AsNoTracking().Where(s => s.IsActive).ToListAsync();
                return View(model);
            }

            var result = await _accountService.CompleteStudentProfileAsync(model);
            if (!result.IsSuccess)
            {
                ModelState.AddModelError(string.Empty, result.Message);
                ViewBag.Schools = await _db.Schools.AsNoTracking().Where(s => s.IsActive).ToListAsync();
                return View(model);
            }

            return RedirectToDefaultDashboard();
        }

        /// <summary>
        /// API lấy danh sách Lớp học theo Trường học (phục vụ Dropdown chọn Trường -> Lớp).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, RequireCompletedProfile = false)]
        public async Task<JsonResult> GetClassesBySchool(int schoolId)
        {
            var classes = await AccountOrchestratorService.ProfileEnrollmentClasses(_db.Classes, schoolId)
                .AsNoTracking()
                .Where(c => c.Students.Count(u => u.Role == UserRole.Student && u.IsActive) < c.MaxStudents)
                .OrderBy(c => c.Grade)
                .ThenBy(c => c.ClassName)
                .Select(c => new
                {
                    c.Id,
                    c.ClassName,
                    Grade = (int)c.Grade
                })
                .ToListAsync();

            return Json(model_Result<object>.Success(classes), JsonRequestBehavior.AllowGet);
        }
        /// <summary>
        /// Trang Hồ sơ cá nhân của Học sinh (chỉ học sinh truy cập).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        public new Task<ActionResult> Profile() => RenderProfileAsync(UserRole.Student);

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public Task<ActionResult> TeacherProfile() => RenderProfileAsync(UserRole.Teacher);

        private async Task<ActionResult> RenderProfileAsync(UserRole role)
        {
            var result = await _profileService.GetProfileAsync(role);
            if (!result.IsSuccess)
            {
                return RedirectToAction("Login", "Account");
            }

            return View("Profile", result.Data);
        }

        /// <summary>
        /// Trả ảnh đại diện riêng tư của chính học sinh đang đăng nhập (kiểm tra quyền chủ sở hữu mỗi lần xem, không lộ URL R2).
        /// </summary>
        [HttpGet]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true, RequireCompletedProfile = false)]
        public Task<ActionResult> MyAvatar(string v = null) => ReadAvatarAsync(v, UserRole.Student);

        [HttpGet]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        public Task<ActionResult> TeacherAvatar(string v = null) => ReadAvatarAsync(v, UserRole.Teacher);

        private async Task<ActionResult> ReadAvatarAsync(string version, UserRole role)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            Response.AppendHeader("X-Content-Type-Options", "nosniff");

            var result = await _profileService.GetMyAvatarAsync(version, role);
            if (!result.IsSuccess || result.Data == null)
            {
                return HttpNotFound();
            }

            return File(result.Data.Content, result.Data.ContentType);
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> UploadAvatar(HttpPostedFileBase avatar) =>
            UploadAvatarAsync(avatar, UserRole.Student, nameof(MyAvatar));

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> UploadTeacherAvatar(HttpPostedFileBase avatar) =>
            UploadAvatarAsync(avatar, UserRole.Teacher, nameof(TeacherAvatar));

        private async Task<JsonResult> UploadAvatarAsync(HttpPostedFileBase avatar, UserRole role, string avatarAction)
        {
            if (avatar == null || avatar.ContentLength <= 0 || avatar.ContentLength > AvatarImageProcessor.MaxAvatarBytes)
            {
                return Json(model_Result<object>.Fail("Vui lòng chọn tệp ảnh JPG hoặc PNG (tối đa 2 MB)."));
            }

            byte[] content;
            using (var buffer = new MemoryStream())
            {
                await avatar.InputStream.CopyToAsync(buffer);
                content = buffer.ToArray();
            }

            var result = await _profileService.UploadAvatarAsync(content, role);
            if (!result.IsSuccess)
            {
                return Json(model_Result<object>.Fail(result.Message));
            }

            string avatarUrl = Url.Action(avatarAction, "Account", new { v = result.Data });
            return Json(model_Result<object>.Success(new
            {
                avatarUrl,
                avatarVersion = result.Data
            }, result.Message));
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> RemoveAvatar() => RemoveAvatarAsync(UserRole.Student);

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> RemoveTeacherAvatar() => RemoveAvatarAsync(UserRole.Teacher);

        private async Task<JsonResult> RemoveAvatarAsync(UserRole role)
        {
            var result = await _profileService.RemoveAvatarAsync(role);
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> ChangePassword(ChangePasswordViewModel model) => ChangePasswordAsync(model, UserRole.Student);

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> ChangeTeacherPassword(ChangePasswordViewModel model) => ChangePasswordAsync(model, UserRole.Teacher);

        [HttpPost]
        [CustomAuth(UserRole.Admin, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> ChangeAdminPassword(ChangePasswordViewModel model) => ChangePasswordAsync(model, UserRole.Admin);

        private async Task<JsonResult> ChangePasswordAsync(ChangePasswordViewModel model, UserRole role)
        {
            if (!ModelState.IsValid)
            {
                string firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))
                    ?? "Thông tin mật khẩu chưa hợp lệ.";
                return Json(model_Result<bool>.Fail(firstError));
            }

            var result = await _accountService.ChangeLocalPasswordAsync(model, role);
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Student, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> SetLocalPassword(SetLocalPasswordViewModel model) => SetLocalPasswordAsync(model, UserRole.Student);

        [HttpPost]
        [CustomAuth(UserRole.Teacher, VerifyWithDatabase = true)]
        [ValidateAntiForgeryToken]
        public Task<JsonResult> SetTeacherLocalPassword(SetLocalPasswordViewModel model) => SetLocalPasswordAsync(model, UserRole.Teacher);

        private async Task<JsonResult> SetLocalPasswordAsync(SetLocalPasswordViewModel model, UserRole role)
        {
            if (!ModelState.IsValid)
            {
                string firstError = ModelState.Values
                    .SelectMany(v => v.Errors)
                    .Select(e => e.ErrorMessage)
                    .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m))
                    ?? "Thông tin mật khẩu chưa hợp lệ.";
                return Json(model_Result<bool>.Fail(firstError));
            }

            var result = await _accountService.SetLocalPasswordAsync(model, role);
            return Json(result);
        }

        [HttpPost]
        [CustomAuth(UserRole.Admin, UserRole.Teacher, UserRole.Student, RequireCompletedProfile = false)]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> Logout()
        {
            bool functional = QaIsolation.FunctionalRequested;
            if (QaIsolation.Enabled)
            {
                if (!FunctionalRequestAuthorized) return new HttpStatusCodeResult(503);
                var session = _sessionHelper.GetCurrentSession();
                if (session == null || !QaIsolation.IsConfiguredSyntheticStudent(session.UserId, session.Username, session.Email, session.Role) ||
                    session.AuthProvider != AuthProviderType.Local)
                    return new HttpStatusCodeResult(401);
            }
            await _accountService.SignOutAsync();
            if (functional) return Redirect(QaIsolation.FunctionalLoginPath);
            return RedirectToAction("Index", "Home");
        }

        // =========================================================================
        // 4. TỰ KHÔI PHỤC MẬT KHẨU QUA EMAIL GOOGLE ĐÃ LIÊN KẾT
        // =========================================================================

        [HttpGet]
        [AllowAnonymous]
        public ActionResult ForgotPassword()
        {
            return View(new ForgotPasswordViewModel());
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> ForgotPassword(ForgotPasswordViewModel model)
        {
            model = model ?? new ForgotPasswordViewModel();
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var result = await _passwordResetService.RequestResetCodeAsync(
                model.Email,
                emailModel => RazorViewRenderer.RenderViewToString(ControllerContext, PasswordResetEmailViewPath, emailModel));

            if (!result.IsSuccess)
            {
                ModelState.AddModelError("", result.Message);
                return View(model);
            }

            // Xóa phiên đặt lại mật khẩu cũ (nếu có) khi yêu cầu mã mới
            if (Session != null)
            {
                Session.Remove(PasswordResetSessionKey);
            }

            TempData["PendingResetEmail"] = result.Data;
            TempData["ResetNotice"] = result.Message;
            return RedirectToAction("VerifyResetCode");
        }

        [HttpGet]
        [AllowAnonymous]
        public ActionResult VerifyResetCode()
        {
            string pendingEmail = TempData["PendingResetEmail"] as string;
            return View(new VerifyResetCodeViewModel { Email = pendingEmail });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> VerifyResetCode(VerifyResetCodeViewModel model)
        {
            model = model ?? new VerifyResetCodeViewModel();
            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var result = await _passwordResetService.VerifyResetCodeAsync(model.Email, model.VerificationCode);
            if (!result.IsSuccess)
            {
                ModelState.AddModelError("", result.Message);
                return View(model);
            }

            if (Session != null)
            {
                Session[PasswordResetSessionKey] = result.Data;
            }

            return RedirectToAction("ResetPassword");
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<ActionResult> ResetPassword()
        {
            string resetToken = Session != null ? Session[PasswordResetSessionKey] as string : null;
            var sessionCheck = await _passwordResetService.ValidateResetSessionAsync(resetToken);
            if (!sessionCheck.IsSuccess)
            {
                if (Session != null)
                {
                    Session.Remove(PasswordResetSessionKey);
                }
                TempData["ResetError"] = sessionCheck.Message;
                return RedirectToAction("ForgotPassword");
            }

            return View(new ResetPasswordViewModel
            {
                Username = sessionCheck.Data.Username,
                VerifiedEmail = sessionCheck.Data.VerifiedEmail,
                FlowBinding = PasswordResetRules.ComputeFlowBinding(resetToken, sessionCheck.Data.UserId)
            });
        }

        [HttpPost]
        [AllowAnonymous]
        [ValidateAntiForgeryToken]
        public async Task<ActionResult> ResetPassword(ResetPasswordViewModel model)
        {
            model = model ?? new ResetPasswordViewModel();
            string resetToken = Session != null ? Session[PasswordResetSessionKey] as string : null;
            var sessionCheck = await _passwordResetService.ValidateResetSessionAsync(resetToken);
            if (!sessionCheck.IsSuccess)
            {
                if (Session != null)
                {
                    Session.Remove(PasswordResetSessionKey);
                }
                TempData["ResetError"] = sessionCheck.Message;
                return RedirectToAction("ForgotPassword");
            }

            if (!PasswordResetRules.IsFlowBindingValid(resetToken, sessionCheck.Data.UserId, model.FlowBinding))
            {
                TempData["ResetError"] = "Phiên đặt lại mật khẩu trên tab này đã thay đổi do xác minh tài khoản khác. Vui lòng thực hiện lại.";
                return RedirectToAction("ForgotPassword");
            }

            model.Username = sessionCheck.Data.Username;
            model.VerifiedEmail = sessionCheck.Data.VerifiedEmail;
            model.FlowBinding = PasswordResetRules.ComputeFlowBinding(resetToken, sessionCheck.Data.UserId);

            if (!ModelState.IsValid)
            {
                return View(model);
            }

            var result = await _passwordResetService.CompletePasswordResetAsync(
                resetToken,
                model.NewPassword,
                model.ConfirmPassword);

            if (!result.IsSuccess)
            {
                ModelState.AddModelError("", result.Message);
                return View(model);
            }

            if (Session != null)
            {
                Session.Remove(PasswordResetSessionKey);
            }

            ViewBag.ResetSuccess = true;
            ViewBag.Message = result.Message;
            return View(model);
        }

        private ActionResult RedirectToDefaultDashboard()
        {
            var session = _sessionHelper.GetCurrentSession();
            return Redirect(GetDashboardUrlByRole(session?.Role ?? UserRole.Student));
        }

        private string GetDashboardUrlByRole(UserRole role)
        {
            switch (role)
            {
                case UserRole.Admin:
                    return Url.Action("Index", "AdminDashboard");
                case UserRole.Teacher:
                    return Url.Action("Index", "TeacherDashboard");
                default:
                    return Url.Action("Index", "StudentPortal");
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _db?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}