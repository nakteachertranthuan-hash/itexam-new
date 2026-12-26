using System;
using System.Linq;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Models;
using itexam_v2.Services.Auth;

namespace itexam_v2
{
    public class FilterConfig
    {
        public static void RegisterGlobalFilters(GlobalFilterCollection filters)
        {
            filters.Add(new itexam_v2.Services.SafeErrorFilter());
            filters.Add(new ExpiredFormFilter(), order: 1);
        }
    }

    internal sealed class ExpiredFormFilter : IExceptionFilter
    {
        internal const string NoticeKey = "ITExam_ExpiredFormNotice";
        internal const string Notice = "Phiên làm việc của trang đã hết hạn. Vui lòng tải lại trang và thử lại.";
        internal const string ResponseHeader = "X-ITExam-Expired-Form";

        public void OnException(ExceptionContext context)
        {
            if (context.ExceptionHandled || !(context.Exception is HttpAntiForgeryException)) return;

            LoginDeviceGuardService.LogRejection("ExpiredFormFilter", "AntiForgery");
            var request = context.HttpContext.Request;
            var url = new UrlHelper(context.RequestContext);
            bool isLogin = string.Equals(context.RouteData.Values["controller"] as string, "Account", StringComparison.OrdinalIgnoreCase)
                && string.Equals(context.RouteData.Values["action"] as string, "Login", StringComparison.OrdinalIgnoreCase);
            string sensitiveController = SensitiveRecoveryController(context.RouteData);
            if (sensitiveController != null)
            {
                // A legacy referrer can contain a room code; never replay that URL.
                context.HttpContext.Response.Cache.SetNoStore();
                context.HttpContext.Response.AppendHeader("Referrer-Policy", "no-referrer");
            }
            if (IsJson(request))
            {
                context.HttpContext.Response.Headers[ResponseHeader] = "1";
                context.Result = new JsonResult { Data = model_Result<object>.Fail(Notice) };
            }
            else if (isLogin)
            {
                string returnUrl = request.Unvalidated.Form["ReturnUrl"] ?? request.Unvalidated.QueryString["returnUrl"];
                bool sensitiveReturn = HasSensitiveRoomQuery(returnUrl);
                if (sensitiveReturn)
                {
                    context.HttpContext.Response.Cache.SetNoStore();
                    context.HttpContext.Response.AppendHeader("Referrer-Policy", "no-referrer");
                }
                context.Controller.TempData[NoticeKey] = Notice;
                context.Result = new RedirectToRouteResult(new RouteValueDictionary(new
                {
                    controller = "Account",
                    action = "Login",
                    returnUrl = url.IsLocalUrl(returnUrl) && !sensitiveReturn ? returnUrl : null
                }));
            }
            else if (sensitiveController != null)
            {
                context.Controller.TempData[NoticeKey] = Notice;
                context.Result = new RedirectToRouteResult(new RouteValueDictionary(new
                {
                    controller = sensitiveController,
                    action = "Index"
                }));
            }
            else if (request.UrlReferrer is Uri referrer && request.Url is Uri current &&
                Uri.Compare(referrer, current, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) == 0 && url.IsLocalUrl(referrer.PathAndQuery) &&
                !HasSensitiveRoomQuery(referrer.PathAndQuery))
            {
                context.Controller.TempData[NoticeKey] = Notice;
                context.Result = new RedirectResult(referrer.PathAndQuery);
            }
            else
            {
                context.Result = new ContentResult { Content = Notice, ContentType = "text/plain" };
            }

            if (!(context.Result is RedirectResult) && !(context.Result is RedirectToRouteResult))
                context.HttpContext.Response.StatusCode = 400;
            context.HttpContext.Response.TrySkipIisCustomErrors = true;
            context.ExceptionHandled = true;
        }

        internal static string SensitiveRecoveryController(RouteData route)
        {
            string controller = route.Values["controller"] as string;
            string action = route.Values["action"] as string;
            if (string.Equals(controller, "Exam", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(action, "StartExam", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(action, "TakeExam", StringComparison.OrdinalIgnoreCase))) return "Exam";
            if (string.Equals(controller, "TeacherExam", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(action, "FilterExams", StringComparison.OrdinalIgnoreCase)) return "TeacherExam";
            return null;
        }

        internal static bool HasSensitiveRoomQuery(string localUrl)
        {
            if (string.IsNullOrEmpty(localUrl)) return false;
            int index = localUrl.IndexOf('?');
            if (index < 0) return false;
            try
            {
                var keys = HttpUtility.ParseQueryString(localUrl.Substring(index + 1)).AllKeys;
                return keys.Any(key => string.Equals(key, "accessCode", StringComparison.OrdinalIgnoreCase)) ||
                    HttpUtility.UrlDecode(localUrl.Substring(0, index)).IndexOf("/TeacherExam/FilterExams", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch (ArgumentException) { return true; }
        }

        private static bool IsJson(HttpRequestBase request)
        {
            return string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
                || (request.AcceptTypes?.Any(IsJsonMediaType) ?? false)
                || IsJsonMediaType(request.ContentType);
        }

        private static bool IsJsonMediaType(string value)
        {
            return string.Equals(value?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase);
        }
    }
}
