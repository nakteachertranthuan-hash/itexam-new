using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure.Interception;
using System.Linq;
using System.Web;
using System.Web.Http;
using System.Web.Mvc;
using System.Web.Optimization;
using System.Web.Routing;
using itexam_v2.Services;
using itexam_v2.Services.Admin;

namespace itexam_v2
{
    public class MvcApplication : System.Web.HttpApplication
    {
        protected void Application_Start()
        {
            AreaRegistration.RegisterAllAreas();
            GlobalConfiguration.Configure(WebApiConfig.Register);
            FilterConfig.RegisterGlobalFilters(GlobalFilters.Filters);
            if (!QaIsolation.Enabled && LoadMetrics.Enabled)
            {
                GlobalFilters.Filters.Add(new LoadMetrics.RouteFilter(), int.MinValue);
                DbInterception.Add(new LoadMetricsCommands());
            }
            RouteConfig.RegisterRoutes(RouteTable.Routes);
            BundleConfig.RegisterBundles(BundleTable.Bundles);
            AdminStudentImportHostedWorker.ProbeOnStartupOrAdmission();
        }

        protected void Application_BeginRequest()
        {
            if (QaIsolation.Enabled)
            {
                var request = Request;
                bool allowed = QaIsolation.AllowsSmokeGet(request.HttpMethod, request.Url?.Host, request.RawUrl,
                    request.Path, request.ApplicationPath, request.IsSecureConnection,
                    request.Headers["Cookie"] != null || request.Headers["Authorization"] != null);
                Response.Cache.SetCacheability(HttpCacheability.NoCache);
                Response.Cache.SetNoStore();
                Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
                Response.Headers["X-Content-Type-Options"] = "nosniff";
                Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
                Response.TrySkipIisCustomErrors = true;
                Response.SuppressFormsAuthenticationRedirect = true;
                if (allowed && request.RawUrl != "/qa-smoke")
                    return; // only two non-interactive MVC GETs, no session in QA smoke Web.config
                Response.Clear();
                Response.StatusCode = allowed ? 200 : 503;
                Response.ContentType = "text/plain; charset=utf-8";
                Response.Write(allowed ? "ITExam QA isolation mode active." : "QA unavailable.");
                CompleteRequest();
                return;
            }
            if (LoadMetrics.Enabled) LoadMetrics.Begin(Context);
        }

        // Covers errors outside MVC, including authentication, session and routing.
        protected void Application_Error()
        {
            if (QaIsolation.Enabled) return; // retain the separate fail-closed smoke contract
            var error = Server.GetLastError();
            if (error == null) return;
            string id = SafeErrors.Report(error, "ASP.NET.Unhandled");
            try
            {
                var response = new HttpResponseWrapper(Response);
                SafeErrors.PrepareResponse(response, SafeErrors.StatusCode(error), id);
                string message = SafeErrors.GenericMessage + " (Mã sự cố: " + id + ")";
                if (SafeErrors.WantsJson(new HttpRequestWrapper(Request)))
                {
                    response.ContentType = "application/json; charset=utf-8";
                    response.Write(Newtonsoft.Json.JsonConvert.SerializeObject(
                        itexam_v2.Common.Models.model_Result<object>.Fail(message)));
                }
                else
                {
                    response.ContentType = "text/plain; charset=utf-8";
                    response.Write(message);
                }
                Server.ClearError();
                CompleteRequest();
            }
            catch
            {
                // If headers are committed or the pipeline is failing, ASP.NET customErrors
                // remains On. Never disclose the original exception in this fallback.
            }
        }

        protected void Application_EndRequest()
        {
            if (!QaIsolation.Enabled && LoadMetrics.Enabled) LoadMetrics.End(Context);
        }
    }
}
