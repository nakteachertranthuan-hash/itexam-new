using System;
using System.Linq;
using System.Net;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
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
        private readonly UserRole[] _allowedRoles;

        /// <summary>
        /// Nếu đặt bằng True (hoặc khi request là POST/PUT/DELETE), hệ thống sẽ kiểm tra chéo lại với Database.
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
            if (filterContext == null)
            {
                throw new ArgumentNullException(nameof(filterContext));
            }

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
                HandleUnauthenticatedRequest(filterContext, "Vui lòng đăng nhập để tiếp tục.");
                return;
            }

            // 3. Tự động bật đối chiếu Database nếu là các thao tác làm thay đổi dữ liệu (POST/PUT/DELETE)
            // hoặc khi Action được đánh dấu VerifyWithDatabase = true
            string httpMethod = filterContext.HttpContext.Request.HttpMethod;
            bool isStateChangingRequest = !string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase);
            bool shouldForceDbCheck = VerifyWithDatabase || isStateChangingRequest;

            if (shouldForceDbCheck)
            {
                using (var db = new ItExamDbContext())
                {
                    var verifyService = new AuthVerificationService(db, sessionHelper);
                    // Thực thi đồng bộ an toàn bên trong bộ lọc của MVC 5
                    var verifyResult =
                        verifyService.VerifyActiveSessionAsync(
                        forceDbCheck: true,
                        requireCompletedProfile: RequireCompletedProfile)
                        .GetAwaiter().GetResult();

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
            }
            else if (RequireCompletedProfile && currentSession.IsStudent && !currentSession.IsProfileCompleted)
            {
                // Nếu là GET request của học sinh mới đăng nhập Google chưa chọn Trường/Lớp
                RedirectToCompleteProfile(filterContext);
                return;
            }

            if (!shouldForceDbCheck && currentSession.IsAdmin && _allowedRoles.Contains(UserRole.Admin))
            {
                using (var db = new ItExamDbContext())
                {
                    if (!db.Users.Any(u => u.Id == currentSession.UserId && u.Role == UserRole.Admin &&
                                          u.SchoolId == currentSession.SchoolId))
                    {
                        sessionHelper.ClearSession();
                        HandleUnauthenticatedRequest(filterContext, "Phạm vi quản trị đã thay đổi. Vui lòng đăng nhập lại.");
                        return;
                    }
                }
            }

            // 4. Kiểm tra Phân quyền theo Vai trò (Admin, Teacher, Student)
            if (_allowedRoles.Length > 0 && !_allowedRoles.Contains(currentSession.Role))
            {
                HandleForbiddenRequest(filterContext);
            }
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