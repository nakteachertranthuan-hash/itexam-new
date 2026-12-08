using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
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

        private void AuthorizeRequest(AuthorizationContext filterContext)
        {
            if (filterContext == null)
            {
                throw new ArgumentNullException(nameof(filterContext));
            }

            filterContext.HttpContext.Items.Remove(VerifiedSessionKey);

            // 1. Cho phép bỏ qua nếu Action/Controller có gắn [AllowAnonymous]
            if (filterContext.ActionDescriptor.IsDefined(typeof(AllowAnonymousAttribute), true) ||
                filterContext.ActionDescriptor.ControllerDescriptor.IsDefined(typeof(AllowAnonymousAttribute), true))
            {
                return;
            }

            var sessionHelper = new SessionHelper();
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
            using (var db = new ItExamDbContext())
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

        private static void HandleUnauthenticatedRequest(AuthorizationContext filterContext, string message)
        {
            if (filterContext.HttpContext.Request.IsAjaxRequest())
            {
                filterContext.HttpContext.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                filterContext.Result = new JsonResult
                {
                    Data = model_Result<object>.SessionFail(SessionVerifyStatus.SessionExpired, message),
                    JsonRequestBehavior = JsonRequestBehavior.AllowGet
                };
                return;
            }

            string returnUrl = filterContext.HttpContext.Request.RawUrl;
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