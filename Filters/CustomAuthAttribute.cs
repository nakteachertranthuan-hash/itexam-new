using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Mvc;
using System.Web.Mvc.Async;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Controllers;
using itexam_v2.Models.Exams;
using itexam_v2.Helpers.Session;
using itexam_v2.Services;
using itexam_v2.Services.Auth;

namespace itexam_v2.Filters
{
    /// <summary>
    /// Bộ lọc xác thực và phân quyền tùy chỉnh cho ASP.NET MVC 5.
    /// Hỗ trợ kiểm tra Role (Admin, GV, HS), kiểm tra hoàn tất hồ sơ Trường/Lớp và đối chiếu lại với Database.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
    public class CustomAuthAttribute : AuthorizeAttribute
    {
        private static readonly object VerifiedSessionKey = new object();
        private readonly UserRole[] _allowedRoles;

        internal static UserSessionModel GetVerifiedStudentSession(HttpContextBase context)
        {
            var session = context?.Items[VerifiedSessionKey] as UserSessionModel;
            return session != null && session.IsStudent && session.IsProfileCompleted ? session : null;
        }

        /// <summary>
        /// Làm mới hồ sơ từ cơ sở dữ liệu trên mỗi yêu cầu. Hạn phiên luôn được kiểm tra.
        /// </summary>
        public bool VerifyWithDatabase { get; set; } = false;

        /// <summary>
        /// Cho phép bỏ qua kiểm tra Trường/Lớp (chỉ đặt = false ở trang CompleteProfile để tránh vòng lặp Redirect).
        /// </summary>
        public bool RequireCompletedProfile { get; set; } = true;

        // Explicit opt-in pair for the exact POST Exam/SubmitExam only. No request cache.
        public bool DeferToSubmitAuthorization { get; set; }
        public bool ConsolidatesSubmitAuthorization { get; set; }

