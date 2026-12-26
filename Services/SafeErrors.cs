using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Web;
using System.Web.Mvc;
using itexam_v2.Common.Models;

namespace itexam_v2.Services
{
    // Never serialize or log Exception.Message, request paths, headers, provider bodies, or
    // exception.ToString(): all can contain credentials, SQL parameters or student data.
    internal static class SafeErrors
    {
        internal const string GenericMessage = "Hệ thống chưa thể xử lý yêu cầu. Vui lòng thử lại.";
        internal const string CorrelationHeader = "X-ITExam-Error-Id";
        private const string CorrelationKey = "ITExam_SafeErrorCorrelation";

        internal static string PublicMessage(Exception exception, string operation, string message = GenericMessage)
        {
            return message + " (Mã sự cố: " + Report(exception, operation) + ")";
        }

        internal static string Report(Exception exception, string operation)
        {
            string id = null;
            // Logging must never replace the original failure even during request teardown.
            try
            {
                var context = HttpContext.Current;
                if (context != null)
                {
                    id = context.Items[CorrelationKey] as string;
                    if (id == null)
                        context.Items[CorrelationKey] = id = Guid.NewGuid().ToString("N");
                }
            }
            catch { }
            id = id ?? Guid.NewGuid().ToString("N");
            try { Trace.TraceError("{0}", Describe(exception, operation, id)); } catch { }
            return id;
        }

        // The operation is a developer-supplied constant, never a route parameter.
        internal static string Describe(Exception exception, string operation, string correlationId)
        {
            var details = new List<string>();
            for (int i = 0; exception != null && i < 4; i++, exception = exception.InnerException)
            {
                string detail = exception.GetType().FullName + ":0x" + exception.HResult.ToString("X8", CultureInfo.InvariantCulture);
                if (exception is SqlException sql)
                    detail += " SQL:" + sql.Number.ToString(CultureInfo.InvariantCulture) + "/" + sql.State.ToString(CultureInfo.InvariantCulture);
                if (exception is Google.GoogleApiException google)
                    detail += " HTTP:" + ((int)google.HttpStatusCode).ToString(CultureInfo.InvariantCulture);
                if (exception is itexam_v2.Services.Email.EmailDeliveryException email)
                    detail += " stage=" + email.Stage + " reason=" + email.SafeDiagnosticCode;
                var methods = new StackTrace(exception, false).GetFrames()?.Take(5)
                    .Select(f => f.GetMethod()).Where(m => m?.DeclaringType != null)
                    .Select(m => m.DeclaringType.FullName + "." + m.Name);
                if (methods != null) detail += " at " + string.Join(" > ", methods);
                details.Add(detail);
            }
            return "ITExam error id=" + correlationId + "; operation=" + operation + "; causes=" + string.Join(" | ", details);
        }

        internal static bool WantsJson(HttpRequestBase request) =>
            string.Equals(request.Headers["X-Requested-With"], "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
            || (request.AcceptTypes?.Any(IsJsonMediaType) ?? false)
            || IsJsonMediaType(request.ContentType);

        private static bool IsJsonMediaType(string value) =>
            string.Equals(value?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase);

        internal static int StatusCode(Exception exception)
        {
            int status = (exception as HttpException)?.GetHttpCode() ?? 500;
            return status >= 400 && status <= 599 ? status : 500;
        }

        internal static void PrepareResponse(HttpResponseBase response, int status, string id)
        {
            response.Clear();
            response.StatusCode = status;
            response.TrySkipIisCustomErrors = true;
            response.SuppressFormsAuthenticationRedirect = true;
            response.Cache.SetCacheability(HttpCacheability.NoCache);
            response.Cache.SetNoStore();
            response.Headers[CorrelationHeader] = id;
            response.Headers["X-Content-Type-Options"] = "nosniff";
        }

        // Existing persisted capture errors may have included raw provider messages.
        // Keep the original evidence in SQL, but only expose the fixed notice to clients.
        internal const string CaptureFailureNotice = "Chưa thể xác minh hoặc thu bài làm. Vui lòng liên hệ giáo viên.";
        internal const string LateCaptureNotice = "Tệp có chỉnh sửa sau giờ nộp; chưa xác minh được bản đúng giờ.";
    }

    internal sealed class SafeErrorFilter : IExceptionFilter
    {
        public void OnException(ExceptionContext context)
        {
            if (context.ExceptionHandled) return;
            var id = SafeErrors.Report(context.Exception, "MVC.Unhandled");
            var response = context.HttpContext.Response;
            SafeErrors.PrepareResponse(response, SafeErrors.StatusCode(context.Exception), id);
            string message = SafeErrors.GenericMessage + " (Mã sự cố: " + id + ")";
            // GET errors may be JSON; this contains only fixed copy and a generated ID.
            context.Result = SafeErrors.WantsJson(context.HttpContext.Request)
                ? (ActionResult)new JsonResult
                {
                    Data = model_Result<object>.Fail(message),
                    JsonRequestBehavior = JsonRequestBehavior.AllowGet
                }
                : new ContentResult { Content = message, ContentType = "text/plain; charset=utf-8" };
            context.ExceptionHandled = true;
        }
    }
}
