using System;
using System.Linq;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Models;
using itexam_v2.Services;
using itexam_v2.Services.Auth;

namespace itexam_v2
{
    public class FilterConfig
    {
        public static void RegisterGlobalFilters(GlobalFilterCollection filters)
        {
            filters.Add(new HandleErrorAttribute());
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

            // Functional QA must reject failed anti-forgery checks without TempData/session
            // mutations or a redirect to an unapproved/query-string route. Keep rejecting if
            // this admitted run expires while MVC is processing it; ordinary smoke/production
            // retain their existing recovery behavior.
            if (QaIsolation.FunctionalRequested)
            {
                var response = context.HttpContext.Response;
                response.StatusCode = 400;
                response.TrySkipIisCustomErrors = true;
                response.SuppressFormsAuthenticationRedirect = true;
                context.Result = new HttpStatusCodeResult(400);
                context.ExceptionHandled = true;
                return;
            }

            LoginDeviceGuardService.LogRejection("ExpiredFormFilter", "AntiForgery");
            var request = context.HttpContext.Request;
            var url = new UrlHelper(context.RequestContext);
            bool isLogin = string.Equals(context.RouteData.Values["controller"] as string, "Account", StringComparison.OrdinalIgnoreCase)
                && string.Equals(context.RouteData.Values["action"] as string, "Login", StringComparison.OrdinalIgnoreCase);
            if (IsJson(request))
            {
                context.HttpContext.Response.Headers[ResponseHeader] = "1";
                context.Result = new JsonResult { Data = model_Result<object>.Fail(Notice) };
            }
            else if (isLogin)
            {
                string returnUrl = request.Unvalidated.Form["ReturnUrl"] ?? request.Unvalidated.QueryString["returnUrl"];
                context.Controller.TempData[NoticeKey] = Notice;
                context.Result = new RedirectToRouteResult(new RouteValueDictionary(new
                {
                    controller = "Account",
                    action = "Login",
                    returnUrl = url.IsLocalUrl(returnUrl) ? returnUrl : null
                }));
            }
            else if (request.UrlReferrer is Uri referrer && request.Url is Uri current &&
                Uri.Compare(referrer, current, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) == 0 && url.IsLocalUrl(referrer.PathAndQuery))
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