        internal bool CanDeferToSubmitAction(ActionDescriptor descriptor, string httpMethod)
        {
            if (!DeferToSubmitAuthorization || ConsolidatesSubmitAuthorization || VerifyWithDatabase || Order != -1 ||
                !RequireCompletedProfile || _allowedRoles.Length != 2 ||
                !_allowedRoles.Contains(UserRole.Student) || !_allowedRoles.Contains(UserRole.Teacher) ||
                !string.Equals(httpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                return false;

            // MVC 5's task action invoker uses TaskAsyncActionDescriptor. Unknown/custom
            // descriptor shapes or ambiguous policies keep the normal authorization path.
            var action = descriptor as TaskAsyncActionDescriptor;
            if (action == null || action.GetType() != typeof(TaskAsyncActionDescriptor) ||
                action.ControllerDescriptor.ControllerType != typeof(ExamController) ||
                !string.Equals(action.ActionName, nameof(ExamController.SubmitExam), StringComparison.Ordinal) ||
                action.TaskMethodInfo != typeof(ExamController).GetMethod(nameof(ExamController.SubmitExam),
                    new[] { typeof(SubmitExamInputModel) }) ||
                !action.IsDefined(typeof(HttpPostAttribute), false) ||
                action.IsDefined(typeof(AllowAnonymousAttribute), true) ||
                action.ControllerDescriptor.IsDefined(typeof(AllowAnonymousAttribute), true) ||
                action.IsDefined(typeof(OverrideAuthorizationAttribute), true) ||
                action.ControllerDescriptor.IsDefined(typeof(OverrideAuthorizationAttribute), true) ||
                !FilterProviders.Providers.Any(p => p.GetType() == typeof(FilterAttributeFilterProvider)))
                return false;

            var csrf = action.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false)
                .OfType<ValidateAntiForgeryTokenAttribute>().ToArray();
            if (csrf.Length != 1 || csrf[0].Order != 1) return false;
            var actionPolicies = action.GetCustomAttributes(typeof(CustomAuthAttribute), false)
                .OfType<CustomAuthAttribute>().ToArray();
            return actionPolicies.Length == 1 && actionPolicies[0].GetType() == typeof(CustomAuthAttribute) &&
                actionPolicies[0].ConsolidatesSubmitAuthorization && !actionPolicies[0].DeferToSubmitAuthorization &&
                actionPolicies[0].VerifyWithDatabase && actionPolicies[0].RequireCompletedProfile && actionPolicies[0].Order == -1 &&
                actionPolicies[0]._allowedRoles.SequenceEqual(new[] { UserRole.Student });
        }

        public CustomAuthAttribute(params UserRole[] allowedRoles)
        {
            _allowedRoles = allowedRoles ?? new UserRole[0];
        }

        public override void OnAuthorization(AuthorizationContext filterContext)
        {
            var metrics = LoadMetrics.Current;
            if (metrics == null)
            {
                AuthorizeRequest(filterContext);
                return;
            }
            long start = Stopwatch.GetTimestamp();
            try { AuthorizeRequest(filterContext); }
            finally { metrics.Auth(LoadMetrics.ElapsedMs(start)); }
        }

        internal void AuthorizeRequest(AuthorizationContext filterContext, ISessionHelper sessionHelper = null,
            Func<ItExamDbContext> createDb = null)
        {
            if (filterContext == null)
            {
                throw new ArgumentNullException(nameof(filterContext));
            }

            filterContext.HttpContext.Items.Remove(VerifiedSessionKey);

            // Legacy room-code query strings must not propagate through login/profile
            // redirects or the Referer header, including for unauthenticated requests.
            if (IsSensitiveRoomNavigation(filterContext.ActionDescriptor))
            {
                filterContext.HttpContext.Response.Cache.SetNoStore();
                filterContext.HttpContext.Response.AppendHeader("Referrer-Policy", "no-referrer");
            }

            // 1. Cho phép bỏ qua nếu Action/Controller có gắn [AllowAnonymous]
            if (filterContext.ActionDescriptor.IsDefined(typeof(AllowAnonymousAttribute), true) ||
                filterContext.ActionDescriptor.ControllerDescriptor.IsDefined(typeof(AllowAnonymousAttribute), true))
            {
                return;
            }

            // Defer only this explicit controller instance. The exact action's own
            // full authorization executes later, before anti-forgery and the action.
            if (DeferToSubmitAuthorization && GetType() == typeof(CustomAuthAttribute) && CanDeferToSubmitAction(filterContext.ActionDescriptor,
                filterContext.HttpContext.Request.HttpMethod)) return;

            sessionHelper = sessionHelper ?? new SessionHelper();
            var currentSession = sessionHelper.GetCurrentSession();

            // 2. Chưa đăng nhập
            if (currentSession == null)
            {
                LoginDeviceGuardService.LogRejection("CustomAuth", "MissingAspNetSession");
                HandleUnauthenticatedRequest(filterContext, "Vui lòng đăng nhập để tiếp tục.");
                return;
            }

            string httpMethod = filterContext.HttpContext.Request.HttpMethod;
            bool isStateChangingRequest = !string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase);
            using (var db = createDb == null ? new ItExamDbContext() : createDb())
            {
                var verifyService = new AuthVerificationService(db, sessionHelper);
                var verifyResult = verifyService.VerifyActiveSession(
                    forceDbCheck: VerifyWithDatabase || isStateChangingRequest || currentSession.IsAdmin,
                    requireCompletedProfile: RequireCompletedProfile);
                if (!verifyResult.IsSuccess)
                {
                    if (verifyResult.VerifyStatus == SessionVerifyStatus.ProfileIncomplete)
                    {
                        RedirectToCompleteProfile(filterContext);
                        return;
                    }
                    HandleUnauthenticatedRequest(filterContext, verifyResult.Message);
                    return;
                }
                currentSession = verifyResult.Data;
            }

            // 4. Kiểm tra Phân quyền theo Vai trò (Admin, Teacher, Student)
            if (_allowedRoles.Length > 0 && !_allowedRoles.Contains(currentSession.Role))
            {
                HandleForbiddenRequest(filterContext);
                return;
            }

            filterContext.HttpContext.Items[VerifiedSessionKey] = currentSession;
        }

        private static bool IsExamRoomNavigation(ActionDescriptor action) =>
            action.ControllerDescriptor.ControllerType == typeof(ExamController) &&
            (string.Equals(action.ActionName, nameof(ExamController.TakeExam), StringComparison.OrdinalIgnoreCase) ||
             string.Equals(action.ActionName, nameof(ExamController.StartExam), StringComparison.OrdinalIgnoreCase));

        private static bool IsTeacherRoomSearch(ActionDescriptor action) =>
            action.ControllerDescriptor.ControllerType == typeof(TeacherExamController) &&
            string.Equals(action.ActionName, nameof(TeacherExamController.FilterExams), StringComparison.OrdinalIgnoreCase);

        private static bool IsSensitiveRoomNavigation(ActionDescriptor action) => IsExamRoomNavigation(action) || IsTeacherRoomSearch(action);

        // Preserve JSON status only for the command routes in this change; legacy
        // HTML navigation still uses Forms Authentication's normal login flow.
        private static void PreserveCommandAjaxStatus(AuthorizationContext context)
        {
            var action = context.ActionDescriptor;
            var controller = action.ControllerDescriptor.ControllerType;
            if (IsSensitiveRoomNavigation(action) ||
                controller == typeof(ExamController) && action.ActionName == nameof(ExamController.OpenOriginalPractice) ||
                controller == typeof(PracticeController) && action.ActionName == nameof(PracticeController.OpenWorkspace) ||
                controller == typeof(LessonController) && action.ActionName == nameof(LessonController.StudyStart))
            {
                context.HttpContext.Response.SuppressFormsAuthenticationRedirect = true;
                context.HttpContext.Response.TrySkipIisCustomErrors = true;
            }
        }

        private static void HandleUnauthenticatedRequest(AuthorizationContext filterContext, string message)
        {
            if (filterContext.HttpContext.Request.IsAjaxRequest())
            {
                PreserveCommandAjaxStatus(filterContext);
                filterContext.HttpContext.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                filterContext.Result = new JsonResult
                {
                    Data = model_Result<object>.SessionFail(SessionVerifyStatus.SessionExpired, message),
                    JsonRequestBehavior = JsonRequestBehavior.AllowGet
                };
                return;
            }

            // Login is a GET: never forward a POST-only command or a legacy room-code URL.
            var action = filterContext.ActionDescriptor;
            var controller = action.ControllerDescriptor.ControllerType;
            var urlHelper = new UrlHelper(filterContext.RequestContext);
            string returnUrl =
                IsExamRoomNavigation(action) ? urlHelper.Action("Index", "Exam") :
                IsTeacherRoomSearch(action) ? urlHelper.Action("Index", "TeacherExam") :
                controller == typeof(PracticeController) && action.ActionName == nameof(PracticeController.OpenWorkspace) ?
                    urlHelper.Action("Index", "Practice") :
                controller == typeof(ExamController) && action.ActionName == nameof(ExamController.OpenOriginalPractice) ?
                    urlHelper.Action("Index", "TeacherDashboard") :
                controller == typeof(LessonController) && action.ActionName == nameof(LessonController.StudyStart) ?
                    urlHelper.Action("Index", "Lesson") :
                filterContext.HttpContext.Request.RawUrl;
            filterContext.Result = new RedirectToRouteResult(new RouteValueDictionary
            {
                { "controller", "Account" },
                { "action", "Login" },
                { "returnUrl", returnUrl }
            });
        }

        private static void HandleForbiddenRequest(AuthorizationContext filterContext)
        {
            string message = "Bạn không có quyền truy cập vào chức năng này.";

            if (filterContext.HttpContext.Request.IsAjaxRequest())
            {
                PreserveCommandAjaxStatus(filterContext);
                filterContext.HttpContext.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                filterContext.Result = new JsonResult
                {
                    Data = model_Result<object>.Fail(message),
                    JsonRequestBehavior = JsonRequestBehavior.AllowGet
                };
                return;
            }

            filterContext.Result = new RedirectToRouteResult(new RouteValueDictionary
            {
                { "controller", "Home" },
                { "action", "AccessDenied" }
            });
        }

        private static void RedirectToCompleteProfile(AuthorizationContext filterContext)
        {
            if (filterContext.HttpContext.Request.IsAjaxRequest())
            {
                PreserveCommandAjaxStatus(filterContext);
                filterContext.HttpContext.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                filterContext.Result = new JsonResult
                {
                    Data = model_Result<object>.SessionFail(
                        SessionVerifyStatus.ProfileIncomplete,
                        "Vui lòng cập nhật thông tin Trường và Lớp học trước khi thực hiện thao tác này."),
                    JsonRequestBehavior = JsonRequestBehavior.AllowGet
                };
                return;
            }

            filterContext.Result = new RedirectToRouteResult(new RouteValueDictionary
            {
                { "controller", "Account" },
                { "action", "CompleteProfile" }
            });
        }
    }
}